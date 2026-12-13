package agents

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
)

func TestOpenCodeLocalServerBoundary(t *testing.T) {
	for _, s := range []string{"http://host:5555", "http://192.168.1.2:4000", "http://127.0.0.1:5555?token=foo", "https://127.0.0.1:6666", "http://user@localhost:5020", "http://localhost:8000/share", "http://localhost:80", "http://localhost:65536"} {
		if openCodeLocalURL(s) != "" {
			t.Error("accepted nonlocal or invalid URL", s)
		}
	}
	if openCodeLocalURL("http://localhost:4096/") != "http://127.0.0.1:4096" || openCodeLocalURL("http://[::1]:4096") != "http://[::1]:4096" {
		t.Fatal("invalid loopback handling")
	}
	var followed atomic.Bool
	s := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path != "/api/info" {
			followed.Store(true)
		}
		http.Redirect(w, r, "/other", 307)
	}))
	defer s.Close()
	o := newOpenCodeDesktop(t.TempDir())
	defer o.close()
	o.base = s.URL
	if code, err := o.call(context.Background(), "GET", "/api/info", nil, &openCodeInfo{}); err == nil || code != 307 || followed.Load() {
		t.Fatal("followed server redirect")
	}
}

func TestOpenCodeDesktopSelectionAndAcknowledgement(t *testing.T) {
	m := setup(t)
	defer m.Close()
	root := t.TempDir()
	project, foreign := t.TempDir(), t.TempDir()
	activeRoot := root
	m.EnableDesktopSessions(func(name string) string {
		if name == "opencode" {
			return activeRoot
		}
		return ""
	})
	o := newOpenCodeDesktop(root)
	d := m.providers["opencode"].(*desktopSource)
	d.backend = o
	d.bound = desktopBinding{root: root}
	var mode atomic.Value
	mode.Store("")
	var prompts, created, paired atomic.Int32
	row := func(id, cwd string, ts float64) openCodeRow {
		r := openCodeRow{ID: id, Title: "同名聊天"}
		r.Location.Directory = cwd
		r.Time.Updated = ts
		return r
	}
	info := openCodeInfo{PID: 5432, Version: "2.0.0"}
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		respond := func(v any) {
			if err := json.NewEncoder(w).Encode(v); err != nil {
				t.Error(err)
			}
		}
		if r.URL.Path == "/auth/connect/local-pair" {
			if r.Header.Get("Authorization") != "" || r.Header.Get("Accept") != "application/json" {
				t.Error("unsafe pairing headers")
			}
			paired.Add(1)
			respond(map[string]string{"token": "temporary"})
			return
		}
		if user, pass, ok := r.BasicAuth(); !ok || user != "opencode" || pass != "temporary" {
			t.Error("unexpected server auth")
			w.WriteHeader(401)
			return
		}
		switch r.Method + " " + r.URL.Path {
		case "GET /api/info":
			respond(info)
		case "GET /api/session":
			if r.URL.Query().Get("cursor") == "next+" {
				respond(map[string]any{"data": []openCodeRow{row("ses_two", project, 200), row("ses_foreign", foreign, 50)}, "cursor": map[string]any{"next": nil}})
				return
			}
			if r.URL.Query().Get("archived") != "false" {
				t.Error("archived filter")
			}
			child := row("ses_child", project, 300)
			child.Parent = "ses_one"
			retired := row("ses_archived", project, 10)
			ts := float64(400)
			retired.Time.Archived = &ts
			respond(map[string]any{"data": []openCodeRow{row("ses_one", project, 100), child, retired, row("not-a-session", project, 44)}, "cursor": map[string]string{"next": "next+"}})
		case "GET /api/session/active":
			busy := map[string]any{"ses_one": map[string]string{"type": "running"}}
			if mode.Load() == "busy" {
				busy["ses_two"] = map[string]string{"type": "running"}
			}
			respond(map[string]any{"data": busy})
		case "GET /api/session/ses_two":
			record := row("ses_two", project, 200)
			switch mode.Load() {
			case "moved":
				record.Location.Directory = foreign
			case "wrong":
				record.ID = "ses_one"
			case "gone":
				w.WriteHeader(404)
				return
			}
			respond(map[string]any{"data": record})
		case "POST /api/session":
			var create openCodeRow
			if err := json.NewDecoder(r.Body).Decode(&create); err != nil || create.Location.Directory != project || create.Title != title(fixture, "") || create.ID != "ses_"+strings.ReplaceAll(messageTwo, "-", "") {
				t.Errorf("create %+v %v", create, err)
			}
			created.Add(1)
			respond(map[string]any{"data": create})
		default:
			id, found := strings.CutPrefix(r.URL.Path, "/api/session/")
			id, ok := strings.CutSuffix(id, "/prompt")
			if !found || !ok || r.Method != "POST" || (id != "ses_two" && id != "ses_"+strings.ReplaceAll(messageTwo, "-", "")) {
				t.Errorf("unexpected call %s %s", r.Method, r.URL.Path)
				w.WriteHeader(404)
				return
			}
			var p map[string]string
			if json.NewDecoder(r.Body).Decode(&p) != nil || p["text"] != fixture || p["delivery"] != "queue" || !strings.HasPrefix(p["id"], "msg_") {
				t.Errorf("prompt %+v", p)
			}
			prompts.Add(1)
			if mode.Load() == "mismatch" {
				id = "ses_one"
			}
			respond(map[string]any{"data": map[string]any{"id": p["id"], "type": "user", "sessionID": id, "payload": map[string]string{"text": fixture}}})
		}
	}))
	defer server.Close()
	info.URLs = []string{"http://192.168.1.2:4096", server.URL}
	o.command = func(ctx context.Context, method, path string, v any) error {
		var data any
		switch method + " " + path {
		case "GET /api/info":
			data = info
		case "POST /api/pair":
			data = map[string]any{"code": "local-pair", "expires_in": 60}
		default:
			return fmt.Errorf("unexpected command")
		}
		raw, _ := json.Marshal(data)
		return json.Unmarshal(raw, v)
	}
	q := "?provider=opencode&project=" + cwdProject(project).ID + "&selected=opencode:ses_two"
	if code, _ := m.Handle(context.Background(), "GET", ListPath+q+"&cursor=invalid", nil); code != 400 || paired.Load() != 0 {
		t.Fatal("invalid cursor reached desktop")
	}
	page := get(t, m, q)
	if !page.CanCreateChat || len(page.Tasks) != 2 || page.Tasks[0].ID != "opencode:ses_two" || page.Tasks[1].CanSend ||
		len(page.Projects) != 2 || page.SelectedTaskStatus == nil || page.SelectedTaskStatus.ID != page.Tasks[0].ID {
		t.Fatalf("bad desktop page %+v", page)
	}
	target := page.Tasks[0].ID
	post(t, m, messageOne, "opencode:ses_foreign", 409)
	activeRoot = ""
	post(t, m, messageOne, target, 409)
	activeRoot = root
	for _, failure := range []string{"busy", "moved", "wrong", "gone"} {
		mode.Store(failure)
		post(t, m, messageOne, target, 409)
	}
	if prompts.Load() != 0 {
		t.Fatal("sent while stale or busy")
	}
	mode.Store("")
	for i := 0; i < 2; i++ {
		r := post(t, m, messageOne, target, 202)
		if !r.Accepted || !r.Queued || r.TaskID != target {
			t.Fatal(r)
		}
		code, n := newPost(m, newChatInput{ID: messageTwo, Provider: "opencode", ProjectID: cwdProject(project).ID, Text: fixture})
		if code != 202 || !n.Queued || !n.Accepted || !strings.HasPrefix(n.TaskID, "opencode:ses_") {
			t.Fatalf("new %v %+v", code, n)
		}
	}
	if created.Load() != 1 || prompts.Load() != 2 || paired.Load() != 1 {
		t.Fatalf("duplicate messages, creates, or pairing: %d/%d/%d", prompts.Load(), created.Load(), paired.Load())
	}
	mode.Store("mismatch")
	for i := 0; i < 2; i++ {
		if r := post(t, m, "da7a03e5-79a1-4750-a2f9-47b38cb41419", target, 502); r.Accepted {
			t.Fatal("accepted mismatched response")
		}
	}
	if prompts.Load() != 3 {
		t.Fatal("replayed an ambiguous delivery")
	}
	// The current desktop tab is a distinct destination. Never infer it
	// from the first row, the previous selection or the most recent write.
	mode.Store("")
	current := openCodeTab{ID: "ses_two", Title: "同名聊天", Directory: project}
	snapshot := current
	reads := 0
	d.openTab = func(context.Context) openCodeTab {
		reads++
		if reads == 2 {
			return openCodeTab{}
		}
		return snapshot
	}
	const currentID = "91593b40-13cb-4f6c-a28d-648da75f1597"
	post(t, m, currentID, "opencode:foreground", 409)
	snapshot.Title = "过期标签"
	post(t, m, currentID, "opencode:foreground", 409)
	snapshot = current
	snapshot.Directory = foreign
	post(t, m, currentID, "opencode:foreground", 409)
	snapshot = current
	mode.Store("busy")
	post(t, m, currentID, "opencode:foreground", 409)
	if prompts.Load() != 3 {
		t.Fatal("sent despite a changed or inconsistent tab")
	}
	mode.Store("")
	o.selected = map[string]string{}
	for i := 0; i < 2; i++ {
		r := post(t, m, currentID, "opencode:foreground", 202)
		if !r.Accepted || r.TaskID != "opencode:ses_two" {
			t.Fatalf("wrong current chat %+v", r)
		}
	}
	if prompts.Load() != 4 {
		t.Fatal("current tab sent twice")
	}
	post(t, m, "201bd001-98b1-4cd5-b663-6a4acb019495", "opencode:ses_two", 409)
}

func TestOpenCodeSelectedTabProof(t *testing.T) {
	const path = "sidecar\n/server/c2lkZWNhcg/session/ses_abc"
	const title = "演示 · OpenCode"
	project := t.TempDir()
	state := func(tabs any, recent string, info any) map[string]json.RawMessage {
		out := map[string]json.RawMessage{}
		for key, value := range map[string]any{"tabs": tabs, "tabs.recent": map[string]string{"key": recent}, "tabs.info": info} {
			out[key], _ = json.Marshal(value)
		}
		return out
	}
	info := map[string]any{path: map[string]any{"directory": project, "title": "演示"}}
	item := map[string]string{"type": "session", "server": "sidecar", "sessionId": "ses_abc"}
	one := []any{item, map[string]string{"type": "draft", "server": "sidecar"}}
	ok := state(one, path, info)
	got := parseOpenCodeTab(ok, title)
	if got.ID != "ses_abc" || got.Title != "演示" || got.Directory != project {
		t.Fatalf("wrong proof: %+v", got)
	}
	for _, bad := range []map[string]json.RawMessage{
		nil, state(one, "", info), state(one, path+"/diff", info), state(one, "remote"+path, info), state(one, path, nil),
		state([]any{item, item}, path, info), state([]any{}, path, info), state([]any{map[string]string{"type": "session", "server": "remote", "sessionId": "ses_abc"}}, path, info),
		state([]any{map[string]string{"type": "session", "server": "sidecar", "sessionId": "ses_abc", "routeSessionId": "ses_child"}}, path, info),
	} {
		if parseOpenCodeTab(bad, title).ID != "" {
			t.Error("ambiguous or stale tab accepted")
		}
	}
	for _, other := range []string{"", "OpenCode", "另一对话 · OpenCode", "演示", "演示 · OpenCode (2)"} {
		if parseOpenCodeTab(ok, other).ID != "" {
			t.Error("unverified window title accepted")
		}
	}
	info[path+"2"] = info[path]
	another := map[string]string{"type": "session", "server": "sidecar", "sessionId": "ses_abc2"}
	if parseOpenCodeTab(state([]any{item, another}, path, info), title).ID != "" {
		t.Fatal("duplicate titles")
	}
}
