package agents

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"net/url"
	"slices"
	"strings"
	"time"
)

const kimiUnavailable = "请打开支持本地会话接口的 Kimi Code 桌面版，等项目加载完再刷新。"
const kimiUnselected = "请在 Kimi Code 打开已保存的本机聊天，或在手机直接选择历史聊天。"

type kimiSession struct {
	ID          string   `json:"id"`
	Workspace   string   `json:"workspace_id"`
	Root        string   `json:"workspace_root"`
	Cwd         string   `json:"cwd"`
	Environment string   `json:"environment_id"`
	Host        string   `json:"host_id"`
	Title       string   `json:"title"`
	UpdatedAt   string   `json:"updated_at"`
	Archived    bool     `json:"archived"`
	Activity    string   `json:"activity"`
	Pending     string   `json:"pending_interaction"`
	Last        string   `json:"last_turn_outcome"`
	ClientKind  string   `json:"client_kind"`
	Visibility  []string `json:"visibility"`
}

type kimiProject struct {
	ID         string   `json:"id"`
	Root       string   `json:"root"`
	Name       string   `json:"name"`
	Visibility []string `json:"visibility"`
}

// Managed projects may share a directory. Use the workspace id as well as
// its root, and never send a client-supplied path back to KAP.
func (p kimiProject) project() Project {
	if isChatWorkspace(p.Root) {
		return Project{}
	}
	hash := sha256.Sum256([]byte(p.ID + "\x00" + normalizedRoot(p.Root)))
	return Project{ID: "kap-" + hex.EncodeToString(hash[:16]), Title: title(p.Name, "")}
}

type kimiTarget struct{ Workspace, Root, Cwd, Environment string }

func (s kimiSession) target() kimiTarget {
	return kimiTarget{s.Workspace, normalizedRoot(s.Root), normalizedRoot(s.Cwd), s.Environment}
}

func kimiVisible(visibility []string) bool {
	// KAP 1.0 also lists legacy sessions without a visibility field.
	return visibility == nil || slices.Contains(visibility, "desktop")
}

func (s kimiSession) local() bool {
	return safeTaskID.MatchString(s.ID) && s.ID != "foreground" && !s.Archived && s.Workspace != "" &&
		s.Host == "" && (s.Environment == "local" || s.Environment == "") && kimiVisible(s.Visibility) &&
		localDirectory(s.Root) && localDirectory(s.Cwd)
}

func (s kimiSession) state() (string, bool) {
	if s.Pending != "" && s.Pending != "none" {
		return "waiting", false
	}
	switch s.Activity {
	case "turn", "background":
		return "running", false
	case "idle":
		switch s.Last {
		case "completed", "interrupted", "failed":
			return s.Last, true
		}
		return "idle", true
	}
	return "unknown", false
}

func (k *kimiDesktop) workspaces(ctx context.Context) (map[string]kimiProject, error) {
	var body struct {
		Items []kimiProject `json:"items"`
	}
	if _, err := k.call(ctx, "/workspaces", nil, &body); err != nil || body.Items == nil {
		return nil, errKimi
	}
	out := map[string]kimiProject{}
	for _, p := range body.Items {
		if p.ID == "" || p.Name == "" || !kimiVisible(p.Visibility) || !localDirectory(p.Root) {
			continue
		}
		if _, seen := out[p.ID]; seen {
			return nil, errKimi
		}
		out[p.ID] = p
	}
	return out, nil
}

func (k *kimiDesktop) sessions(ctx context.Context, archived string) ([]kimiSession, error) {
	rows := []kimiSession{}
	token := ""
	seen := map[string]bool{}
	total := -1
	for i := 0; i < 100; i++ {
		var page struct {
			Items []kimiSession `json:"items"`
			Total *int          `json:"total"`
			More  bool          `json:"has_more"`
			Next  string        `json:"next_page_token"`
		}
		path := "/sessions?page_size=100&sort=updated_at_desc&archived=" + archived
		if token != "" {
			path += "&page_token=" + url.QueryEscape(token)
		}
		if _, err := k.call(ctx, path, nil, &page); err != nil || page.Items == nil || page.Total == nil || len(page.Items) > 100 {
			return nil, errKimi
		}
		if total < 0 {
			total = *page.Total
		}
		if *page.Total != total || total < 0 || total > 10000 {
			return nil, errKimi
		}
		for _, s := range page.Items {
			if s.ID == "" || seen[s.ID] {
				return nil, errKimi
			}
			seen[s.ID] = true
			rows = append(rows, s)
		}
		if !page.More {
			if len(rows) != total {
				return nil, errKimi
			}
			return rows, nil
		}
		if page.Next == "" || len(page.Next) > 4096 || page.Next == token || len(page.Items) == 0 {
			return nil, errKimi
		}
		token = page.Next
	}
	return nil, errKimi
}

// Two conversations can have the same title, project and minute. Prefix
// only those titles, before pagination, and extend colliding short IDs.
func distinguishKimiTitles(rows []desktopSession) {
	groups := make(map[string][]int)
	for i, row := range rows {
		name := title(row.Title, row.project.Title)
		groups[name] = append(groups[name], i)
	}
	for name, indices := range groups {
		if len(indices) < 2 {
			continue
		}
		// Derive the width from the group, not sort order. Activity changes
		// can move a session between pages while the user is choosing.
		width := 6
		for width < 160 {
			seen := make(map[string]bool, len(indices))
			for _, i := range indices {
				id := strings.TrimPrefix(rows[i].ID, "session_")
				seen[id[:min(width, len(id))]] = true
			}
			if len(seen) == len(indices) {
				break
			}
			width += 2
		}
		for _, i := range indices {
			id := strings.TrimPrefix(rows[i].ID, "session_")
			if id == "" {
				id = rows[i].ID
			}
			code := id[:min(width, len(id))]
			rows[i].Title = "〔" + code + "〕 " + name
		}
	}
}

func (k *kimiDesktop) list(ctx context.Context, project, cursor, selected string) (int, Response) {
	page, ok := parseDesktopCursor(project, cursor)
	if !ok {
		return reject(400, "聊天分页参数无效。")
	}
	spaces, err := k.workspaces(ctx)
	if err != nil {
		return reject(409, kimiUnavailable)
	}
	sessions, err := k.sessions(ctx, "false")
	if err != nil {
		return reject(409, "未能完整读取 Kimi Code 桌面历史，请刷新。")
	}
	projects := map[string]kimiProject{}
	available := map[string]kimiTarget{}
	rows := []desktopSession{}
	for _, s := range sessions {
		ws, found := spaces[s.Workspace]
		if !found || !s.local() || normalizedRoot(ws.Root) != normalizedRoot(s.Root) {
			continue
		}
		stamp, err := time.Parse(time.RFC3339Nano, s.UpdatedAt)
		if err != nil || stamp.UnixMilli() < 0 {
			continue
		}
		state, can := s.state()
		pr := ws.project()
		rows = append(rows, desktopSession{ID: s.ID, Title: s.Title, Cwd: ws.Root, project: pr, UpdatedAt: stamp.UnixMilli(), Status: state, CanSend: can})
		if pr.ID != "" {
			projects[pr.ID] = ws
		}
		available[s.ID] = s.target()
	}
	distinguishKimiTitles(rows)
	status, answer := desktopSessionPage("kimi", rows, project, selected, page)
	if !answer.OK {
		return status, answer
	}
	next := map[string]kimiTarget{}
	for id, previous := range k.selected {
		if available[id] == previous {
			next[id] = previous
		}
	}
	for _, task := range answer.Tasks {
		id := strings.TrimPrefix(task.ID, "kimi:")
		next[id] = available[id]
	}
	k.selected, k.projects = next, projects
	return status, answer
}

// The Electron renderer publishes the selected id in its session route.
// It can differ from the newest session, including when titles are identical.
func (k *kimiDesktop) send(ctx context.Context, request, id, text string) (int, Response) {
	current := id == "foreground"
	target := k.selected[id]
	if current {
		if k.selection == nil {
			return reject(409, kimiUnselected)
		}
		id = k.selection()
		if !strings.HasPrefix(id, "session_") || !safeTaskID.MatchString(id) {
			return reject(409, kimiUnselected)
		}
	} else if target.Workspace == "" || !safeTaskID.MatchString(id) {
		return reject(409, "请刷新 Kimi Code 列表，重新选择聊天。")
	}
	var row kimiSession
	code, err := k.call(ctx, "/sessions/"+url.PathEscape(id), nil, &row)
	if code == 404 || err == nil && row.ID == id && (row.Archived || !kimiVisible(row.Visibility)) {
		if current {
			return reject(409, kimiUnselected)
		}
		return 409, Response{ErrorCode: "task_unavailable", Error: "原 Kimi Code 聊天已不可用，请重新选择。", TaskID: "kimi:" + id}
	}
	if err != nil || row.ID != id || !row.local() || (!current && row.target() != target) {
		return reject(409, "Kimi Code 会话或目录已更改，请刷新。")
	}
	if _, ready := row.state(); !ready {
		return reject(409, "此聊天正在运行或等待确认，请先在 Kimi Code 查看。")
	}
	if current && k.selection() != id {
		return reject(409, "Kimi Code 当前聊天已变化，请核对后再发。")
	}
	return k.prompt(ctx, request, id, text)
}

type kimiText struct {
	Type string `json:"type"`
	Text string `json:"text"`
}
type kimiPrompt struct {
	ID      string     `json:"prompt_id"`
	Content []kimiText `json:"content"`
}

func (k *kimiDesktop) prompt(ctx context.Context, request, id, text string) (int, Response) {
	body := kimiPrompt{request, []kimiText{{"text", text}}}
	var ack struct {
		kimiPrompt
		MessageID string `json:"user_message_id"`
		Status    string `json:"status"`
	}
	_, err := k.call(ctx, "/sessions/"+url.PathEscape(id)+"/prompts", body, &ack)
	if err != nil || ack.ID != request || ack.MessageID != request || !slices.Equal(ack.Content, body.Content) || (ack.Status != "running" && ack.Status != "queued") {
		return reject(502, "未收到匹配的 Kimi Code 消息回执，请先核对电脑中的聊天。")
	}
	return 202, Response{OK: true, Accepted: true, Queued: true, TaskID: "kimi:" + id}
}

func (k *kimiDesktop) newChat(ctx context.Context, in newChatInput, j *newChatReceipt) (int, Response) {
	spaces, err := k.workspaces(ctx)
	if err != nil {
		return newChatNotStarted(409, kimiUnavailable)
	}
	expected := k.projects[in.ProjectID]
	body := map[string]string{"title": title(in.Text, "")}
	if in.ProjectID == "" {
		root, err := newWorkspace(in.ID)
		if err != nil {
			return newChatNotStarted(409, "无法准备 Kimi Code 独立工作目录。")
		}
		expected.Root = root
		body["workspace_root"] = root
	} else {
		ws, ok := spaces[expected.ID]
		if !ok || ws.project().ID != in.ProjectID || normalizedRoot(ws.Root) != normalizedRoot(expected.Root) {
			return newChatNotStarted(409, "项目已变化，请刷新 Kimi Code 列表后重选。")
		}
		body["workspace_id"] = expected.ID
	}
	if ctx.Err() != nil {
		return newChatNotStarted(409, kimiUnavailable)
	}
	if status, answer, ok := j.claim(); !ok {
		return status, answer
	}
	var row kimiSession
	_, err = k.call(ctx, "/sessions", body, &row)
	_, ready := row.state()
	if err != nil || !row.local() || !ready || row.ClientKind != "desktop" || !slices.Contains(row.Visibility, "desktop") ||
		expected.ID != "" && row.Workspace != expected.ID || normalizedRoot(row.Root) != normalizedRoot(expected.Root) ||
		normalizedRoot(row.Cwd) != normalizedRoot(expected.Root) || row.Title != body["title"] || k.selected[row.ID].Workspace != "" {
		return reject(502, "未能核实新聊天的桌面可见性或工作目录，首条消息未发送。请先在 Kimi Code 核对。")
	}
	if j.track(row.ID) != nil {
		return j.failure(row.ID, "新聊天已建立，但未保存回执，首条消息未发送。")
	}
	k.selected[row.ID] = row.target()
	status, answer := k.prompt(ctx, in.ID, row.ID, in.Text)
	if !answer.Accepted {
		return j.failure(row.ID, answer.Error)
	}
	answer.Title = row.Title
	return status, answer
}
