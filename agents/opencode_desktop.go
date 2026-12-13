package agents

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Desktop 2.x uses a shared local server. "opencode acp" deliberately runs
// its own private server. Ask the desktop's bundled binary for a one-use local
// connection instead. No prompt, session text or secret goes on a command line.
type openCodeDesktop struct {
	mu          sync.Mutex
	client      *http.Client
	command     func(context.Context, string, string, any) error
	base, token string
	pid         int
	closed      bool
	selected    map[string]string
}

type openCodeInfo struct {
	PID     int      `json:"pid"`
	Version string   `json:"version"`
	URLs    []string `json:"urls"`
}

type openCodeRow struct {
	ID       string `json:"id"`
	Parent   string `json:"parentID"`
	Title    string `json:"title"`
	Location struct {
		Directory string `json:"directory"`
	} `json:"location"`
	Time struct {
		Updated  float64  `json:"updated"`
		Archived *float64 `json:"archived"`
	} `json:"time"`
}

func newOpenCodeDesktop(root string) *openCodeDesktop {
	program := filepath.Join(desktopResources(root), executableName("opencode-cli"))
	return &openCodeDesktop{
		command: func(ctx context.Context, method, route string, out any) error {
			if !filepath.IsAbs(program) || !zCodeFile(program) {
				return errors.New("missing desktop component")
			}
			cmd := exec.CommandContext(ctx, program, "api", method, route)
			prepareProcess(cmd)
			cmd.Dir = filepath.Dir(program)
			cmd.WaitDelay = time.Second
			stdout, err := cmd.StdoutPipe()
			if err != nil {
				return err
			}
			if err = cmd.Start(); err != nil {
				return err
			}
			raw, err := io.ReadAll(io.LimitReader(stdout, 65537))
			if err != nil || len(raw) > 65536 {
				_ = cmd.Process.Kill()
			}
			if waitErr := cmd.Wait(); waitErr != nil || err != nil || len(raw) > 65536 {
				return errors.New("desktop connection unavailable")
			}
			return json.Unmarshal(raw, out)
		},
		client: &http.Client{
			Timeout: 6 * time.Second,
			Transport: &http.Transport{MaxResponseHeaderBytes: 16384, IdleConnTimeout: 30 * time.Second,
				DialContext: (&net.Dialer{Timeout: time.Second}).DialContext},
			CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
		},
		selected: map[string]string{},
	}
}

func (o *openCodeDesktop) close() {
	o.mu.Lock()
	defer o.mu.Unlock()
	o.closed = true
	o.token = ""
	o.client.CloseIdleConnections()
}

func openCodeLocalURL(raw string) string {
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "http" || u.User != nil || (u.Path != "" && u.Path != "/") ||
		u.RawQuery != "" || u.Fragment != "" || u.ForceQuery {
		return ""
	}
	host := u.Hostname()
	if host == "localhost" {
		host = "127.0.0.1"
	}
	if host != "127.0.0.1" && host != "::1" {
		return ""
	}
	port, err := strconv.Atoi(u.Port())
	if err != nil || port < 1024 || port > 65535 {
		return ""
	}
	return "http://" + net.JoinHostPort(host, strconv.Itoa(port))
}

func (o *openCodeDesktop) call(ctx context.Context, method, route string, input, output any) (int, error) {
	var body io.Reader
	if input != nil {
		raw, err := json.Marshal(input)
		if err != nil {
			return 0, err
		}
		body = bytes.NewReader(raw)
	}
	req, err := http.NewRequestWithContext(ctx, method, o.base+route, body)
	if err != nil {
		return 0, err
	}
	req.Header.Set("Accept", "application/json")
	if body != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	if o.token != "" {
		req.SetBasicAuth("opencode", o.token)
	}
	r, err := o.client.Do(req)
	if err != nil {
		return 0, err
	}
	defer r.Body.Close()
	if r.StatusCode == 401 {
		o.token = ""
	}
	if r.StatusCode != 200 {
		return r.StatusCode, errors.New("desktop request not confirmed")
	}
	raw, err := io.ReadAll(io.LimitReader(r.Body, 4*1024*1024+1))
	if err != nil || len(raw) > 4*1024*1024 || json.Unmarshal(raw, output) != nil {
		return 200, errors.New("unexpected desktop response")
	}
	return 200, nil
}

func (o *openCodeDesktop) connect(ctx context.Context) bool {
	if o.closed {
		return false
	}
	if o.token != "" {
		var check openCodeInfo
		if _, err := o.call(ctx, "GET", "/api/info", nil, &check); err == nil && check.PID == o.pid {
			return true
		}
		o.token = ""
		o.selected = map[string]string{}
	}
	var info openCodeInfo
	if o.command(ctx, "GET", "/api/info", &info) != nil || info.PID <= 0 || info.Version == "" {
		return false
	}
	o.base = ""
	for _, value := range info.URLs {
		if local := openCodeLocalURL(value); local != "" {
			o.base = local
			break
		}
	}
	if o.base == "" {
		return false
	}
	var pair struct {
		Code string `json:"code"`
		TTL  int    `json:"expires_in"`
	}
	if o.command(ctx, "POST", "/api/pair", &pair) != nil || pair.TTL <= 0 || pair.Code == "" || len(pair.Code) > 512 ||
		strings.ContainsAny(pair.Code, "/\\?#") || pair.Code == "." || pair.Code == ".." {
		return false
	}
	var auth struct {
		Token string `json:"token"`
	}
	if _, err := o.call(ctx, "GET", "/auth/connect/"+url.PathEscape(pair.Code), nil, &auth); err != nil || auth.Token == "" || len(auth.Token) > 4096 {
		return false
	}
	o.token = auth.Token
	var confirmed openCodeInfo
	if _, err := o.call(ctx, "GET", "/api/info", nil, &confirmed); err != nil || confirmed.PID != info.PID || confirmed.Version != info.Version {
		o.token = ""
		return false
	}
	o.pid = info.PID
	return true
}

func (r openCodeRow) usable() bool {
	return safeTaskID.MatchString(r.ID) && strings.HasPrefix(r.ID, "ses") && r.Parent == "" &&
		r.Time.Archived == nil && filepath.IsAbs(r.Location.Directory) &&
		!strings.HasPrefix(strings.ReplaceAll(r.Location.Directory, "\\", "/"), "//")
}

func (o *openCodeDesktop) active(ctx context.Context) (map[string]json.RawMessage, error) {
	var active struct {
		Data map[string]json.RawMessage `json:"data"`
	}
	if _, err := o.call(ctx, "GET", "/api/session/active", nil, &active); err != nil || active.Data == nil {
		return nil, errors.New("missing active sessions")
	}
	return active.Data, nil
}

func (o *openCodeDesktop) rows(ctx context.Context) ([]desktopSession, error) {
	items := []desktopSession{}
	cursors := map[string]bool{}
	ids := map[string]bool{}
	cursor := ""
	for {
		var page struct {
			Data   []openCodeRow `json:"data"`
			Cursor *struct {
				Next string `json:"next"`
			} `json:"cursor"`
		}
		path := "/api/session?limit=100&archived=false"
		if cursor != "" {
			path = "/api/session?cursor=" + url.QueryEscape(cursor)
		}
		if _, err := o.call(ctx, "GET", path, nil, &page); err != nil || page.Data == nil || page.Cursor == nil {
			return nil, errors.New("invalid session catalogue")
		}
		for _, row := range page.Data {
			if !row.usable() || ids[row.ID] {
				continue
			}
			ids[row.ID] = true
			items = append(items, desktopSession{ID: row.ID, Cwd: row.Location.Directory, Title: row.Title, UpdatedAt: int64(row.Time.Updated), Status: "idle", CanSend: true})
		}
		cursor = page.Cursor.Next
		if cursor == "" {
			break
		}
		if len(cursor) > 4096 || cursors[cursor] || len(cursors) >= 128 || len(items) > 16384 {
			return nil, errors.New("invalid session cursor")
		}
		cursors[cursor] = true
	}
	active, err := o.active(ctx)
	if err != nil {
		return nil, err
	}
	for i := range items {
		if _, busy := active[items[i].ID]; busy {
			items[i].Status = "running"
			items[i].CanSend = false
		}
	}
	return items, nil
}

const openCodeConnectionIssue = "请打开 OpenCode 桌面版，确认它使用本机共享服务，并支持新版会话接口。"

func (o *openCodeDesktop) list(ctx context.Context, project, cursor, selected string) (int, Response) {
	page, valid := parseDesktopCursor(project, cursor)
	if !valid {
		return reject(400, "聊天分页参数无效。")
	}
	o.mu.Lock()
	defer o.mu.Unlock()
	if !o.connect(ctx) {
		return reject(409, openCodeConnectionIssue)
	}
	rows, err := o.rows(ctx)
	if err != nil {
		return reject(503, "无法核对 OpenCode 桌面会话及运行状态，请刷新。")
	}
	status, answer := desktopSessionPage("opencode", rows, project, selected, page)
	if !answer.OK {
		return status, answer
	}
	next := map[string]string{}
	visible := map[string]bool{}
	for _, task := range answer.Tasks {
		visible[strings.TrimPrefix(task.ID, "opencode:")] = true
	}
	for _, row := range rows {
		dir := normalizedRoot(row.Cwd)
		if visible[row.ID] || o.selected[row.ID] == dir {
			next[row.ID] = dir
		}
	}
	o.selected = next
	return status, answer
}

func (o *openCodeDesktop) send(ctx context.Context, request, id, text string) (int, Response) {
	return o.sendChecked(ctx, request, id, text, nil)
}

func (o *openCodeDesktop) sendChecked(ctx context.Context, request, id, text string, current func(context.Context) openCodeTab) (int, Response) {
	o.mu.Lock()
	defer o.mu.Unlock()
	var tab openCodeTab
	if current != nil {
		tab = current(ctx)
		if tab.ID == "" {
			return reject(409, "请在一个 OpenCode 窗口打开已保存的本机聊天，或从手机选择具体历史聊天。")
		}
		id = tab.ID
	}
	if !o.connect(ctx) {
		return reject(409, openCodeConnectionIssue)
	}
	dir := o.selected[id]
	if current != nil {
		dir = normalizedRoot(tab.Directory)
	}
	if dir == "" {
		return reject(409, "请刷新 OpenCode 桌面列表后重新选择聊天。")
	}
	var session struct {
		Data openCodeRow `json:"data"`
	}
	code, err := o.call(ctx, "GET", "/api/session/"+url.PathEscape(id), nil, &session)
	if code == 404 || (err == nil && session.Data.ID == id && session.Data.Time.Archived != nil) {
		return 409, Response{ErrorCode: "task_unavailable", Error: "原 OpenCode 聊天已不可用，请重新选择。", TaskID: "opencode:" + id}
	}
	if err != nil || !session.Data.usable() || session.Data.ID != id ||
		normalizedRoot(session.Data.Location.Directory) != dir || !localDirectory(session.Data.Location.Directory) ||
		(current != nil && session.Data.Title != tab.Title) {
		return reject(409, "OpenCode 聊天或工作区已变化，请重新选择。")
	}
	active, err := o.active(ctx)
	if err != nil {
		return reject(409, "未能确认 OpenCode 会话状态，请刷新。")
	}
	if _, busy := active[id]; busy {
		return reject(409, "OpenCode 正在处理此聊天，请稍后重试。")
	}
	if current != nil && current(ctx) != tab {
		return reject(409, "OpenCode 当前标签已变化，请核对后再发。")
	}
	return o.prompt(ctx, request, id, text)
}

func (o *openCodeDesktop) prompt(ctx context.Context, request, id, text string) (int, Response) {
	mid := "msg_" + strings.ReplaceAll(request, "-", "")
	body := map[string]string{"id": mid, "text": text, "delivery": "queue"}
	var ack struct {
		Data struct {
			ID      string `json:"id"`
			Session string `json:"sessionID"`
			Type    string `json:"type"`
			Payload struct {
				Text string `json:"text"`
			} `json:"payload"`
		} `json:"data"`
	}
	if _, err := o.call(ctx, "POST", "/api/session/"+url.PathEscape(id)+"/prompt", body, &ack); err != nil ||
		ack.Data.ID != mid || ack.Data.Session != id || ack.Data.Type != "user" || ack.Data.Payload.Text != text {
		return reject(502, "未收到匹配的 OpenCode 消息回执，请在电脑上核对。")
	}
	return 202, Response{OK: true, Accepted: true, Queued: true, TaskID: "opencode:" + id}
}

func (o *openCodeDesktop) newChat(ctx context.Context, in newChatInput, j *newChatReceipt) (int, Response) {
	o.mu.Lock()
	defer o.mu.Unlock()
	if !o.connect(ctx) {
		return newChatNotStarted(409, openCodeConnectionIssue)
	}
	var cwd string
	if in.ProjectID == "" {
		var err error
		if cwd, err = newWorkspace(in.ID); err != nil {
			return newChatNotStarted(409, "无法准备 OpenCode 独立聊天目录。")
		}
	} else {
		rows, err := o.rows(ctx)
		if err != nil {
			return newChatNotStarted(409, "无法确认 OpenCode 项目，请刷新。")
		}
		for _, r := range rows {
			if cwdProject(r.Cwd).ID == in.ProjectID && localDirectory(r.Cwd) {
				cwd = r.Cwd
				break
			}
		}
		if cwd == "" {
			return newChatNotStarted(409, "请重新选择有效的 OpenCode 桌面项目。")
		}
	}
	if ctx.Err() != nil {
		return newChatNotStarted(409, "读取 OpenCode 超时，请刷新。")
	}
	if status, reply, ok := j.claim(); !ok {
		return status, reply
	}
	id := "ses_" + strings.ReplaceAll(in.ID, "-", "")
	body := map[string]any{"id": id, "title": title(in.Text, ""), "location": map[string]string{"directory": cwd}}
	var session struct {
		Data openCodeRow `json:"data"`
	}
	if _, err := o.call(ctx, "POST", "/api/session", body, &session); err != nil || session.Data.ID != id || !session.Data.usable() ||
		normalizedRoot(session.Data.Location.Directory) != normalizedRoot(cwd) {
		return reject(502, "OpenCode 未确认新建会话的编号或工作目录，首条消息未发送。")
	}
	if j.track(id) != nil {
		return j.failure(id, "新聊天已建立，但回执未保存，首条消息未发送。")
	}
	o.selected[id] = normalizedRoot(cwd)
	status, answer := o.prompt(ctx, in.ID, id, in.Text)
	if !answer.Accepted {
		return j.failure(id, answer.Error)
	}
	answer.Title = title(in.Text, "")
	return status, answer
}
