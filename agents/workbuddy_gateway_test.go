package agents

import (
	"bufio"
	"context"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strconv"
	"testing"
)

func TestPackagedWorkBuddyListsAndLoadsSessions(t *testing.T) {
	m, _ := setupPackagedWorkBuddy(t)
	page := get(t, m, "?provider=workbuddy")
	if page.Source != "saved" || len(page.Tasks) != 3 {
		t.Fatalf("unexpected WorkBuddy desktop page: %+v", page)
	}
	first, busy, waiting := page.Tasks[0], page.Tasks[1], page.Tasks[2]
	if first.ID != "workbuddy:desktop-one" || first.Title != "桌面会话" ||
		first.Status != "unknown" || !first.CanSend || first.UpdatedAt != 1760000000000 {
		t.Fatalf("incorrect persisted WorkBuddy state: %+v", first)
	}
	if busy.Status != "savedRunning" || busy.CanSend || waiting.Status != "waiting" || waiting.CanSend {
		t.Fatalf("incorrect active WorkBuddy states: %+v %+v", busy, waiting)
	}
	post(t, m, messageTwo, waiting.ID, 409)
	if reply := post(t, m, messageOne, first.ID, 202); !reply.OK || !reply.Accepted {
		t.Fatal("the selected session did not accept the message")
	}
}

func setupPackagedWorkBuddy(t *testing.T) (*Manager, string) {
	t.Helper()
	m := setup(t)
	t.Setenv("VOICEBRIDGE_WORKBUDDY_NODE", os.Getenv("VOICEBRIDGE_WORKBUDDY_CLI"))
	t.Setenv("VOICEBRIDGE_WORKBUDDY_CLI", "")
	profile := t.TempDir()
	entry := filepath.Join(profile, "codebuddy-lite-wb.mjs")
	if err := os.WriteFile(entry, nil, 0600); err != nil {
		t.Fatal(err)
	}
	t.Setenv("CODEBUDDY_CONFIG_DIR", profile)
	t.Setenv("VOICEBRIDGE_WORKBUDDY_ENTRY", entry)
	return m, profile
}

func TestWorkBuddySelectedDeletionNeedsCatalogAndFileEvidence(t *testing.T) {
	m, profile := setupPackagedWorkBuddy(t)
	write := func(path string) {
		t.Helper()
		if err := os.WriteFile(path, nil, 0600); err != nil {
			t.Fatal(err)
		}
	}
	remove := func(path string) {
		t.Helper()
		if err := os.Remove(path); err != nil {
			t.Fatal(err)
		}
	}
	project := filepath.Join(profile, "projects", "example-project")
	if err := os.MkdirAll(project, 0700); err != nil {
		t.Fatal(err)
	}
	history := filepath.Join(project, "desktop-one.jsonl")
	write(history)
	const query = "?provider=workbuddy&selected=workbuddy%3Adesktop-one"
	if page := get(t, m, query); len(page.Tasks) != 3 || page.UnavailableTaskID != "" {
		t.Fatalf("existing selection unavailable: %+v", page)
	}
	if page := get(t, m, query+"&cursor=1"); len(page.Tasks) != 2 || page.UnavailableTaskID != "" {
		t.Fatalf("pagination invalidated an existing selection: %+v", page)
	}
	marker := filepath.Join(profile, "hide-desktop-one")
	write(marker)
	if page := get(t, m, query); len(page.Tasks) != 2 || page.UnavailableTaskID != "" {
		t.Fatalf("catalog omission invalidated an existing file: %+v", page)
	}
	if reply := post(t, m, messageOne, "workbuddy:desktop-one", 409); reply.ErrorCode == "task_unavailable" {
		t.Fatalf("catalog omission invalidated a send target: %+v", reply)
	}
	remove(history)
	failingGateway := filepath.Join(profile, "fail-catalog")
	write(failingGateway)
	if status, reply := m.Handle(context.Background(), "GET", ListPath+query, nil); status != 503 || reply.UnavailableTaskID != "" {
		t.Fatalf("temporary failure invalidated the selected target: %d %+v", status, reply)
	}
	remove(failingGateway)
	projects := filepath.Dir(project)
	if err := os.Rename(projects, projects+"-temp"); err != nil {
		t.Fatal(err)
	}
	if page := get(t, m, query); page.UnavailableTaskID != "" {
		t.Fatalf("unreadable storage invalidated the selected target: %+v", page)
	}
	if err := os.Rename(projects+"-temp", projects); err != nil {
		t.Fatal(err)
	}
	const target = "workbuddy:desktop-one"
	if page := get(t, m, query); page.UnavailableTaskID != target {
		t.Fatalf("confirmed disappearance missed exact selection: %+v", page)
	}
	if page := get(t, m, "?provider=workbuddy&selected=workbuddy%3Aunknown"); page.UnavailableTaskID != "" {
		t.Fatalf("unseen selection classified as deleted: %+v", page)
	}
	if reply := post(t, m, messageTwo, target, 409); reply.ErrorCode != "task_unavailable" || reply.TaskID != target || reply.Accepted {
		t.Fatalf("confirmed deletion did not reject exactly the requested send: %+v", reply)
	}
}

func runWorkBuddyGatewayFixture(args []string) int {
	if !slices.Contains(args, "--serve") {
		return 0 // The packaged lite runtime exits without speaking ACP in standalone mode.
	}
	portArg := slices.Index(args, "--port")
	if portArg < 0 || portArg+1 >= len(args) {
		return 1
	}
	port, err := strconv.Atoi(args[portArg+1])
	if err != nil || port < 1 || port > 65535 ||
		!slices.Contains(args, "--acp") || !slices.Contains(args, "stdio") ||
		!slices.Contains(args, "127.0.0.1") || !slices.Contains(args, "password") ||
		os.Getenv("CODEBUDDY_SESSION_HISTORY_CLEANUP") != "0" {
		return 1
	}
	listener, err := net.Listen("tcp4", fmt.Sprintf("127.0.0.1:%d", port))
	if err != nil {
		return 1
	}
	defer listener.Close()
	cwd, err := os.Getwd()
	if err != nil {
		return 1
	}
	const access = "fixture-local-password"
	go http.Serve(listener, http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer "+access || r.Header.Get("X-CodeBuddy-Request") != "1" {
			w.WriteHeader(http.StatusUnauthorized)
			return
		}
		if r.Method != "GET" || r.URL.Path != "/api/v1/sessions" || r.URL.Query().Get("cwd") != "*" {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		if _, err := os.Stat(filepath.Join(os.Getenv("CODEBUDDY_CONFIG_DIR"), "fail-catalog")); err == nil {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		rows := []map[string]any{
			{"id": "desktop-one", "name": "桌面会话", "cwd": cwd, "updatedAt": 1760000000000.625, "status": "pending"},
			{"id": "desktop-busy", "name": "工作中", "cwd": cwd, "status": "running"},
			{"id": "desktop-waiting", "name": "待处理", "cwd": cwd, "status": "awaiting_permission"},
		}
		if _, err := os.Stat(filepath.Join(os.Getenv("CODEBUDDY_CONFIG_DIR"), "hide-desktop-one")); err == nil {
			rows = rows[1:]
		}
		_ = json.NewEncoder(w).Encode(map[string]any{"data": map[string]any{"sessions": rows}})
	}))
	fmt.Fprintf(os.Stderr, "Web UI: http://127.0.0.1:%d/?password=%s\n", port, access)
	scanner, out := bufio.NewScanner(os.Stdin), json.NewEncoder(os.Stdout)
	for scanner.Scan() {
		var request wireRequest
		if json.Unmarshal(scanner.Bytes(), &request) != nil {
			return 1
		}
		if newChatFixtureReply(out, request) {
			continue
		}
		var response any
		switch request.Method {
		case "initialize":
			response = map[string]any{"protocolVersion": 1, "agentCapabilities": map[string]bool{"loadSession": true}}
		case "session/load":
			if request.Params.SessionID != "desktop-one" || request.Params.Cwd != cwd {
				return 1
			}
			response = struct{}{}
		case "session/prompt":
			if request.Params.SessionID != "desktop-one" || !isFixtureText(request.Params.Prompt) {
				return 1
			}
			response = map[string]string{"stopReason": "end_turn"}
		default:
			return 1
		}
		if out.Encode(map[string]any{"jsonrpc": "2.0", "id": request.ID, "result": response}) != nil {
			return 1
		}
	}
	return 0
}
