package agents

import (
	"context"
	"encoding/json"
	"fmt"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
	"time"
)

func projectFixturePage(cursor string, limit int) codexPage {
	start, _ := strconv.Atoi(cursor)
	page := codexPage{}
	for i := start; i < min(start+limit, 730); i++ {
		row := codexThread{ID: fmt.Sprintf("thread-%03d", i), UpdatedAt: int64(1000 - i), Status: threadStatus{Type: "active"}}
		switch {
		case i >= 20 && i < 65:
			row.ProjectID = "many"
		case i == 699:
			row.ProjectID = "rare"
		}
		page.Data = append(page.Data, row)
	}
	if start+limit < 730 {
		page.NextCursor = strconv.Itoa(start + limit)
	}
	return page
}

func buddyFixturePage(cursor string) acpPage {
	start, _ := strconv.Atoi(cursor)
	page := acpPage{}
	for i := start; i < min(start+16, 42); i++ {
		root := "/work/one"
		if i == 41 {
			root = "/work/older/two"
		}
		page.Sessions = append(page.Sessions, acpSession{ID: fmt.Sprint(i), Cwd: root, UpdatedAt: time.Unix(int64(i), 0).Format(time.RFC3339Nano)})
	}
	if start+16 < 42 {
		page.NextCursor = strconv.Itoa(start + 16)
	}
	return page
}

func TestScopedCodexPaginationIncludesSparseAndOffpageProjects(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROJECTS", "1")
	m := setup(t)
	recent := get(t, m, "?provider=codex")
	if len(recent.Projects) != 2 || recent.Projects[0].Title != recent.Projects[1].Title || recent.Projects[0].ID == recent.Projects[1].ID || recent.Tasks[0].ProjectID != "" {
		t.Fatal("project metadata must survive empty recent membership and identical names")
	}
	query := "?project=many"
	seen := map[string]bool{}
	for steps := 0; ; steps++ {
		if steps > 4 {
			t.Fatal("pagination loop")
		}
		page := get(t, m, query)
		for _, row := range page.Tasks {
			if seen[row.ID] || row.ProjectID != "many" {
				t.Fatal("wrong or duplicate task", row.ID)
			}
			seen[row.ID] = true
		}
		if page.NextCursor == "" {
			break
		}
		if status, _ := m.Handle(context.Background(), "GET", ListPath+"?project=rare&cursor="+url.QueryEscape(page.NextCursor), nil); status != 400 {
			t.Fatal("accepted cross-project cursor")
		}
		query = "?project=many&cursor=" + url.QueryEscape(page.NextCursor)
	}
	if len(seen) != 45 {
		t.Fatal("lost project chats", len(seen))
	}
	partial := get(t, m, "?project=rare")
	if len(partial.Tasks) != 0 || partial.NextCursor == "" {
		t.Fatal("missing sparse continuation")
	}
	last := get(t, m, "?project=rare&cursor="+url.QueryEscape(partial.NextCursor))
	if len(last.Tasks) != 1 || last.Tasks[0].ID != "codex:thread-699" || last.NextCursor != "" {
		t.Fatal("missing older chat", last)
	}
}

func TestRealDirectoryMembershipPrecedence(t *testing.T) {
	tmp := t.TempDir()
	raw := map[string]any{
		"local-projects": map[string]any{"a": sidebarProject{"a", "哥哥", []string{`D:\Work`}}, "b": sidebarProject{"b", "子", []string{`D:\work\Repo`, "/work/Repo"}}},
		"project-order":  []string{"b", "a"}, "thread-project-assignments": map[string]any{"moved": map[string]string{"projectKind": "local", "projectId": "a"}, "removed": map[string]string{"projectKind": "local", "projectId": "a"}},
		"projectless-thread-ids": []string{"removed"}, "thread-project-membership-host-ids": map[string]string{"moved": "local", "remote": "durable"},
		"app-server-project-id-by-legacy-project-id-by-host": map[string]any{"local:" + tmp: map[string]string{"a": "server-a", "b": "server-b"}},
	}
	buf, _ := json.Marshal(raw)
	if err := os.WriteFile(filepath.Join(tmp, ".codex-global-state.json"), buf, 0600); err != nil {
		t.Fatal(err)
	}
	c := makeCatalog(readSidebar(context.Background(), tmp), nil, tmp)
	for _, tc := range []struct{ id, path, native, want string }{
		{"nested", `\\?\D:\Work\RePo\src`, "", "b"}, {"other", `d:\workspace`, "", ""}, {"moved", `D:\work\repo`, "server-b", "a"}, {"removed", `D:\work\repo`, "server-b", ""}, {"remote", `D:\work\repo`, "", ""},
		{"native", `D:\work`, "server-b", "b"}, {"posix", "/work/repo", "", ""}, {"posix2", "/work/Repo/sub", "", "b"}} {
		if got := c.forThread(codexThread{ID: tc.id, Cwd: tc.path, ProjectID: tc.native}).ID; got != tc.want {
			t.Errorf("%s: %q != %q", tc.id, got, tc.want)
		}
	}
	if c.list[0].ID != "b" {
		t.Fatal("lost project order")
	}
	wire, _ := json.Marshal(Response{OK: true, Projects: []Project{}})
	if !strings.Contains(string(wire), `"projects":[]`) {
		t.Fatal("empty project list omitted")
	}
}

func TestWorkBuddyProjectsAcrossACPPages(t *testing.T) {
	t.Setenv("VOICEBRIDGE_TEST_PROJECTS", "1")
	m := setup(t)
	a := get(t, m, "?provider=workbuddy")
	if len(a.Projects) != 2 || len(a.Tasks) != pageSize || a.Tasks[0].ID != "workbuddy:41" || a.NextCursor == "" {
		t.Fatal("acp projects or recent sorting incorrect")
	}
	member := get(t, m, "?provider=workbuddy&project="+a.Projects[0].ID)
	if len(member.Tasks) != 1 || member.Tasks[0].ID != "workbuddy:41" {
		t.Fatal("filtered task not found")
	}
	second := get(t, m, "?provider=workbuddy&cursor="+url.QueryEscape(a.NextCursor))
	if len(second.Tasks) != pageSize || second.Tasks[0].ID != "workbuddy:21" {
		t.Fatal("unstable recent pagination")
	}
}

func TestFullProviderCursorFitsProjectRoute(t *testing.T) {
	project := strings.Repeat("p", 160)
	raw := strings.Repeat("+%/\x00", maxUpstreamCursor/4)
	opaque := scopedCursor{Scope: project, Page: raw}.encode()
	req := ListPath + "?provider=codex&project=" + project + "&cursor=" + url.QueryEscape(opaque)
	got, err := decodeScope(opaque, project)
	if err != nil || got.Page != raw || len(opaque) > maxTaskCursor || len(req) > 6144 {
		t.Fatal("generated cursor cannot be read by the project route")
	}
}
