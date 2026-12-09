package agents

import (
	"context"
	"testing"
)

type presenceListProvider struct {
	provider
	read func() Response
}

func (p presenceListProvider) list(context.Context, string, string, string) (int, Response) {
	return 200, p.read()
}

func TestDesktopPresenceControlsDirectoryOnly(t *testing.T) {
	running, quitWhileListing, called := false, false, 0
	m := newManager(map[string]provider{"codex": presenceListProvider{read: func() Response {
		called++
		if quitWhileListing {
			running = false
		}
		return Response{OK: true, Tasks: []Task{{ID: "codex:a"}}}
	}}})
	get := func() Response {
		t.Helper()
		status, body := m.Handle(context.Background(), "GET", ListPath+"?provider=codex", nil)
		if status != 200 || !body.OK {
			t.Fatalf("list status = %d, response = %#v", status, body)
		}
		return body
	}
	if body := get(); body.AgentRunning != nil || len(body.Tasks) != 1 || called != 1 {
		t.Fatalf("ungated legacy list = %#v, calls = %d", body, called)
	}
	m.listPresence = func(string) bool { return running }
	if body := get(); body.AgentRunning == nil || *body.AgentRunning || len(body.Tasks) != 0 || called != 1 {
		t.Fatalf("closed app list = %#v, calls = %d", body, called)
	}
	running = true
	if body := get(); body.AgentRunning == nil || !*body.AgentRunning || len(body.Tasks) != 1 || called != 2 {
		t.Fatalf("running app list = %#v, calls = %d", body, called)
	}
	quitWhileListing = true
	if body := get(); body.AgentRunning == nil || *body.AgentRunning || len(body.Tasks) != 0 || called != 3 {
		t.Fatalf("app closed during list = %#v, calls = %d", body, called)
	}
}
