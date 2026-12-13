package agents

import (
	"bufio"
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"slices"
	"testing"
	"time"
)

const (
	messageOne = "19e84da9-fa19-464c-90ea-ee883fcc8ca2"
	messageTwo = "15657b2c-ca65-45ee-aa61-d3f6593aebd2"
	fixture    = "第一段\n第二段 🚀"
)

func TestMain(m *testing.M) {
	if os.Getenv("VOICEBRIDGE_TEST_PROVIDER") == "1" && os.Getenv("VOICEBRIDGE_DESKTOP_FIXTURE") != "" &&
		(len(os.Args) == 2 && os.Args[1] == "acp" || len(os.Args) == 3 && filepath.Base(os.Args[1]) == "cli-entry.js" && os.Args[2] == "--acp") {
		os.Exit(runDesktopACPFixture())
	}
	if os.Getenv("VOICEBRIDGE_TEST_PROVIDER") == "1" && len(os.Args) > 1 &&
		filepath.Base(os.Args[1]) == "codebuddy-lite-wb.mjs" {
		os.Exit(runWorkBuddyGatewayFixture(os.Args[2:]))
	}
	if os.Getenv("VOICEBRIDGE_TEST_PROVIDER") == "1" && len(os.Args) > 1 &&
		slices.Contains([]string{"app-server", "--acp"}, os.Args[1]) {
		os.Exit(runFixture(os.Args[1] == "--acp", slices.Contains(os.Args[2:], "proxy"), false))
	}
	if os.Getenv("VOICEBRIDGE_TEST_PROVIDER") == "1" && slices.Equal(os.Args[1:], []string{"--profile", "acp"}) {
		os.Exit(runFixture(true, false, true))
	}
	os.Exit(m.Run())
}

func setup(t *testing.T) *Manager {
	t.Helper()
	executable, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("VOICEBRIDGE_TEST_PROVIDER", "1")
	t.Setenv("CODEX_HOME", t.TempDir())
	t.Setenv("VOICEBRIDGE_CHAT_HOME", t.TempDir())
	t.Setenv("VOICEBRIDGE_CODEX", executable)
	t.Setenv("VOICEBRIDGE_WORKBUDDY_CLI", executable)
	t.Setenv("VOICEBRIDGE_DEEPSEEK_CLI", executable)
	m := New()
	t.Cleanup(m.Close)
	return m
}

func get(t *testing.T, m *Manager, query string) Response {
	t.Helper()
	status, reply := m.Handle(context.Background(), "GET", ListPath+query, nil)
	if status != 200 || !reply.OK {
		t.Fatalf("GET task list = %d %s", status, reply.Error)
	}
	return reply
}

func post(t *testing.T, m *Manager, id, task string, expected int) Response {
	t.Helper()
	body, err := json.Marshal(message{ID: id, TaskID: task, Text: fixture})
	if err != nil {
		t.Fatal(err)
	}
	status, reply := m.Handle(context.Background(), "POST", MessagePath, body)
	if status != expected {
		t.Fatalf("POST task message = %d %s; want %d", status, reply.Error, expected)
	}
	return reply
}

func TestCodexSavedListAndDirectedDelivery(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROXY", "")
	m := setup(t)
	tasks := get(t, m, "?provider=codex")
	if tasks.Source != "saved" || tasks.NextCursor != "fixture+=" || len(tasks.Tasks) != 2 {
		t.Fatalf("first page = %+v", tasks)
	}
	if tasks.Tasks[0].Status != "completed" || !tasks.Tasks[0].CanSend ||
		tasks.Tasks[1].Status != "savedRunning" || tasks.Tasks[1].CanSend {
		t.Fatalf("saved states = %+v", tasks.Tasks)
	}
	if len(get(t, m, "?provider=codex&cursor=fixture%2B%3D").Tasks) != 0 {
		t.Fatal("last page should be empty")
	}
	post(t, m, messageTwo, "codex:other", 409)
	post(t, m, messageTwo, "codex:busy", 409)
	if ack := post(t, m, messageOne, "codex:first", 200); !ack.Accepted || ack.Queued {
		t.Fatalf("expected accepted turn, got %+v", ack)
	}
	if !post(t, m, messageOne, "codex:first", 200).Accepted {
		t.Fatal("retry should return the original receipt")
	}
	post(t, m, messageOne, "codex:busy", 409)
}

func TestCodexSharedApprovalsAndSteering(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROXY", "1")
	m := setup(t)
	page := get(t, m, "?provider=codex")
	if page.Source != "shared" || len(page.Tasks) != 2 || page.Tasks[1].Status != "waiting" {
		t.Fatalf("shared states = %+v", page)
	}
	post(t, m, messageOne, "codex:busy", 200)
}

func TestWorkBuddyACPAndOwnRunState(t *testing.T) {
	m := setup(t)
	page := get(t, m, "?provider=workbuddy")
	if page.Source != "local" || len(page.Tasks) != 1 || page.Tasks[0].Status != "unknown" || !page.Tasks[0].CanSend {
		t.Fatalf("ACP page = %+v", page)
	}
	reply := post(t, m, messageOne, "workbuddy:buddy", 202)
	if !reply.OK || !reply.Accepted || !reply.Queued {
		t.Fatalf("ACP queue response = %+v", reply)
	}
	if !post(t, m, messageOne, "workbuddy:buddy", 202).Queued {
		t.Fatal("ACP retry should use the queue receipt")
	}
	end := time.Now().Add(2 * time.Second)
	for time.Now().Before(end) {
		if get(t, m, "?provider=workbuddy").Tasks[0].Status == "completed" {
			return
		}
		time.Sleep(10 * time.Millisecond)
	}
	t.Fatal("ACP completion did not update the task")
}

func TestDeepSeekResumeAndDirectedSend(t *testing.T) {
	m := setup(t)
	page := get(t, m, "?provider=deepseek")
	if len(page.Tasks) != 1 || page.Tasks[0].ID != "deepseek:buddy" ||
		!page.Tasks[0].CanSend || len(page.Projects) != 1 || !page.CanCreateChat {
		t.Fatalf("DeepSeek page = %+v", page)
	}
	if !post(t, m, messageOne, "deepseek:buddy", 202).Accepted ||
		!post(t, m, messageOne, "deepseek:buddy", 202).Accepted {
		t.Fatal("direct send and its retry must share the original receipt")
	}
	p := m.providers["deepseek"].(*acpProvider)
	p.mu.Lock()
	loaded := p.loaded["buddy"]
	p.mu.Unlock()
	if loaded {
		t.Fatal("DeepSeek writer lock not released after the turn")
	}
}

type wireRequest struct {
	ID     json.RawMessage `json:"id"`
	Method string          `json:"method"`
	Params struct {
		ThreadID           string              `json:"threadId"`
		ThreadSource       string              `json:"threadSource"`
		IncludedThreadIDs  []string            `json:"includedThreadIds"`
		CurrentAccountOnly bool                `json:"currentAccountOnly"`
		Cursor             string              `json:"cursor"`
		Limit              int                 `json:"limit"`
		SortKey            string              `json:"sortKey"`
		SortDirection      string              `json:"sortDirection"`
		ExcludeTurns       bool                `json:"excludeTurns"`
		ExpectedTurnID     string              `json:"expectedTurnId"`
		ClientMessageID    string              `json:"clientUserMessageId"`
		SessionID          string              `json:"sessionId"`
		Cwd                string              `json:"cwd"`
		ProjectID          string              `json:"projectId"`
		Input              []map[string]string `json:"input"`
		Prompt             []map[string]string `json:"prompt"`
	} `json:"params"`
}

func runFixture(acp, proxy, resumeOnly bool) int {
	if proxy && os.Getenv("VOICEBRIDGE_TEST_PROXY") != "1" {
		return 1
	}
	scanner, out := bufio.NewScanner(os.Stdin), json.NewEncoder(os.Stdout)
	busy := threadStatus{Type: "notLoaded"}
	if proxy {
		busy = threadStatus{Type: "active", Flags: []string{"waitingOnApproval"}}
	}
	rows := []codexThread{
		{ID: "first", Name: "正向任务", Status: threadStatus{Type: "notLoaded"}},
		{ID: "busy", Name: "进行中的任务", Status: busy},
	}
	cwd, _ := os.Getwd()
	delivered, resumed := false, false
	for scanner.Scan() {
		var request wireRequest
		if json.Unmarshal(scanner.Bytes(), &request) != nil {
			return 1
		}
		params := request.Params
		if newChatFixtureReply(out, request) {
			continue
		}
		var result any
		switch request.Method {
		case "initialize":
			if acp {
				sessions := map[string]any{"list": struct{}{}}
				if resumeOnly {
					sessions["resume"] = struct{}{}
					sessions["close"] = struct{}{}
				}
				result = map[string]any{"protocolVersion": 1, "agentCapabilities": map[string]any{
					"loadSession": !resumeOnly, "sessionCapabilities": sessions}}
			} else {
				result = map[string]string{"userAgent": "codex-fixture"}
			}
		case "initialized":
			continue
		case "project/list":
			result = map[string]any{"data": []any{}}
			if os.Getenv("VOICEBRIDGE_TEST_PROJECTS") == "1" {
				result = map[string]any{"data": []any{nativeProject{ID: "many", Name: "同名"}, nativeProject{ID: "rare", Name: "同名"}}}
			}
		case "thread/list":
			if !params.CurrentAccountOnly {
				return 1
			}
			result = codexPage{Data: rows, NextCursor: "fixture+="}
			if params.Cursor == "fixture+=" {
				result = codexPage{}
			}
			if os.Getenv("VOICEBRIDGE_TEST_PROJECTS") == "1" {
				if params.SortKey != "updated_at" || params.SortDirection != "desc" {
					return 1
				}
				result = projectFixturePage(params.Cursor, params.Limit)
			}
			if len(params.IncludedThreadIDs) > 0 {
				result = codexPage{}
				for _, row := range rows {
					if row.ID == params.IncludedThreadIDs[0] {
						result = codexPage{Data: []codexThread{row}}
					}
				}
			}
		case "thread/turns/list":
			row := codexTurn{ID: "last", Status: "completed"}
			if params.ThreadID == "busy" {
				row.Status = "inProgress"
			}
			result = map[string]any{"data": []codexTurn{row}}
		case "thread/resume":
			if os.Getenv("VOICEBRIDGE_TEST_WRITER_CONFLICT") == "1" {
				_ = out.Encode(map[string]any{"id": request.ID, "error": rpcError{Code: -32603, Message: "thread already has an active writer"}})
				continue
			}
			if params.ThreadID != "first" || !params.ExcludeTurns {
				return 1
			}
			resumed = true
			result = map[string]any{"thread": codexThread{ID: "first", Status: threadStatus{Type: "idle"}}}
		case "turn/start", "turn/steer":
			start := request.Method == "turn/start"
			uiFixture := os.Getenv("VOICEBRIDGE_TEST_UI") == "1"
			if delivered || (!uiFixture && params.ClientMessageID != messageOne) ||
				(uiFixture && !requestID.MatchString(params.ClientMessageID)) || !isFixtureText(params.Input) {
				return 1
			}
			if start {
				if proxy || !resumed || params.ThreadID != "first" {
					return 1
				}
				result = map[string]codexTurn{"turn": {ID: "new-turn", Status: "inProgress"}}
			} else {
				if !proxy || params.ThreadID != "busy" || params.ExpectedTurnID != "last" {
					return 1
				}
				result = map[string]string{"turnId": "last"}
			}
			delivered = true
		case "session/list":
			result = acpPage{Sessions: []acpSession{{ID: "buddy", Cwd: cwd, Title: "WorkBuddy fixture"}}}
			if os.Getenv("VOICEBRIDGE_TEST_PROJECTS") == "1" {
				result = buddyFixturePage(params.Cursor)
			}
		case "session/load", "session/resume":
			if (request.Method == "session/resume") != resumeOnly || params.SessionID != "buddy" || params.Cwd != cwd {
				return 1
			}
			resumed = true
			result = struct{}{}
		case "session/prompt":
			if params.SessionID != "buddy" || !resumed || delivered || !isFixtureText(params.Prompt) {
				return 1
			}
			delivered = true
			result = map[string]string{"stopReason": "end_turn"}
		case "session/close":
			if !resumeOnly || (params.SessionID != "buddy" && params.SessionID != "created-in-fixture") {
				return 1
			}
			resumed = false
			result = struct{}{}
		default:
			return 1
		}
		envelope := map[string]any{"id": request.ID, "result": result}
		if acp {
			envelope["jsonrpc"] = "2.0"
		}
		if out.Encode(envelope) != nil {
			return 1
		}
	}
	return 0
}

func isFixtureText(blocks []map[string]string) bool {
	want := fixture
	if os.Getenv("VOICEBRIDGE_TEST_UI") == "1" {
		want = "VB followup"
	}
	return len(blocks) == 1 && blocks[0]["type"] == "text" && blocks[0]["text"] == want
}
