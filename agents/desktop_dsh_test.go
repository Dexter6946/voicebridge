package agents

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync/atomic"
	"testing"
)

func newDSHDesktopFixture(t *testing.T, handler http.HandlerFunc) *dshDesktop {
	t.Helper()
	key := strings.Repeat("12", 32)
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer "+key {
			w.WriteHeader(http.StatusUnauthorized)
			return
		}
		handler(w, r)
	}))
	t.Cleanup(server.Close)
	address, _ := url.Parse(server.URL)
	port, _ := strconv.Atoi(address.Port())
	descriptor := filepath.Join(t.TempDir(), "endpoint.json")
	payload, _ := json.Marshal(dshDesktopEndpoint{Version: 1, Port: port, Token: key})
	if err := os.WriteFile(descriptor, payload, 0600); err != nil {
		t.Fatal(err)
	}
	backend := newDSHDesktop().(*dshDesktop)
	backend.endpointFile = func() (string, error) { return descriptor, nil }
	return backend
}

func TestDSHDesktopUsesExactSessionAndRequestID(t *testing.T) {
	const id = "549e6665-a5ac-4416-9d73-93c795dfb7af"
	const requestID = "d827ea76-608d-468a-b56f-34e808b36c3d"
	const prompt = "only a test"
	for _, receiptID := range []string{id, "different-session"} {
		t.Run(receiptID, func(t *testing.T) {
			backend := newDSHDesktopFixture(t, func(w http.ResponseWriter, r *http.Request) {
				if r.Method != "POST" || r.URL.Path != "/v1/prompt" {
					w.WriteHeader(http.StatusNotFound)
					return
				}
				var input map[string]string
				if json.NewDecoder(r.Body).Decode(&input) != nil || input["id"] != id || input["requestId"] != requestID || input["text"] != prompt {
					t.Errorf("desktop did not receive the exact request shape: %#v", input)
				}
				_ = json.NewEncoder(w).Encode(map[string]any{"id": receiptID, "accepted": true})
			})
			defer backend.close()
			status, result := backend.send(context.Background(), requestID, id, prompt)
			if receiptID == id {
				if status != 202 || !result.Accepted || !result.Queued || result.TaskID != "deepseek:"+id {
					t.Fatalf("expected the exact session acknowledgement, got %d %#v", status, result)
				}
			} else if status != 502 || result.Accepted {
				t.Fatalf("a different session acknowledgement must not confirm the send, got %d %#v", status, result)
			}
		})
	}
}

func TestDSHDesktopReturnsExactSelectedStatusBeyondCurrentPage(t *testing.T) {
	const selected = "original-session"
	sessions := make([]dshDesktopSession, 0, pageSize+2)
	for i := range pageSize + 1 {
		sessions = append(sessions, dshDesktopSession{ID: "recent-" + strconv.Itoa(i), Title: "Original title",
			UpdatedAt: int64(i + 10), Status: "idle", CanSend: true})
	}
	// A same-title item in the visible page must not stand in for the exact selection.
	sessions = append(sessions, dshDesktopSession{ID: selected, Title: "Original title", UpdatedAt: 1,
		Status: "running", CanSend: true})
	var exactQueries atomic.Int32
	backend := newDSHDesktopFixture(t, func(w http.ResponseWriter, r *http.Request) {
		if r.Method != "GET" || r.URL.Path != "/v1/sessions" {
			t.Errorf("unexpected desktop call %s %s", r.Method, r.URL.Path)
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		switch r.URL.Query().Get("selected") {
		case selected, "missing":
			exactQueries.Add(1)
		default:
			t.Error("the exact selected session lookup was not sent to the desktop bridge")
		}
		_ = json.NewEncoder(w).Encode(dshDesktopResult{Sessions: sessions})
	})
	manager := newManager(map[string]provider{dshDesktopProviderID: backend})
	defer manager.Close()
	selectedID := dshDesktopProviderID + ":" + selected
	status, result := manager.Handle(context.Background(), "GET", ListPath+"?provider=deepseek&selected="+selectedID, nil)
	if status != 200 || len(result.Tasks) != pageSize || result.NextCursor == "" || result.UnavailableTaskID != "" ||
		result.SelectedTaskStatus == nil || result.SelectedTaskStatus.ID != selectedID || result.SelectedTaskStatus.Status != "running" {
		t.Fatalf("expected exact off-page selected status from the original desktop session, got %d %#v", status, result)
	}
	for _, row := range result.Tasks {
		if row.ID == selectedID || row.Status != "idle" {
			t.Fatalf("the exact selection should not be in this page: %#v", row)
		}
	}
	status, result = manager.Handle(context.Background(), "GET", ListPath+"?provider=deepseek&selected=deepseek:missing", nil)
	if status != 200 || result.SelectedTaskStatus != nil || result.UnavailableTaskID != "deepseek:missing" || exactQueries.Load() != 2 {
		t.Fatalf("missing selection must remain unavailable, got %d %#v", status, result)
	}
}

func TestDSHDesktopSelectedStatusUsesSnapshotWithPreviousBridge(t *testing.T) {
	const id = "original-session"
	var selectedLookups, oldListRequests atomic.Int32
	backend := newDSHDesktopFixture(t, func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Query().Get("selected") == id {
			selectedLookups.Add(1)
			w.WriteHeader(http.StatusNotFound)
			_ = json.NewEncoder(w).Encode(dshDesktopResult{Code: "route_unavailable"})
			return
		}
		oldListRequests.Add(1)
		_ = json.NewEncoder(w).Encode(dshDesktopResult{Sessions: []dshDesktopSession{{ID: id, Status: "idle", CanSend: true}}})
	})
	defer backend.close()
	status, result := backend.list(context.Background(), "", "", id)
	if status != 200 || result.SelectedTaskStatus == nil || result.SelectedTaskStatus.ID != "deepseek:"+id ||
		result.SelectedTaskStatus.Status != "idle" || selectedLookups.Load() != 1 || oldListRequests.Load() != 1 {
		t.Fatalf("the previous bridge should still provide its exact idle snapshot, got %d %#v", status, result)
	}
}

func TestDSHDesktopExistingTaskRoutesDirectlyToSameSession(t *testing.T) {
	const id = "original-session"
	const requestID = "d827ea76-608d-468a-b56f-34e808b36c3d"
	const prompt = "only a test"
	var prompts atomic.Int32
	backend := newDSHDesktopFixture(t, func(w http.ResponseWriter, r *http.Request) {
		var input map[string]string
		if r.Method != "POST" || r.URL.Path != "/v1/prompt" || json.NewDecoder(r.Body).Decode(&input) != nil ||
			input["id"] != id || input["requestId"] != requestID || input["text"] != prompt {
			t.Error("existing-chat delivery did not call the exact native prompt route")
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		prompts.Add(1)
		_ = json.NewEncoder(w).Encode(dshDesktopResult{ID: id, Accepted: true})
	})
	manager := newManager(map[string]provider{dshDesktopProviderID: backend})
	defer manager.Close()
	selectedID := dshDesktopProviderID + ":" + id
	body, _ := json.Marshal(message{ID: requestID, TaskID: selectedID, Text: prompt})
	for range 2 {
		status, result := manager.Handle(context.Background(), "POST", MessagePath, body)
		if status != 202 || !result.Accepted || !result.Queued || result.TaskID != selectedID {
			t.Fatalf("expected direct existing task acknowledgement, got %d %#v", status, result)
		}
	}
	if prompts.Load() != 1 {
		t.Fatalf("a client retry must replay the exact existing-task receipt, got %d prompts", prompts.Load())
	}
}

func TestDSHDesktopNewChatSendsFirstMessageOnceToRequestedID(t *testing.T) {
	const id = "d827ea76-608d-468a-b56f-34e808b36c3d"
	const prompt = "only a test"
	for _, tt := range []struct {
		name      string
		inProject bool
		createdID string
	}{
		{name: "recent", createdID: id},
		{name: "project", inProject: true, createdID: id},
		{name: "unexpected-id", createdID: "different-session"},
	} {
		t.Run(tt.name, func(t *testing.T) {
			home := t.TempDir()
			t.Setenv("VOICEBRIDGE_CHAT_HOME", home)
			project := t.TempDir()
			projectID := ""
			wantCwd := filepath.Join(home, "workspaces", id)
			if tt.inProject {
				projectID = cwdProject(project).ID
				wantCwd = project
			}
			var creations, prompts atomic.Int32
			backend := newDSHDesktopFixture(t, func(w http.ResponseWriter, r *http.Request) {
				if r.Method == "GET" && r.URL.Path == "/v1/sessions" {
					_ = json.NewEncoder(w).Encode(dshDesktopResult{Sessions: []dshDesktopSession{{ID: "existing", Cwd: project}}})
					return
				}
				var input map[string]string
				if r.Method != "POST" || json.NewDecoder(r.Body).Decode(&input) != nil || input["requestId"] != id {
					t.Errorf("unexpected desktop request %s %s: %#v", r.Method, r.URL.Path, input)
					w.WriteHeader(http.StatusBadRequest)
					return
				}
				switch r.URL.Path {
				case "/v1/new":
					creations.Add(1)
					if input["cwd"] != wantCwd || availableDirectory([]string{input["cwd"]}) == "" {
						t.Errorf("new chat must use the selected existing directory: %#v", input)
					}
					_ = json.NewEncoder(w).Encode(dshDesktopResult{ID: tt.createdID})
				case "/v1/prompt":
					prompts.Add(1)
					if input["id"] != id || input["text"] != prompt || creations.Load() != 1 {
						t.Errorf("first prompt did not target the exact newly created session: %#v", input)
					}
					_ = json.NewEncoder(w).Encode(dshDesktopResult{ID: id, Accepted: true})
				default:
					w.WriteHeader(http.StatusNotFound)
				}
			})
			manager := newManager(map[string]provider{dshDesktopProviderID: backend})
			defer manager.Close()
			query := ListPath + "?provider=" + dshDesktopProviderID
			if tt.inProject {
				query += "&project=" + projectID
			}
			if status, result := manager.Handle(context.Background(), "GET", query, nil); status != 200 || !result.CanCreateChat {
				t.Fatalf("list did not advertise new-chat capability: %d %#v", status, result)
			}
			input := newChatInput{ID: id, Provider: dshDesktopProviderID, ProjectID: projectID, Text: prompt}
			status, result := newPost(manager, input)
			if creations.Load() != 1 {
				t.Fatalf("expected exactly one native create, got %d", creations.Load())
			}
			if tt.createdID != id {
				if status != 502 || result.Accepted || result.TaskID != "" || prompts.Load() != 0 {
					t.Fatalf("unexpected native ID must leave the first prompt unsent: %d %#v, writes %d", status, result, prompts.Load())
				}
				return
			}
			if status != 202 || !result.Accepted || !result.Queued || result.TaskID != "deepseek:"+id || prompts.Load() != 1 {
				t.Fatalf("invalid first-message acknowledgement: %d %#v, writes %d", status, result, prompts.Load())
			}
			restarted := newManager(map[string]provider{dshDesktopProviderID: backend})
			if status, replay := newPost(restarted, input); status != 202 || !replay.Accepted || replay.TaskID != result.TaskID || creations.Load() != 1 || prompts.Load() != 1 {
				t.Fatalf("retry did not replay the recorded result: %d %#v, create %d and prompt %d", status, replay, creations.Load(), prompts.Load())
			}
		})
	}
}
