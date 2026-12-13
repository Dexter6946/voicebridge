package agents

import (
	"context"
	"encoding/json"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
	"testing"
)

type kapFixture struct {
	sync.Mutex
	dir                                        string
	sessions                                   []kimiSession
	writes                                     []string
	created                                    int
	wrongAck, cursorLoop, wrongRoot, noDesktop bool
}

func (f *kapFixture) serve(w http.ResponseWriter, r *http.Request) {
	f.Lock()
	defer f.Unlock()
	if r.Header.Get("Authorization") != "Bearer isolated-fixture" {
		w.WriteHeader(401)
		return
	}
	reply := func(v any) { json.NewEncoder(w).Encode(map[string]any{"code": 0, "data": v}) }
	const route = "/api/v1/sessions"
	switch {
	case r.URL.Path == "/api/v1/workspaces":
		reply(map[string]any{"items": []map[string]any{{"id": "wm_shared", "root": f.dir, "name": "项目", "visibility": []string{"desktop"}}}})
	case r.URL.Path == route && r.Method == "GET":
		page := f.sessions
		next := ""
		if r.URL.Query().Get("page_token") == "" || f.cursorLoop {
			page = page[:1]
			next = "next page"
		} else {
			page = page[1:]
		}
		reply(map[string]any{"items": page, "total": len(f.sessions), "has_more": next != "", "next_page_token": next})
	case r.URL.Path == route && r.Method == "POST":
		var body map[string]any
		if json.NewDecoder(r.Body).Decode(&body) != nil || body["workspace_id"] != "wm_shared" || body["workspace_root"] != nil || body["agent_config"] != nil {
			w.WriteHeader(400)
			return
		}
		f.created++
		row := f.sessions[0]
		row.ID = "session_created"
		row.Title = body["title"].(string)
		row.ClientKind = "desktop"
		if f.wrongRoot {
			row.Root = filepath.Dir(f.dir)
		}
		if f.noDesktop {
			row.Visibility = []string{"acp"}
		}
		f.sessions = append(f.sessions, row)
		reply(row)
	case strings.HasPrefix(r.URL.Path, route+"/"):
		id, op, _ := strings.Cut(strings.TrimPrefix(r.URL.Path, route+"/"), "/")
		for _, row := range f.sessions {
			if row.ID != id {
				continue
			}
			if op == "" && r.Method == "GET" {
				reply(row)
				return
			}
			if op == "prompts" && r.Method == "POST" {
				var msg kimiPrompt
				if json.NewDecoder(r.Body).Decode(&msg) != nil || len(msg.Content) != 1 || msg.Content[0].Text != fixture || msg.Content[0].Type != "text" || !requestID.MatchString(msg.ID) {
					w.WriteHeader(400)
					return
				}
				f.writes = append(f.writes, id)
				if f.wrongAck {
					msg.ID = "another-id"
				}
				reply(map[string]any{"prompt_id": msg.ID, "user_message_id": msg.ID, "status": "running", "content": msg.Content})
				return
			}
		}
		w.WriteHeader(404)
	default:
		w.WriteHeader(404)
	}
}

func kapSetup(t *testing.T) (*Manager, *kapFixture, *KimiEndpoint, *string) {
	t.Helper()
	m := setup(t)
	root := t.TempDir()
	t.Setenv("KIMI_CODE_HOME", root)
	if err := os.WriteFile(filepath.Join(root, "server.token"), []byte("isolated-fixture\n"), 0600); err != nil {
		t.Fatal(err)
	}
	f := &kapFixture{dir: root}
	for _, id := range []string{"session_first", "session_second", "session_hidden", "session_busy", "session_remote", "session_closed"} {
		f.sessions = append(f.sessions, kimiSession{ID: id, Workspace: "wm_shared", Root: root, Cwd: root, Title: id,
			UpdatedAt: "2026-12-12T01:00:00.000Z", Activity: "idle", Pending: "none", Environment: "local", Visibility: []string{"desktop", "cli"}})
	}
	f.sessions[2].Visibility = []string{"acp"}
	f.sessions[3].Pending = "approval"
	f.sessions[4].Environment = "ssh:other"
	f.sessions[5].Archived = true
	srv := httptest.NewServer(http.HandlerFunc(f.serve))
	t.Cleanup(srv.Close)
	t.Cleanup(m.Close)
	ep := &KimiEndpoint{PID: os.Getpid(), Port: srv.Listener.Addr().(*net.TCPAddr).Port, Started: 1}
	id := "session_second"
	head := &id
	m.EnableDesktopSessions(func(name string) string {
		if name == "kimi" {
			return root
		}
		return ""
	})
	m.EnableSessionWindows(nil)
	m.EnableKimiDesktop(func() KimiEndpoint { return *ep }, func() string { return *head })
	d := m.providers["kimi"].(*desktopSource)
	d.requireSessions = true
	if runtime.GOOS != "windows" {
		d.kimiOwner = func(c net.Conn, pid int) bool { return pid == os.Getpid() }
	}
	return m, f, ep, head
}

func TestKimiDesktopKAPFullCycle(t *testing.T) {
	m, f, _, _ := kapSetup(t)
	f.sessions[0].Title = f.sessions[1].Title
	f.sessions[5].Title = f.sessions[1].Title
	p := get(t, m, "?provider=kimi&selected=kimi:session_second")
	if !p.CanCreateChat || len(p.Tasks) != 4 || p.Tasks[0].ID != "kimi:foreground" || len(p.Projects) != 1 || p.SelectedTaskStatus == nil || p.SelectedTaskStatus.ID != "kimi:session_second" {
		t.Fatalf("bad desktop selection %+v", p)
	}
	for _, r := range p.Tasks {
		if r.ID == "kimi:session_first" && r.Title != "〔first〕 session_second" ||
			r.ID == "kimi:session_second" && r.Title != "〔second〕 session_second" {
			t.Fatalf("same title must be distinguishable: %+v", r)
		}
		if r.ID == "kimi:session_busy" && r.CanSend {
			t.Fatal("pending approval enabled")
		}
	}
	for _, id := range []string{"session_hidden", "session_closed", "session_remote", "session_busy"} {
		post(t, m, messageOne, "kimi:"+id, 409)
	}
	for i := 0; i < 2; i++ {
		if r := post(t, m, messageOne, "kimi:foreground", 202); r.TaskID != "kimi:session_second" {
			t.Fatal(r)
		}
		post(t, m, messageTwo, "kimi:session_first", 202)
		status, r := newPost(m, newChatInput{ID: "84138905-65e5-414b-a002-7b8bb00c19ba", Provider: "kimi", Text: fixture, ProjectID: p.Projects[0].ID})
		if status != 202 || r.TaskID != "kimi:session_created" || !r.Accepted {
			t.Fatalf("new: %d %+v", status, r)
		}
	}
	if f.created != 1 || strings.Join(f.writes, ",") != "session_second,session_first,session_created" {
		t.Fatal(f.created, f.writes)
	}
}

func TestKimiDuplicateTitleLabelsSurviveReordering(t *testing.T) {
	rows := []desktopSession{
		{ID: "session_abcdef11", Title: "同名"}, {ID: "session_abcdef12", Title: "同名"}, {ID: "session_unique", Title: "保留原名"},
	}
	reversed := []desktopSession{rows[1], rows[0], rows[2]}
	distinguishKimiTitles(rows)
	distinguishKimiTitles(reversed)
	if rows[0].Title == rows[1].Title || rows[0].Title != reversed[1].Title || rows[1].Title != reversed[0].Title || rows[2].Title != "保留原名" {
		t.Fatal(rows, reversed)
	}
}

func TestKimiRejectsAmbiguousOrStaleDesktop(t *testing.T) {
	for _, reason := range []string{"wrong-page", "archived-selection", "hidden-selection", "switched", "missing", "busy", "archived", "moved", "restart", "blocked-port", "cursor-loop", "wrong-ack", "new-hidden", "new-moved"} {
		t.Run(reason, func(t *testing.T) {
			m, f, ep, h := kapSetup(t)
			p := get(t, m, "?provider=kimi")
			task := "kimi:foreground"
			want := 409
			switch reason {
			case "wrong-page":
				*h = "foreground"
			case "archived-selection":
				*h = "session_closed"
			case "hidden-selection":
				*h = "session_hidden"
			case "switched":
				n := 0
				m.providers["kimi"].(*desktopSource).backend.(*kimiDesktop).selection = func() string {
					n++
					if n > 1 {
						return "session_first"
					}
					return *h
				}
			case "missing":
				*h = ""
			case "busy":
				f.sessions[1].Activity = "turn"
			case "archived":
				task = "kimi:session_second"
				f.sessions[1].Archived = true
			case "moved":
				task = "kimi:session_second"
				f.sessions[1].Root = filepath.Dir(f.dir)
			case "restart":
				task = "kimi:session_second"
				ep.Started++
			case "blocked-port", "cursor-loop":
				if reason == "blocked-port" {
					ep.PID++
				} else {
					f.cursorLoop = true
				}
				if s, p := m.Handle(context.Background(), "GET", ListPath+"?provider=kimi", nil); s == 200 || p.OK || len(p.Tasks) > 0 {
					t.Fatal("partial provider leaked")
				}
				return
			case "wrong-ack":
				f.wrongAck = true
				want = 502
			case "new-hidden", "new-moved":
				f.noDesktop = reason == "new-hidden"
				f.wrongRoot = reason == "new-moved"
				for i := 0; i < 2; i++ {
					s, reply := newPost(m, newChatInput{ID: messageTwo, Provider: "kimi", Text: fixture, ProjectID: p.Projects[0].ID})
					if reply.Accepted || s < 400 {
						t.Fatal("unverified new chat", s, reply)
					}
				}
				if f.created != 1 || len(f.writes) != 0 {
					t.Fatal("duplicate creation or delivery")
				}
				return
			}
			reply := post(t, m, messageTwo, task, want)
			if reply.Accepted || (!f.wrongAck && len(f.writes) != 0) {
				t.Fatal("unexpected send", reply, f.writes)
			}
		})
	}
}
