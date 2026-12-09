package agents

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"sort"
	"strings"
)

const deletedChatKey = "codex-writing-block-deleted-thread-v1:"

// SQLite is the desktop's current store. Owner-scoped deletion markers are
// keyed by globally unique Codex thread IDs, independently of project settings.
const deletedChatSQL = "SELECT DISTINCT key,value FROM settings WHERE scope GLOB 'electron-owner-atoms:*' AND key GLOB '" + deletedChatKey + "*' AND CAST(value AS TEXT)='true'"

const projectSettingsSQL = "SELECT key,value FROM settings WHERE scope='global' AND key IN ('local-projects','project-order','thread-project-assignments','projectless-thread-ids','thread-project-membership-host-ids','app-server-project-id-by-legacy-project-id-by-host')" +
	" UNION ALL " + deletedChatSQL

type sidebarProject struct {
	ID    string   `json:"id"`
	Name  string   `json:"name"`
	Roots []string `json:"rootPaths"`
}

type sidebarState struct {
	Projects    map[string]sidebarProject `json:"local-projects"`
	Order       []string                  `json:"project-order"`
	Assignments map[string]struct {
		Kind string `json:"projectKind"`
		ID   string `json:"projectId"`
	} `json:"thread-project-assignments"`
	Projectless []string                     `json:"projectless-thread-ids"`
	Hosts       map[string]string            `json:"thread-project-membership-host-ids"`
	Aliases     map[string]map[string]string `json:"app-server-project-id-by-legacy-project-id-by-host"`
	Deleted     map[string]bool              `json:"-"`
}

func codexHome() string {
	if root := os.Getenv("CODEX_HOME"); root != "" {
		return root
	}
	home, _ := os.UserHomeDir()
	return filepath.Join(home, ".codex")
}

func readSidebar(ctx context.Context, home string) sidebarState {
	db := filepath.Join(home, ".codex-global-state.sqlite")
	if _, err := os.Stat(db); err == nil {
		if rows, err := readProjectSettings(ctx, db, projectSettingsSQL); err == nil {
			deleted := make(map[string]bool)
			collectDeletedChats(rows, deleted)
			for k := range rows {
				if strings.HasPrefix(k, deletedChatKey) {
					delete(rows, k)
				}
			}
			var state sidebarState
			data, err := json.Marshal(rows)
			if err != nil || json.Unmarshal(data, &state) != nil || len(rows["local-projects"]) == 0 {
				state = readLegacySidebar(home)
			}
			// Do not re-apply stale JSON markers after a successful SQLite read.
			state.Deleted = deleted
			return state
		}
	}
	return readLegacySidebar(home)
}

func collectDeletedChats(rows map[string]json.RawMessage, deleted map[string]bool) {
	for k, value := range rows {
		id, marked := strings.CutPrefix(k, deletedChatKey)
		if marked && safeTaskID.MatchString(id) && bytes.Equal(bytes.TrimSpace(value), []byte("true")) {
			deleted[id] = true
		}
	}
}

// A visible picker needs only confirmed desktop deletions between full refreshes.
// An ID without a marker might simply be outside the displayed page.
func checkDeletedChats(ctx context.Context, raw string) (int, Response) {
	ids := strings.Split(raw, ",")
	if len(ids) > 32 {
		return reject(400, "每次最多核对 32 条聊天。")
	}
	for _, id := range ids {
		if !safeTaskID.MatchString(id) || strings.HasPrefix(id, "codex:") || strings.HasPrefix(id, "workbuddy:") {
			return reject(400, "聊天编号无效。")
		}
	}
	home := codexHome()
	db := filepath.Join(home, ".codex-global-state.sqlite")
	var deleted map[string]bool
	if _, err := os.Stat(db); errors.Is(err, os.ErrNotExist) {
		deleted = readLegacySidebar(home).Deleted
	} else {
		rows, err := readProjectSettings(ctx, db, deletedChatSQL)
		if err != nil {
			return reject(503, "暂时无法核对 Codex 聊天状态。")
		}
		deleted = make(map[string]bool, len(rows))
		collectDeletedChats(rows, deleted)
	}
	matches := make([]string, 0, len(ids))
	for _, id := range ids {
		if deleted[id] {
			matches = append(matches, "codex:"+id)
			delete(deleted, id)
		}
	}
	return 200, Response{OK: true, DeletedTaskIDs: matches}
}

func readLegacySidebar(home string) sidebarState {
	// Older desktop releases wrote the same preferences to JSON.
	f, err := os.Open(filepath.Join(home, ".codex-global-state.json"))
	if err != nil {
		return sidebarState{}
	}
	defer f.Close()
	var rows map[string]json.RawMessage
	if json.NewDecoder(f).Decode(&rows) != nil {
		return sidebarState{}
	}
	deleted := make(map[string]bool)
	for k, value := range rows {
		if strings.HasPrefix(k, "electron-owner-atoms:") {
			var atoms map[string]json.RawMessage
			if json.Unmarshal(value, &atoms) == nil {
				collectDeletedChats(atoms, deleted)
			}
			delete(rows, k)
		}
	}
	data, _ := json.Marshal(rows)
	var legacy sidebarState
	_ = json.Unmarshal(data, &legacy)
	legacy.Deleted = deleted
	return legacy
}

func normalizedRoot(raw string) string {
	if raw == "" {
		return ""
	}
	v := strings.ReplaceAll(raw, "\\", "/")
	if strings.HasPrefix(v, "//?/UNC/") {
		v = "//" + v[len("//?/UNC/"):]
	} else {
		v = strings.TrimPrefix(v, "//?/")
	}
	windows := (len(v) >= 3 && v[1:3] == ":/") || strings.HasPrefix(v, "//")
	if !windows && !strings.HasPrefix(v, "/") {
		return ""
	}
	// Preserve UNC and drive roots while collapsing redundant components.
	parts := make([]string, 0)
	prefix := "/"
	switch {
	case strings.HasPrefix(v, "//"):
		prefix, v = "//", strings.TrimLeft(v, "/")
	case windows:
		prefix, v = strings.ToLower(v[:2])+"/", v[3:]
	}
	for _, part := range strings.Split(v, "/") {
		switch part {
		case "", ".":
			continue
		case "..":
			if len(parts) > 0 {
				parts = parts[:len(parts)-1]
			}
		default:
			parts = append(parts, part)
		}
	}
	v = prefix + strings.Join(parts, "/")
	if windows {
		return strings.ToLower(v)
	}
	return v
}

type nativeProject struct {
	ID    string `json:"id"`
	Name  string `json:"name"`
	Roots []struct {
		Path string `json:"path"`
	} `json:"roots"`
}

type projectCatalog struct {
	list       []Project
	index      map[string]int
	explicit   map[string]string // An empty value means explicitly projectless or non-local.
	unassigned map[string]bool   // Explicitly projectless can be offered a new local root chat.
}

func makeCatalog(s sidebarState, native []nativeProject, home string) projectCatalog {
	c := projectCatalog{list: []Project{}, index: map[string]int{}, explicit: map[string]string{}, unassigned: map[string]bool{}}
	aliases := map[string]string{}
	for host, mapping := range s.Aliases {
		if strings.HasPrefix(host, "local:") && normalizedRoot(host[6:]) == normalizedRoot(home) {
			aliases = mapping
			break
		}
	}
	toLegacy := map[string]string{}
	for legacy, id := range aliases {
		toLegacy[id] = legacy
	}
	registered := map[string]sidebarProject{}
	for k, p := range s.Projects {
		registered[k] = p
	}
	nativeOrder := []string{}
	nativeByLocal := map[string]nativeProject{}
	for _, p := range native {
		id := toLegacy[p.ID]
		if id == "" {
			id = p.ID
		}
		if _, ok := registered[id]; !ok {
			roots := []string{}
			for _, r := range p.Roots {
				roots = append(roots, r.Path)
			}
			registered[id] = sidebarProject{id, p.Name, roots}
		}
		nativeOrder = append(nativeOrder, id)
		nativeByLocal[id] = p
	}
	add := func(id string) {
		p, ok := registered[id]
		if !ok || strings.HasPrefix(id, "g-p-") || !safeTaskID.MatchString(id) {
			return
		}
		if _, exists := c.index[id]; exists {
			return
		}
		roots := []string{}
		for _, r := range p.Roots {
			if k := normalizedRoot(r); k != "" {
				roots = append(roots, k)
			}
		}
		project := Project{ID: id, Title: title(p.Name, "未命名项目"), roots: roots}
		if live, ok := nativeByLocal[id]; ok {
			project.serverID = live.ID
			for _, r := range live.Roots {
				project.directories = append(project.directories, r.Path)
			}
		}
		c.index[id] = len(c.list)
		if server := aliases[id]; server != "" {
			c.index[server] = len(c.list)
		}
		c.list = append(c.list, project)
	}
	ordered := map[string]bool{}
	for _, id := range s.Order {
		ordered[id] = true
	}
	var unspecified []string
	for id := range s.Projects {
		if !ordered[id] {
			unspecified = append(unspecified, id)
		}
	}
	sort.Strings(unspecified)
	for _, id := range unspecified {
		add(id)
	}
	// A newly created server project can precede the migrated sidebar order.
	for _, id := range nativeOrder {
		if !ordered[id] {
			add(id)
		}
	}
	for _, id := range s.Order {
		add(id)
	}
	for id, a := range s.Assignments {
		if a.Kind == "local" {
			c.explicit[id] = a.ID
		} else {
			c.explicit[id] = ""
		}
	}
	for id, host := range s.Hosts {
		if host != "" && host != "local" && (!strings.HasPrefix(host, "local:") || normalizedRoot(host[6:]) != normalizedRoot(home)) {
			c.explicit[id] = ""
		}
	}
	for _, id := range s.Projectless {
		c.explicit[id] = ""
		c.unassigned[id] = true
	}
	return c
}

func (c projectCatalog) get(id string) Project {
	if n, ok := c.index[id]; ok {
		return c.list[n]
	}
	return Project{}
}

func (c projectCatalog) forThread(t codexThread) Project {
	if id, known := c.explicit[t.ID]; known {
		return c.get(id)
	}
	if t.ProjectID != "" {
		return c.get(t.ProjectID)
	}
	if isChatWorkspace(t.Cwd) {
		return Project{}
	}
	path := normalizedRoot(t.Cwd)
	var match Project
	longest := 0
	for _, p := range c.list {
		for _, root := range p.roots {
			if len(root) > longest && (path == root || strings.HasPrefix(path, strings.TrimSuffix(root, "/")+"/")) {
				longest = len(root)
				match = p
			}
		}
	}
	return match
}

func cwdProject(raw string) Project {
	root := normalizedRoot(raw)
	if root == "" || isChatWorkspace(raw) {
		return Project{}
	}
	digest := sha256.Sum256([]byte(root))
	parts := strings.Split(strings.TrimRight(strings.ReplaceAll(raw, "\\", "/"), "/"), "/")
	name := parts[len(parts)-1]
	if name == "" || name == "." || name == ".." {
		name = root
	}
	return Project{ID: "cwd-" + hex.EncodeToString(digest[:16]), Title: title(name, root)}
}

// Bind the provider's opaque page position to the selected project.
type scopedCursor struct {
	Scope string
	Page  string
}

func (c scopedCursor) encode() string {
	return base64.RawURLEncoding.EncodeToString([]byte(c.Scope + "\x00" + c.Page))
}

func decodeScope(raw, project string) (scopedCursor, error) {
	if raw == "" {
		return scopedCursor{Scope: project}, nil
	}
	b, err := base64.RawURLEncoding.DecodeString(raw)
	scope, page, ok := strings.Cut(string(b), "\x00")
	if err != nil || !ok || scope != project || len(page) > maxUpstreamCursor {
		return scopedCursor{}, errors.New("invalid project cursor")
	}
	return scopedCursor{Scope: scope, Page: page}, nil
}
