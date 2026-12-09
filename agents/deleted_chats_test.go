package agents

import (
	"context"
	"encoding/json"
	"net/url"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
)

func TestCheckDeletedChatsWithoutProvider(t *testing.T) {
	home := t.TempDir()
	t.Setenv("CODEX_HOME", home)
	manager := newManager(nil)
	state := map[string]any{"electron-owner-atoms:fixture": map[string]bool{
		deletedChatKey + "first":  true,
		deletedChatKey + "second": true,
		deletedChatKey + "hidden": true,
		deletedChatKey + "live":   false,
	}}
	data, err := json.Marshal(state)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(home, ".codex-global-state.json"), data, 0600); err != nil {
		t.Fatal(err)
	}
	res := get(t, manager, "?checkDeleted=live,second,missing,first,second")
	if !slices.Equal(res.DeletedTaskIDs, []string{"codex:second", "codex:first"}) {
		t.Fatalf("unexpected desktop deletion markers: %v", res.DeletedTaskIDs)
	}
	wire, err := json.Marshal(get(t, manager, "?checkDeleted=live"))
	if err != nil || string(wire) != `{"ok":true,"deletedTaskIds":[]}` {
		t.Fatalf("client must distinguish an empty result from an older receiver: %s, %v", wire, err)
	}
	if err := os.WriteFile(filepath.Join(home, ".codex-global-state.sqlite"), []byte("unreadable SQLite content"), 0600); err != nil {
		t.Fatal(err)
	}
	if status, _ := manager.Handle(context.Background(), "GET", ListPath+"?checkDeleted=first", nil); status != 503 {
		t.Fatalf("unreadable current state must not reapply stale legacy deletions: %d", status)
	}
}

func TestCheckDeletedValidatesIDs(t *testing.T) {
	t.Setenv("CODEX_HOME", t.TempDir())
	manager := newManager(nil)
	_ = get(t, manager, "?checkDeleted="+strings.Repeat("a,", 31)+"a")
	for _, query := range []string{"", "a,,b", "a,", "%20", "a%2Fb", "codex%3Afirst", "workbuddy%3Af", strings.Repeat("a", 161), strings.Repeat("a,", 32) + "a", "a&project=p", "a&checkDeleted=b", "a&provider=codex"} {
		if status, _ := manager.Handle(context.Background(), "GET", ListPath+"?checkDeleted="+query, nil); status != 400 {
			t.Errorf("invalid deletion query %q returned %d", query, status)
		}
	}
}

func TestDeletedCodexChatNeverAppearsOrReceivesMessages(t *testing.T) {
	m := setup(t)
	path := filepath.Join(os.Getenv("CODEX_HOME"), ".codex-global-state.json")
	state := map[string]any{
		"electron-owner-atoms:fixture": map[string]bool{
			"codex-writing-block-deleted-thread-v1:first": true,
			"codex-writing-block-deleted-thread-v1:busy":  false,
		},
		"local-projects": map[string]any{"example": sidebarProject{ID: "example", Name: "Example"}},
		"thread-project-assignments": map[string]map[string]string{
			"first": {"projectKind": "local", "projectId": "example"},
			"busy":  {"projectKind": "local", "projectId": "example"},
		},
	}
	before := get(t, m, "?provider=codex")
	if len(before.Tasks) != 2 {
		t.Fatalf("test needs the stale provider to list both chats: %+v", before.Tasks)
	}
	data, err := json.Marshal(state)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, data, 0600); err != nil {
		t.Fatal(err)
	}
	for _, query := range []string{"?provider=codex", "?provider=codex&project=example"} {
		page := get(t, m, query+"&selected="+url.QueryEscape("codex:first"))
		if len(page.Tasks) != 1 || page.Tasks[0].ID != "codex:busy" {
			t.Fatalf("refresh for %q exposed a deleted chat or hid a live one: %+v", query, page.Tasks)
		}
		if page.UnavailableTaskID != "codex:first" {
			t.Fatalf("refresh did not invalidate the selected chat: %+v", page)
		}
	}
	reply := post(t, m, "01234567-89ab-4cde-8fab-0123456789ab", "codex:first", 409)
	if reply.ErrorCode != "task_unavailable" || reply.TaskID != "codex:first" {
		t.Fatalf("send must report invalid target: %+v", reply)
	}
}

func TestCodexSelectedStatusUsesDirectLookup(t *testing.T) {
	m := setup(t)
	for selected, want := range map[string]string{"codex:missing": "", "codex:first": "completed"} {
		page := get(t, m, "?provider=codex&cursor="+url.QueryEscape("fixture+=")+"&selected="+url.QueryEscape(selected))
		if len(page.Tasks) != 0 || page.UnavailableTaskID != "" {
			t.Fatalf("unexpected task list or unavailability for selected %s: %+v", selected, page)
		}
		if want == "" && page.SelectedTaskStatus == nil {
			continue
		}
		if page.SelectedTaskStatus == nil || *page.SelectedTaskStatus != (TaskStatus{ID: selected, Status: want}) {
			t.Fatalf("unexpected targeted status for selected %s: %+v", selected, page.SelectedTaskStatus)
		}
	}
	status, _ := m.Handle(context.Background(), "GET", ListPath+"?provider=codex&selected=workbuddy%3Afirst", nil)
	if status != 400 {
		t.Fatalf("mismatched provider returned %d", status)
	}
}
