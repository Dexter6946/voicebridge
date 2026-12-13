package agents

import (
	"bufio"
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

// Exercise the actual launcher, JSON-RPC transport and workspace checks
// without invoking a real assistant, opening a project or using credentials.
func runDesktopACPFixture() int {
	root := os.Getenv("VOICEBRIDGE_DESKTOP_FIXTURE")
	supportsClose := os.Getenv("VOICEBRIDGE_ACP_CLOSE") == "1"
	cwd := filepath.Join(root, "work")
	if len(os.Args) != 3 {
		return 1
	}
	{
		// On macOS the temporary workspace can be under /var while the
		// child process sees /private/var. Check the actual directory.
		wd, err := os.Stat(".")
		expected, expectedErr := os.Stat(cwd)
		if err != nil || expectedErr != nil || !os.SameFile(wd, expected) ||
			os.Getenv("QWEN_CONVERSATIONS_DIR") != filepath.Join(root, "conversations") {
			return 1
		}
	}
	trace, err := os.OpenFile(filepath.Join(root, "trace"), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0600)
	if err != nil {
		return 2
	}
	defer trace.Close()
	scan := bufio.NewScanner(os.Stdin)
	out := json.NewEncoder(os.Stdout)
	for scan.Scan() {
		var r wireRequest
		if json.Unmarshal(scan.Bytes(), &r) != nil {
			return 3
		}
		args := r.Params
		if _, err := trace.WriteString(r.Method + " " + args.SessionID + "\n"); err != nil {
			return 4
		}
		var result any = map[string]any{}
		switch r.Method {
		case "initialize":
			caps := map[string]any{"list": map[string]any{}, "resume": map[string]any{}}
			if supportsClose {
				caps["close"] = map[string]any{}
			}
			result = map[string]any{"protocolVersion": 1, "agentCapabilities": map[string]any{"loadSession": true, "sessionCapabilities": caps}}
		case "session/list":
			if args.Cwd != cwd {
				return 5
			}
			here := cwd
			sexp := "idle"
			if _, err := os.Stat(filepath.Join(root, "moved")); err == nil {
				here = filepath.Join(root, "other")
			}
			if _, err := os.Stat(filepath.Join(root, "archived")); err == nil {
				sexp = "archived"
			}
			if args.Cursor == "" {
				result = acpPage{NextCursor: "second", Sessions: []acpSession{
					{ID: "one", Title: "同名任务", Cwd: cwd, Status: "idle"}, {ID: "archived", Cwd: cwd, Status: "archived"},
					{ID: "busy", Cwd: cwd, Status: "running"}, {ID: "remote", Cwd: "//remote/share", Status: "idle"},
				}}
			} else if args.Cursor == "second" {
				result = acpPage{Sessions: []acpSession{
					{ID: "two", Title: "同名任务", Cwd: here, Status: sexp},
					{ID: "unexpected", Cwd: filepath.Join(root, "other"), Status: "idle"},
				}}
			} else {
				return 6
			}
		case "session/resume":
			if args.SessionID != "two" || args.Cwd != cwd {
				return 7
			}
		case "session/close":
			if !supportsClose || args.SessionID == "" {
				return 8
			}
		case "session/new":
			if args.Cwd != cwd {
				return 9
			}
			result = acpSession{ID: "created", Cwd: cwd}
		case "session/prompt":
			if !isFixtureText(args.Prompt) || (args.SessionID != "two" && args.SessionID != "created") {
				return 10
			}
			if _, err := os.Stat(filepath.Join(root, "delay")); err == nil {
				until := time.Now().Add(5 * time.Second)
				for time.Now().Before(until) {
					if _, err := os.Stat(filepath.Join(root, "continue")); err == nil {
						break
					}
					time.Sleep(10 * time.Millisecond)
				}
			}
			result = map[string]string{"stopReason": "end_turn"}
		default:
			return 11
		}
		if out.Encode(map[string]any{"jsonrpc": "2.0", "id": r.ID, "result": result}) != nil {
			return 12
		}
	}
	return 0
}

func writeDesktopFixture(t *testing.T, path string, content []byte) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, content, 0700); err != nil {
		t.Fatal(err)
	}
}

func prepareDesktopFixture(t *testing.T, name string) (*Manager, string, *string) {
	t.Helper()
	m := setup(t)
	root := t.TempDir()
	for _, key := range []string{"APPDATA", "XDG_CONFIG_HOME", "HOME", "VOICEBRIDGE_DESKTOP_FIXTURE"} {
		t.Setenv(key, root)
	}
	for _, dir := range []string{"work", "other", "conversations"} {
		if err := os.Mkdir(filepath.Join(root, dir), 0700); err != nil {
			t.Fatal(err)
		}
	}
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	runtimeRoot := root
	if runtime.GOOS == "darwin" {
		runtimeRoot = desktopResources(root)
	}
	dir := filepath.Join(runtimeRoot, "runtime", "qwen-code")
	node := filepath.Join(dir, "node", "node.exe")
	if runtime.GOOS != "windows" {
		node = filepath.Join(dir, "node", "bin", "node")
	}
	data, err := os.ReadFile(exe)
	if err != nil {
		t.Fatal(err)
	}
	writeDesktopFixture(t, node, data)
	writeDesktopFixture(t, filepath.Join(dir, "lib", "cli-entry.js"), nil)
	state, _ := json.Marshal(qwenState{Workspace: filepath.Join(root, "work"), Conversations: filepath.Join(root, "conversations")})
	if !strings.HasPrefix(qwenStatePath(), root) {
		t.Fatal("fixture config path is not isolated")
	}
	writeDesktopFixture(t, qwenStatePath(), state)
	active := root
	m.EnableDesktopSessions(func(n string) string {
		if n == name {
			return active
		}
		return ""
	})
	return m, root, &active
}

func TestDesktopWindowHistoryAndCreateTogether(t *testing.T) {
	const name = "qwen"
	m, _, _ := prepareDesktopFixture(t, name)
	defer m.Close()
	m.listPresence = func(provider string) bool { return provider == name }
	calls := 0
	m.EnableDesktopComposers(func(_ context.Context, request, provider, text string) (int, Response) {
		calls++
		return 200, Response{OK: true, Accepted: true, TaskID: provider + ":foreground"}
	})
	q := "?provider=" + name + "&selected=" + name + ":foreground"
	page := get(t, m, q)
	window := name + ":foreground"
	if !page.CanCreateChat || len(page.Tasks) < 3 || page.Tasks[0].ID != window ||
		!page.Tasks[0].CanSend || page.Tasks[0].Status != "foreground" ||
		page.UnavailableTaskID != "" || page.SelectedTaskStatus == nil || page.SelectedTaskStatus.ID != window {
		t.Fatalf("expected all three choices, got %+v", page)
	}
	project := get(t, m, "?provider="+name+"&project="+page.Projects[0].ID)
	for _, task := range project.Tasks {
		if task.ID == window {
			t.Fatal("a foreground target is not bound to a project")
		}
	}
	post(t, m, messageOne, window, 200)
	if reply := post(t, m, messageTwo, name+":two", 202); reply.TaskID != name+":two" {
		t.Fatalf("missing confirmation of selected chat: %+v", reply)
	}
	if calls != 1 {
		t.Fatalf("expected a single explicit window send, got %d", calls)
	}
}

func TestReleaseRequiresACompleteDesktop(t *testing.T) {
	root := t.TempDir()
	for _, key := range []string{"APPDATA", "XDG_CONFIG_HOME", "HOME"} {
		t.Setenv(key, root)
	}
	for _, platform := range []string{"windows", "darwin", "unknown"} {
		m := setup(t)
		m.EnableDesktopSessions(func(string) string { return root })
		m.EnableDesktopComposers(nil)
		m.RestrictDesktopRelease(platform)
		for _, name := range []string{"claude", "cursor", "trae", "antigravity", "doubaowork", "kimi", "qwen", "opencode"} {
			released := platform == "windows" && (name == "opencode" || name == "kimi" || name == "qwen")
			if m.Supports(name) != released {
				t.Fatalf("wrong release %s on %s", name, platform)
			}
			status, page := m.Handle(context.Background(), "GET", ListPath+"?provider="+name, nil)
			if page.OK || len(page.Tasks) > 0 || (!released && status != 404) {
				t.Fatalf("incomplete list for %s on %s: %+v", name, platform, page)
			}
		}
		m.Close()
	}
	m, _, _ := prepareDesktopFixture(t, "qwen")
	defer m.Close()
	m.EnableSessionWindows(nil)
	m.RestrictDesktopRelease("windows")
	get(t, m, "?provider=qwen")
	d := m.providers["qwen"].(*desktopSource)
	b := d.backend.(*acpProvider)
	b.mu.Lock()
	b.newUnsupported = true
	b.mu.Unlock()
	if status, page := m.Handle(context.Background(), "GET", ListPath+"?provider=qwen", nil); status != 409 || page.OK || len(page.Tasks) != 0 {
		t.Fatalf("an old companion without new chat leaked a partial catalogue: %+v", page)
	}
}

func TestDesktopACPHistoryCreateAndRetry(t *testing.T) {
	const name = "qwen"
	for _, mode := range []string{"0", "1"} {
		t.Run("close="+mode, func(t *testing.T) {
			t.Setenv("VOICEBRIDGE_ACP_CLOSE", mode)
			m, root, active := prepareDesktopFixture(t, name)
			defer m.Close()
			query := "?provider=" + name + "&selected=" + name + ":two"
			target := name + ":two"
			*active = ""
			if status, _ := m.Handle(context.Background(), "GET", ListPath+query, nil); status != 409 {
				t.Fatal("CLI alone enabled a desktop")
			}
			*active = root
			page := get(t, m, query)
			want := 3
			if len(page.Tasks) != want || !page.CanCreateChat || page.SelectedTaskStatus == nil || page.SelectedTaskStatus.ID != target {
				t.Fatalf("list %+v", page)
			}
			for _, r := range page.Tasks {
				if r.ID == name+":busy" && r.CanSend {
					t.Fatal("busy task enabled")
				}
			}
			post(t, m, messageOne, name+":busy", 409)
			post(t, m, messageOne, name+":unknown", 409)
			*active = ""
			post(t, m, messageOne, target, 409)
			*active = root
			for i := 0; i < 2; i++ {
				if r := post(t, m, messageOne, target, 202); !r.Accepted || !r.Queued {
					t.Fatalf("missing acceptance: %+v", r)
				}
			}
			in := newChatInput{ID: messageTwo, Provider: name, Text: fixture, ProjectID: cwdProject(filepath.Join(root, "work")).ID}
			{
				stale := in
				stale.ProjectID = ""
				if s, r := newPost(m, stale); s != 409 || r.ErrorCode != "new_chat_not_started" {
					t.Fatalf("unbound workspace %+v", r)
				}
			}
			for i := 0; i < 2; i++ {
				if s, r := newPost(m, in); s != 202 || !r.Accepted || r.TaskID != name+":created" {
					t.Fatalf("new chat: %d %+v", s, r)
				}
			}
			data, err := os.ReadFile(filepath.Join(root, "trace"))
			if err != nil {
				t.Fatal(err)
			}
			trace := string(data)
			if strings.Count(trace, "session/prompt two\n") != 1 || strings.Count(trace, "session/prompt created\n") != 1 ||
				strings.Count(trace, "session/resume two\n") != 1 || strings.Count(trace, "session/new ") != 1 ||
				strings.Contains(trace, "session/load") || mode == "1" && strings.Count(trace, "session/close ") != 2 ||
				mode == "0" && strings.Count(trace, "initialize ") != 2 {
				t.Fatalf("wrong session or duplicate dispatch: %s", trace)
			}
		})
	}
}

func TestDesktopACPChangeOfWorkspaceAndClosure(t *testing.T) {
	m, root, _ := prepareDesktopFixture(t, "qwen")
	defer m.Close()
	get(t, m, "?provider=qwen")
	writeDesktopFixture(t, filepath.Join(root, "moved"), nil)
	post(t, m, messageOne, "qwen:two", 409)
	current := cwdProject(filepath.Join(root, "work")).ID
	state, _ := json.Marshal(qwenState{Workspace: filepath.Join(root, "other")})
	writeDesktopFixture(t, qwenStatePath(), state)
	post(t, m, messageOne, "qwen:one", 409)
	if code, r := newPost(m, newChatInput{ID: messageTwo, Provider: "qwen", Text: fixture, ProjectID: current}); code != 409 || r.ErrorCode != "new_chat_not_started" {
		t.Fatal(r)
	}
	for _, bad := range []string{"relative", "//example.local/share", filepath.Join(root, "missing")} {
		raw, _ := json.Marshal(qwenState{Workspace: bad})
		writeDesktopFixture(t, qwenStatePath(), raw)
		if _, ok := readQwenState(qwenStatePath()); ok {
			t.Fatal("accepted invalid path", bad)
		}
	}
	data, _ := os.ReadFile(filepath.Join(root, "trace"))
	if strings.Contains(string(data), "session/prompt") || strings.Contains(string(data), "session/new") {
		t.Fatal("sent into a different workspace")
	}
}

func TestDesktopACPActiveTurnIsPreserved(t *testing.T) {
	m, root, active := prepareDesktopFixture(t, "qwen")
	defer m.Close()
	get(t, m, "?provider=qwen")
	writeDesktopFixture(t, filepath.Join(root, "delay"), nil)
	post(t, m, messageOne, "qwen:two", 202)
	post(t, m, messageTwo, "qwen:two", 409)
	*active = filepath.Join(root, "other")
	if status, _ := m.Handle(context.Background(), "GET", ListPath+"?provider=qwen", nil); status != 409 {
		t.Fatal("switched during a running turn")
	}
	*active = root
	p := m.providers["qwen"].(*desktopSource).backend.(*acpProvider)
	writeDesktopFixture(t, filepath.Join(root, "continue"), nil)
	deadline := time.Now().Add(3 * time.Second)
	for p.hasActiveTurn() && time.Now().Before(deadline) {
		time.Sleep(10 * time.Millisecond)
	}
	if p.hasActiveTurn() {
		t.Fatal("turn did not release")
	}
	writeDesktopFixture(t, filepath.Join(root, "archived"), nil)
	if reply := post(t, m, messageTwo, "qwen:two", 409); reply.ErrorCode != "task_unavailable" {
		t.Fatal(reply)
	}
}

func TestDesktopCompanionMissingOffersExplicitWindowOnly(t *testing.T) {
	for _, name := range []string{"opencode", "kimi", "qwen"} {
		t.Run(name, func(t *testing.T) {
			m := setup(t)
			root := t.TempDir()
			for _, key := range []string{"APPDATA", "XDG_CONFIG_HOME", "HOME"} {
				t.Setenv(key, root)
			}
			t.Setenv("KIMI_CODE_HOME", root)
			running := true
			m.listPresence = func(provider string) bool { return running && provider == name }
			m.EnableDesktopSessions(func(provider string) string {
				if !m.listPresence(provider) {
					return ""
				}
				return root
			})
			writes := 0
			m.EnableDesktopComposers(func(_ context.Context, request, provider, text string) (int, Response) {
				if provider != name || request != messageTwo || text != fixture {
					t.Fatalf("misdirected foreground delivery")
				}
				writes++
				return 200, Response{OK: true, Accepted: true, TaskID: provider + ":foreground"}
			})
			query := "?provider=" + name + "&selected=" + name + ":history"
			page := get(t, m, query)
			if page.Source != "foreground" || page.WindowNote == "" || page.CanCreateChat || len(page.Tasks) != 1 ||
				page.Tasks[0].ID != name+":foreground" || page.UnavailableTaskID != "" || page.SelectedTaskStatus != nil {
				t.Fatal(page)
			}
			post(t, m, messageOne, name+":history", 409)
			if status, reply := newPost(m, newChatInput{ID: messageOne, Provider: name, Text: fixture}); status != 409 || reply.ErrorCode != "new_chat_not_started" {
				t.Fatal(reply)
			}
			if writes != 0 {
				t.Fatal("unrequested fallback to current window")
			}
			for i := 0; i < 2; i++ {
				post(t, m, messageTwo, name+":foreground", 200)
			}
			running = false
			post(t, m, messageOne, name+":foreground", 409)
			if page := get(t, m, query); page.AgentRunning == nil || *page.AgentRunning || len(page.Tasks) > 0 || writes != 1 {
				t.Fatal(page, writes)
			}
		})
	}
}
