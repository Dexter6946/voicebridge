package main

import (
	"context"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

type targetedDesktop struct {
	*testDesktop
	foreground string
}

func (d *targetedDesktop) insertAgent(ctx context.Context, v string, submit bool, target string) result {
	if d.foreground != target {
		return reject(409, "target mismatch")
	}
	return d.insert(ctx, v, submit)
}

func TestDesktopOnlyAppBundles(t *testing.T) {
	for app, want := range map[string]string{"Claude": "claude", "Cursor": "cursor", "Grok Build": "cursor",
		"OpenCode": "opencode", "Trae": "trae", "TRAE CN": "trae", "Antigravity": "antigravity", "Kimi Code": "kimi",
		"Qwen Code Desktop": "qwen", "豆包工作": "doubaowork", "DoubaoWork": "doubaowork", "Doubao": "", "Kimi": "", "Terminal": "", "Cursor Helper": ""} {
		if id, _ := desktopAgentBundle("/Applications/" + app + ".app/Contents/MacOS/" + app); id != want {
			t.Errorf("%s identified as %s", app, id)
		}
	}
	if !desktopComposerGroup("chat-input-wrapper") || desktopComposerGroup("search editor") {
		t.Error("invalid composer recognition")
	}
}

func TestDesktopReleaseRejectsWindowOnlyDestinations(t *testing.T) {
	d := &testDesktop{agents: []string{"codex", "cursor", "trae", "workbuddy", "claude", "antigravity", "doubaowork"}}
	s := testReceiver(t, d)
	s.enableDesktopAgents()
	defer s.agents.Close()
	w := request(t, s, "GET", "/v1/status", s.code, "")
	if !strings.Contains(w.Body.String(), `"runningAgents":["codex","workbuddy"]`) {
		t.Fatal(w.Body.String())
	}
	for _, name := range []string{"cursor", "trae", "claude", "antigravity", "doubaowork"} {
		msg, _ := json.Marshal(map[string]string{"id": testID, "taskId": name + ":foreground", "text": "test"})
		if request(t, s, "GET", "/v1/tasks?provider="+name, s.code, "").Code != 404 ||
			request(t, s, "POST", "/v1/tasks/message", s.code, string(msg)).Code < 400 || d.calls != 0 {
			t.Fatalf("old client could still use %s", name)
		}
	}
}

func TestDirectDesktopChatIsScoped(t *testing.T) {
	t.Setenv("VOICEBRIDGE_CHAT_HOME", t.TempDir())
	for _, name := range []string{"claude", "cursor", "trae", "antigravity", "doubaowork"} {
		t.Run(name, func(t *testing.T) {
			d := &targetedDesktop{testDesktop: &testDesktop{agents: []string{name}}}
			s := testReceiver(t, d.testDesktop)
			s.target = d
			s.registerDesktopAdapters()
			defer s.agents.Close()
			target := name + ":foreground"
			w := request(t, s, "GET", "/v1/tasks?provider="+name+"&selected="+target, s.code, "")
			var page struct {
				Tasks         []struct{ ID string }
				CanCreateChat bool
				Source        string
			}
			if w.Code != 200 || json.Unmarshal(w.Body.Bytes(), &page) != nil || page.Source != "foreground" ||
				page.CanCreateChat || len(page.Tasks) != 1 || page.Tasks[0].ID != target {
				t.Fatal(w.Body.String())
			}
			msg, _ := json.Marshal(map[string]string{"id": testID, "taskId": target, "text": "检查\n发送"})
			send := func(body []byte) int { return request(t, s, "POST", "/v1/tasks/message", s.code, string(body)).Code }
			if send(msg) != 409 || d.calls != 0 || s.review != "" {
				t.Fatal("sent through generic dictation")
			}
			d.agents = nil
			if send(msg) != 409 || d.calls != 0 {
				t.Fatal("sent to closed agent")
			}
			d.agents = []string{name}
			d.foreground = name
			if send(msg) != 200 || send(msg) != 200 || d.calls != 1 || d.value != "检查 发送" {
				t.Fatal("delivery/retry failed", d.calls, d.value)
			}
			body, _ := json.Marshal(map[string]string{"id": "e87209a1-1085-49ad-aae4-5b84c423041a", "provider": name, "text": "test"})
			r := request(t, s, "POST", "/v1/tasks/new", s.code, string(body))
			if r.Code != 409 || !strings.Contains(r.Body.String(), "new_chat_not_started") || d.calls != 1 {
				t.Fatal(r.Body.String())
			}
		})
	}
}

func TestSessionBridgeNeedsDesktopRoot(t *testing.T) {
	dir := t.TempDir()
	t.Setenv("VOICEBRIDGE_CHAT_HOME", dir)
	d := &testDesktop{agents: []string{"opencode", "kimi", "qwen"}}
	s := testReceiver(t, d)
	s.registerDesktopAdapters()
	defer s.agents.Close()
	for _, name := range d.agents {
		if w := request(t, s, "GET", "/v1/tasks?provider="+name, s.code, ""); w.Code != 409 {
			t.Fatalf("%s missing desktop was accepted", name)
		}
	}
	if _, err := os.Stat(filepath.Join(dir, "requests")); err == nil || d.calls != 0 {
		t.Fatal("invoked desktop writer")
	}
}
