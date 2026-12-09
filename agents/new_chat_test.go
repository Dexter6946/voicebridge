package agents

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// Stub only the creation flow. The existing provider fixtures still handle
// handshake, transport, capabilities and ordinary list calls.
func newChatFixtureReply(out *json.Encoder, req wireRequest) bool {
	trace := os.Getenv("VOICEBRIDGE_TEST_NEW_TRACE")
	if trace == "" {
		return false
	}
	params := req.Params
	mode := os.Getenv("VOICEBRIDGE_TEST_NEW_FAILURE")
	envelope := map[string]any{"id": req.ID}
	cwd := os.Getenv("VOICEBRIDGE_TEST_NEW_CWD")
	switch req.Method {
	case "project/list":
		envelope["result"] = map[string]any{"data": []any{map[string]any{"id": "native-project", "name": "测试项目", "roots": []any{map[string]string{"path": filepath.Join(cwd, "absent")}, map[string]string{"path": cwd}}}}}
	case "session/list":
		envelope["result"] = acpPage{Sessions: []acpSession{{ID: "existing", Cwd: cwd, Title: "测试项目"}}}
	case "thread/turns/list", "thread/unsubscribe":
		if mode != "desktop-handoff" || params.ThreadID != "created-in-fixture" {
			return false
		}
		if req.Method == "thread/turns/list" {
			envelope["result"] = map[string]any{"data": []codexTurn{{ID: "turn-new", Status: "completed"}}}
		} else {
			if err := os.WriteFile(trace+".unsubscribed", nil, 0600); err != nil {
				return false
			}
			envelope["result"] = map[string]string{"status": "unsubscribed"}
		}
	case "thread/start", "session/new", "turn/start", "session/prompt":
		f, err := os.OpenFile(trace, os.O_WRONLY|os.O_CREATE|os.O_APPEND, 0600)
		if err != nil {
			return false
		}
		_ = json.NewEncoder(f).Encode(map[string]string{"method": req.Method, "cwd": params.Cwd, "project": params.ProjectID, "request": params.ClientMessageID, "thread": params.ThreadID, "session": params.SessionID, "source": params.ThreadSource})
		_ = f.Close()
		switch req.Method {
		case "thread/start":
			project := params.ProjectID
			if mode == "wrong-project" {
				project = "other"
			}
			envelope["result"] = map[string]any{"thread": codexThread{ID: "created-in-fixture", Cwd: params.Cwd, ProjectID: project}}
		case "session/new":
			switch mode {
			case "no-new":
				envelope["error"] = map[string]any{"code": -32601, "message": "unsupported"}
			case "workbuddy-auth-required":
				envelope["error"] = map[string]any{"code": -32000, "message": "Authentication required", "data": map[string]string{"category": "auth"}}
			case "workbuddy-unknown-error":
				envelope["error"] = map[string]any{"code": -32000, "message": "fixture failure", "data": map[string]string{"category": "internal"}}
			default:
				envelope["result"] = map[string]string{"sessionId": "created-in-fixture"}
			}
		case "turn/start", "session/prompt":
			if mode == "dropped-prompt" {
				os.Exit(0)
			}
			if mode == "rejected-prompt" || (req.Method == "turn/start" && !isFixtureText(params.Input)) || (req.Method == "session/prompt" && !isFixtureText(params.Prompt)) {
				envelope["error"] = map[string]any{"code": -32602, "message": "fixture rejection"}
			} else if req.Method == "turn/start" {
				envelope["result"] = map[string]any{"turn": codexTurn{ID: "turn-new", Status: "inProgress"}}
			} else {
				envelope["result"] = map[string]string{"stopReason": "end_turn"}
			}
		}
	default:
		return false
	}
	if req.Method == "session/new" || req.Method == "session/list" || req.Method == "session/prompt" {
		envelope["jsonrpc"] = "2.0"
	}
	_ = out.Encode(envelope)
	return true
}

func prepareNewFixture(t *testing.T) (*Manager, string, string) {
	t.Helper()
	m := setup(t)
	trace := filepath.Join(t.TempDir(), "calls.jsonl")
	cwd := t.TempDir()
	t.Setenv("VOICEBRIDGE_TEST_NEW_TRACE", trace)
	t.Setenv("VOICEBRIDGE_TEST_NEW_CWD", cwd)
	home := codexHome()
	raw, _ := json.Marshal(map[string]any{"local-projects": map[string]any{"visible": sidebarProject{"visible", "测试项目", []string{cwd}}, "offline": sidebarProject{"offline", "旧项目", []string{cwd}}}, "project-order": []string{"visible", "offline"}, "app-server-project-id-by-legacy-project-id-by-host": map[string]any{"local:" + home: map[string]string{"visible": "native-project"}}})
	if err := os.WriteFile(filepath.Join(home, ".codex-global-state.json"), raw, 0600); err != nil {
		t.Fatal(err)
	}
	return m, trace, cwd
}

func newPost(m *Manager, in newChatInput) (int, Response) {
	data, _ := json.Marshal(in)
	return m.Handle(context.Background(), "POST", NewChatPath, data)
}

func newTrace(t *testing.T, path string) []map[string]string {
	t.Helper()
	data, err := os.ReadFile(path)
	if os.IsNotExist(err) {
		return nil
	}
	if err != nil {
		t.Fatal(err)
	}
	var rows []map[string]string
	for _, line := range strings.Split(strings.TrimSpace(string(data)), "\n") {
		var v map[string]string
		if json.Unmarshal([]byte(line), &v) != nil {
			t.Fatal("invalid fixture trace")
		}
		rows = append(rows, v)
	}
	return rows
}

func TestNewCodexScopedChatIsIdempotentAcrossRetries(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROXY", "1")
	m, trace, cwd := prepareNewFixture(t)
	if !get(t, m, "?provider=codex").CanCreateChat || !get(t, m, "?project=visible").CanCreateChat || get(t, m, "?project=offline").CanCreateChat || len(newTrace(t, trace)) != 0 {
		t.Fatal("reading capabilities must not create a conversation")
	}
	in := newChatInput{ID: messageOne, Provider: "codex", ProjectID: "visible", Text: fixture}
	var wg sync.WaitGroup
	var opened atomic.Int32
	for range 5 {
		wg.Go(func() {
			status, a := newPost(m, in)
			if a.OpenOnDesktop {
				opened.Add(1)
			}
			if status != 200 || !a.Accepted || a.TaskID != "codex:created-in-fixture" || a.Title != title(fixture, "") {
				t.Errorf("new chat = %d %+v", status, a)
			}
		})
	}
	wg.Wait()
	rows := newTrace(t, trace)
	if opened.Load() != 1 || len(rows) != 2 || rows[0]["method"] != "thread/start" || rows[0]["source"] != "user" || rows[0]["cwd"] != cwd || rows[0]["project"] != "native-project" || rows[1]["thread"] != "created-in-fixture" || rows[1]["request"] != messageOne {
		t.Fatal("creation or targeting mismatch", rows)
	}
	restarted := New()
	defer restarted.Close()
	if s, a := newPost(restarted, in); s != 200 || a.TaskID != "codex:created-in-fixture" || a.OpenOnDesktop {
		t.Fatal("lost durable acknowledgement", s, a)
	}
	in.Text = "different"
	if s, _ := newPost(restarted, in); s != 409 {
		t.Fatal("request UUID reused with new payload")
	}
	if len(newTrace(t, trace)) != 2 {
		t.Fatal("retry repeated remote operations")
	}
	files, err := os.ReadDir(filepath.Join(os.Getenv("VOICEBRIDGE_CHAT_HOME"), "receipts", messageOne))
	if err != nil {
		t.Fatal(err)
	}
	for _, f := range files {
		v, _ := os.ReadFile(filepath.Join(os.Getenv("VOICEBRIDGE_CHAT_HOME"), "receipts", messageOne, f.Name()))
		if strings.Contains(string(v), "第一段") {
			t.Fatal("receipt retains prompt text")
		}
	}
}

func TestNewCodexChatRemainsSelectedWhileSavedIndexLags(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROXY", "")
	m, trace, _ := prepareNewFixture(t)
	status, receipt := newPost(m, newChatInput{ID: messageOne, Provider: "codex", Text: fixture})
	if status != 200 || !receipt.Accepted || receipt.TaskID == "" {
		t.Fatalf("new chat was not accepted: %d %+v", status, receipt)
	}
	// The fixture accepts creation but has not published the ID to thread/list.
	page := get(t, m, "?provider=codex&selected="+receipt.TaskID)
	if page.UnavailableTaskID != "" || page.SelectedTaskStatus != nil || statusForTask(page.Tasks, receipt.TaskID) != nil {
		t.Fatalf("unpublished chat must have no confirmed status: %+v", page)
	}
	followUp := post(t, m, messageTwo, receipt.TaskID, 409)
	if followUp.Accepted || followUp.ErrorCode != "" || len(newTrace(t, trace)) != 2 {
		t.Fatalf("unconfirmed chat must reject a follow-up without invalidating it: %+v", followUp)
	}
}

func TestPrivateCodexNewChatOpensOnlyAfterWriterRelease(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROXY", "")
	t.Setenv("VOICEBRIDGE_TEST_NEW_FAILURE", "desktop-handoff")
	m, trace, _ := prepareNewFixture(t)
	opened := make(chan string, 2)
	client := m.providers["codex"].(*codex)
	client.openDesktop = func(id string) { opened <- id }
	input := newChatInput{ID: messageOne, Provider: "codex", Text: fixture}
	status, answer := newPost(m, input)
	if status != 200 || !answer.Accepted || answer.TaskID != "codex:created-in-fixture" {
		t.Fatalf("first message was not accepted: %d %+v", status, answer)
	}
	if answer.OpenOnDesktop {
		t.Fatal("desktop was told to open the chat while the private server still owns its writer")
	}
	client.onLocalEvent(client.rpc, "turn/completed", json.RawMessage(`{"threadId":"created-in-fixture","turn":{"id":"turn-new","status":"completed"}}`))
	for deadline := time.Now().Add(3 * time.Second); ; time.Sleep(10 * time.Millisecond) {
		if _, err := os.Stat(trace + ".unsubscribed"); err == nil {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("the relay did not unsubscribe from the completed chat")
		}
	}
	select {
	case id := <-opened:
		t.Fatalf("desktop opened %s before the server released its writer", id)
	default:
	}
	closed := json.RawMessage(`{"threadId":"created-in-fixture"}`)
	client.onLocalEvent(client.rpc, "thread/closed", closed)
	select {
	case id := <-opened:
		if id != "created-in-fixture" {
			t.Fatalf("opened the wrong chat: %s", id)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("the desktop was not notified after the writer was released")
	}
	client.onLocalEvent(client.rpc, "thread/closed", closed)
	if status, answer := newPost(m, input); status != 200 || !answer.Accepted || answer.OpenOnDesktop || len(newTrace(t, trace)) != 2 {
		t.Fatalf("retry repeated creation or desktop opening: %d %+v", status, answer)
	}
	select {
	case id := <-opened:
		t.Fatalf("repeat closure reopened %s", id)
	default:
	}
}

func TestRootAndACPNewChat(t *testing.T) {
	for _, provider := range []string{"codex", "workbuddy", "gateway", "deepseek"} {
		t.Run(provider, func(t *testing.T) {
			m, trace, cwd := prepareNewFixture(t)
			name := provider
			scope := ""
			if provider == "gateway" {
				name = "workbuddy"
				t.Setenv("VOICEBRIDGE_WORKBUDDY_NODE", os.Getenv("VOICEBRIDGE_WORKBUDDY_CLI"))
				t.Setenv("VOICEBRIDGE_WORKBUDDY_CLI", "")
				profile := t.TempDir()
				entry := filepath.Join(profile, "codebuddy-lite-wb.mjs")
				if err := os.WriteFile(entry, nil, 0600); err != nil {
					t.Fatal(err)
				}
				t.Setenv("CODEBUDDY_CONFIG_DIR", profile)
				t.Setenv("VOICEBRIDGE_WORKBUDDY_ENTRY", entry)
			}
			if provider == "workbuddy" {
				scope = cwdProject(cwd).ID
			}
			if !get(t, m, "?provider="+name+"&project="+scope).CanCreateChat {
				t.Fatal("creation not advertised")
			}
			code, ack := newPost(m, newChatInput{ID: messageOne, Provider: name, ProjectID: scope, Text: fixture})
			if code < 200 || code >= 300 || !ack.Accepted || ack.TaskID != name+":created-in-fixture" || ack.Queued != (name != "codex") {
				t.Fatal("chat not accepted", code, ack)
			}
			rows := newTrace(t, trace)
			if len(rows) != 2 {
				t.Fatal("invalid number of operations", rows)
			}
			dir := rows[0]["cwd"]
			if scope == "" {
				if !isChatWorkspace(dir) || cwdProject(dir).ID != "" {
					t.Fatal("unscoped chat did not use a projectless workspace")
				}
				entries, err := os.ReadDir(dir)
				if err != nil || len(entries) != 0 {
					t.Fatal("workspace is not empty")
				}
			} else if dir != cwd {
				t.Fatal("wrong project directory")
			}
			if name != "codex" && (rows[0]["method"] != "session/new" || rows[1]["session"] != "created-in-fixture") {
				t.Fatal("incorrect ACP target")
			}
		})
	}
}

func TestNewChatAmbiguousFailuresNeverRepeat(t *testing.T) {
	for _, mode := range []string{"wrong-project", "dropped-prompt", "rejected-prompt", "no-new"} {
		t.Run(mode, func(t *testing.T) {
			m, trace, _ := prepareNewFixture(t)
			t.Setenv("VOICEBRIDGE_TEST_NEW_FAILURE", mode)
			provider, proj := "codex", "visible"
			if mode == "no-new" || mode == "rejected-prompt" {
				provider, proj = "workbuddy", ""
			}
			in := newChatInput{ID: messageOne, Provider: provider, ProjectID: proj, Text: fixture}
			code, response := newPost(m, in)
			if code < 400 || response.Accepted {
				t.Fatal("failed new chat reported success", code, response)
			}
			if mode != "no-new" && response.TaskID == "" {
				t.Fatal("lost known created thread")
			}
			if mode == "no-new" && get(t, m, "?provider=workbuddy").CanCreateChat {
				t.Fatal("unsupported client still advertises create")
			}
			count := len(newTrace(t, trace))
			if (mode == "wrong-project" || mode == "no-new") && count != 1 {
				t.Fatal("invalid target received prompt")
			}
			restart := New()
			defer restart.Close()
			if s, ans := newPost(restart, in); s != code || ans.TaskID != response.TaskID || len(newTrace(t, trace)) != count {
				t.Fatal("ambiguous attempt was repeated")
			}
		})
	}
}

func TestWorkBuddyNewChatDistinguishesAuthenticationFromUncertainFailure(t *testing.T) {
	for _, scenario := range []struct {
		mode      string
		status    int
		errorCode string
	}{
		{"workbuddy-auth-required", 409, "new_chat_not_started"},
		{"workbuddy-unknown-error", 502, ""},
	} {
		t.Run(scenario.mode, func(t *testing.T) {
			m, trace, _ := prepareNewFixture(t)
			t.Setenv("VOICEBRIDGE_TEST_NEW_FAILURE", scenario.mode)
			in := newChatInput{ID: messageOne, Provider: "workbuddy", Text: fixture}
			status, response := newPost(m, in)
			if status != scenario.status || response.ErrorCode != scenario.errorCode || response.TaskID != "" || response.Accepted {
				t.Fatalf("unexpected creation receipt: %d %+v", status, response)
			}
			if scenario.errorCode != "" && !strings.Contains(response.Error, "登录") {
				t.Fatal("authentication failure omits the login action")
			}
			restart := New()
			defer restart.Close()
			if replayStatus, replay := newPost(restart, in); replayStatus != status || replay.Error != response.Error || replay.ErrorCode != response.ErrorCode {
				t.Fatal("creation result was not replayed consistently")
			}
			if calls := newTrace(t, trace); len(calls) != 1 || calls[0]["method"] != "session/new" {
				t.Fatalf("unexpected WorkBuddy calls: %v", calls)
			}
		})
	}
}
