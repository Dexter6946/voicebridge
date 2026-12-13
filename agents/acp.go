package agents

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

type acpSession struct {
	ID             string `json:"sessionId"`
	Title          string `json:"title"`
	Cwd            string `json:"cwd"`
	UpdatedAt      string `json:"updatedAt"`
	Status         string `json:"status"`
	durableHistory bool
}

type acpPage struct {
	Sessions   []acpSession `json:"sessions"`
	NextCursor string       `json:"nextCursor"`
}

type acpRun struct {
	state string
	at    time.Time
}

type acpProvider struct {
	id              string
	label           string
	fixedCwd        string // Desktop clients such as Qwen scope all ACP methods to their current workspace.
	command         func() (string, []string, []string)
	resumeMethod    string
	releaseOnFinish bool
	mu              sync.Mutex
	rpc             *rpcClient
	gateway         *workBuddyGateway
	closed          bool
	newUnsupported  bool
	sessions        map[string]acpSession
	loaded          map[string]bool
	runs            map[string]acpRun
	write           chan struct{}
}

func newACPProvider(id, label string, command func() (string, []string, []string)) *acpProvider {
	return &acpProvider{id: id, label: label, command: command, sessions: make(map[string]acpSession),
		loaded: make(map[string]bool), runs: make(map[string]acpRun), write: make(chan struct{}, 1)}
}

func acpClientReply(method string) any {
	if method == "session/request_permission" {
		return map[string]any{"outcome": map[string]string{"outcome": "cancelled"}}
	}
	return nil
}

func (b *acpProvider) hasActiveTurn() bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	for _, run := range b.runs {
		if run.state == "running" {
			return true
		}
	}
	return false
}

func (b *acpProvider) desktopSession() bool { return b.id == "qwen" }

func (b *acpProvider) connect(ctx context.Context) (*rpcClient, *workBuddyGateway, string) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.closed {
		return nil, nil, "任务通道已关闭。"
	}
	// A desktop can write to the same saved thread between phone turns.
	// Agents without session/close must not resume from a stale in-memory
	// copy. Release only an idle companion, never the user's desktop.
	if b.desktopSession() && b.rpc.running() && len(b.loaded) != 0 {
		active := false
		for _, run := range b.runs {
			if run.state == "running" {
				active = true
				break
			}
		}
		if !active {
			b.rpc.close()
		}
	}
	if b.rpc.running() {
		return b.rpc, b.gateway, ""
	}
	program, args, env := b.command()
	if program == "" {
		if b.id == "qwen" {
			return nil, nil, "未找到 Qwen Code 桌面版配套的本地会话组件，请检查应用版本。"
		}
		return nil, nil, "没有找到支持 ACP 的 " + b.label + "。请在电脑上确认已安装并配置。"
	}
	options := rpcOptions{version: "2.0", env: env, onCall: acpClientReply, directory: b.fixedCwd}
	var (
		r       *rpcClient
		gateway *workBuddyGateway
		err     error
	)
	if b.id == "workbuddy" && len(args) == 2 && strings.EqualFold(filepath.Base(args[0]), "codebuddy-lite-wb.mjs") {
		// WorkBuddy's bundled CLI exposes ACP only when its loopback service is running.
		r, gateway, err = startWorkBuddyGateway(program, args, options)
	} else {
		r, err = startRPC(program, args, options)
	}
	if err != nil {
		return nil, nil, b.label + " 本地连接启动失败，请确认电脑上的客户端可用。"
	}
	handshake := 8 * time.Second
	if b.id == "qwen" {
		// The desktop's bundled Node runtime can take over eight seconds
		// on a cold start. Keep a margin inside the relay's 13s deadline.
		handshake = 12 * time.Second
	}
	ready, cancel := context.WithTimeout(ctx, handshake)
	defer cancel()
	var response struct {
		ProtocolVersion int `json:"protocolVersion"`
		Capabilities    struct {
			Load    bool `json:"loadSession"`
			Session struct {
				List   *struct{} `json:"list"`
				Resume *struct{} `json:"resume"`
				Close  *struct{} `json:"close"`
			} `json:"sessionCapabilities"`
		} `json:"agentCapabilities"`
	}
	input := map[string]any{"protocolVersion": 1, "clientInfo": clientInfo, "clientCapabilities": map[string]any{}}
	if err := r.call(ready, "initialize", input, &response); err != nil || response.ProtocolVersion != 1 {
		r.close()
		return nil, nil, "本机 " + b.label + " 未完成 ACP 握手。可在电脑上打开对话后使用当前输入框投递。"
	}
	resumeMethod := ""
	switch {
	case b.desktopSession() && response.Capabilities.Session.Resume != nil:
		resumeMethod = "session/resume"
	case response.Capabilities.Load:
		resumeMethod = "session/load"
	case response.Capabilities.Session.Resume != nil:
		resumeMethod = "session/resume"
	}
	if resumeMethod == "" || (gateway == nil && response.Capabilities.Session.List == nil) {
		r.close()
		return nil, nil, "本机 " + b.label + " 未开放 ACP 会话列表或恢复能力。"
	}
	if gateway != nil && !gateway.wait(ready, r) {
		r.close()
		return nil, nil, "WorkBuddy 未能开启带密码的本地任务列表，请刷新后重试。"
	}
	b.rpc = r
	b.newUnsupported = false
	b.gateway = gateway
	b.resumeMethod = resumeMethod
	b.releaseOnFinish = (b.id == "deepseek" || b.desktopSession()) && response.Capabilities.Session.Close != nil
	b.loaded = make(map[string]bool)
	if !b.desktopSession() {
		b.sessions = make(map[string]acpSession)
	}
	return r, gateway, ""
}

func (b *acpProvider) close() {
	b.mu.Lock()
	defer b.mu.Unlock()
	b.closed = true
	if b.rpc != nil {
		b.rpc.close()
	}
}

func acpStatus(value string) string {
	switch strings.ToLower(value) {
	case "active", "running", "inprogress", "working", "busy":
		return "savedRunning"
	case "completed", "finished", "success":
		return "completed"
	case "failed", "error":
		return "failed"
	case "interrupted", "cancelled", "canceled":
		return "interrupted"
	case "waiting", "pending", "awaiting_permission":
		return "waiting"
	case "idle":
		return "idle"
	default:
		return "unknown"
	}
}

func retiredACPSession(status string) bool {
	return strings.EqualFold(status, "archived") || strings.EqualFold(status, "deleted")
}

func (b *acpProvider) readSessions(ctx context.Context, r *rpcClient, gateway *workBuddyGateway) ([]acpSession, error) {
	if gateway != nil {
		return gateway.sessions(ctx)
	}
	var rows []acpSession
	seen := map[string]bool{}
	cursor := ""
	for {
		var page acpPage
		args := map[string]string{}
		if b.fixedCwd != "" {
			args["cwd"] = b.fixedCwd
		}
		if cursor != "" {
			args["cursor"] = cursor
		}
		if err := r.call(ctx, "session/list", args, &page); err != nil {
			return nil, err
		}
		if page.Sessions == nil || len(rows)+len(page.Sessions) > 32768 || len(seen) >= 512 ||
			(page.NextCursor != "" && seen[page.NextCursor]) {
			return nil, fmt.Errorf("invalid ACP session page")
		}
		for _, row := range page.Sessions {
			if b.fixedCwd != "" && normalizedRoot(row.Cwd) != normalizedRoot(b.fixedCwd) {
				continue
			}
			if b.desktopSession() && (row.ID == "foreground" || !filepath.IsAbs(row.Cwd) || strings.HasPrefix(strings.ReplaceAll(row.Cwd, "\\", "/"), "//")) {
				continue
			}
			rows = append(rows, row)
		}
		if page.NextCursor == "" {
			return rows, nil
		}
		seen[page.NextCursor] = true
		cursor = page.NextCursor
	}
}

func (b *acpProvider) list(ctx context.Context, project, cursor, selectedID string) (int, Response) {
	r, gateway, problem := b.connect(ctx)
	if r == nil {
		return reject(409, problem)
	}
	source := "local"
	if gateway != nil {
		source = "saved"
	}
	rows, err := b.readSessions(ctx, r, gateway)
	if err != nil {
		return reject(503, "无法读取 "+b.label+" 本地会话列表，请刷新重试。")
	}
	current, err := decodeScope(cursor, project)
	legacySkip := 0
	if err != nil && project == "" && gateway != nil {
		legacySkip, err = strconv.Atoi(cursor)
	}
	if err != nil || legacySkip < 0 {
		return reject(400, "项目分页参数无效。")
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.rpc != r {
		return reject(503, b.label+" 刚重新连接，请刷新任务。")
	}
	if len(b.sessions)+pageSize > 4096 {
		b.sessions = make(map[string]acpSession)
	}
	sessions := map[string]acpSession{}
	data := make([]Task, 0, len(rows))
	for _, row := range rows {
		if _, seen := sessions[row.ID]; seen || !safeTaskID.MatchString(row.ID) {
			continue
		}
		sessions[row.ID] = row
		if retiredACPSession(row.Status) {
			continue
		}
		state := acpStatus(row.Status)
		updated, _ := time.Parse(time.RFC3339Nano, row.UpdatedAt)
		if run, ok := b.runs[row.ID]; ok && (updated.Before(run.at) || run.state == "running") {
			state, updated = run.state, run.at
		}
		var stamp int64
		if !updated.IsZero() {
			stamp = updated.UnixMilli()
		}
		p := cwdProject(row.Cwd)
		data = append(data, Task{ID: b.id + ":" + row.ID, Title: title(row.Title, ""), Status: state, ProjectID: p.ID, ProjectTitle: p.Title,
			UpdatedAt: stamp, CanSend: filepath.IsAbs(row.Cwd) && state != "running" && state != "savedRunning" && state != "waiting"})
	}
	sort.Slice(data, func(i, j int) bool {
		if data[i].UpdatedAt != data[j].UpdatedAt {
			return data[i].UpdatedAt > data[j].UpdatedAt
		}
		return data[i].ID < data[j].ID
	})
	projects := []Project{}
	known := map[string]bool{}
	selected := make([]Task, 0, pageSize)
	canCreate := project == ""
	if b.fixedCwd != "" {
		root := cwdProject(b.fixedCwd)
		if root.ID != "" {
			known[root.ID] = true
			projects = append(projects, root)
			if root.ID == project {
				canCreate = true
			}
		}
	}
	next := ""
	var anchor int64
	if current.Page != "" {
		stamp, id, ok := strings.Cut(current.Page, "|")
		anchor, err = strconv.ParseInt(stamp, 10, 64)
		if err != nil || !ok || !strings.HasPrefix(id, b.id+":") {
			return reject(400, "项目分页参数无效。")
		}
		current.Page = id
	}
	historyChecks := map[string]bool{}
	for _, t := range data {
		if t.ProjectID != "" && !known[t.ProjectID] {
			known[t.ProjectID] = true
			projects = append(projects, Project{ID: t.ProjectID, Title: t.ProjectTitle})
		}
		if project != "" && t.ProjectID != project {
			continue
		}
		if !canCreate && availableDirectory([]string{sessions[strings.TrimPrefix(t.ID, b.id+":")].Cwd}) != "" {
			canCreate = true
		}
		if current.Page != "" && (t.UpdatedAt > anchor || (t.UpdatedAt == anchor && t.ID <= current.Page)) {
			continue
		}
		if legacySkip > 0 {
			legacySkip--
			continue
		}
		if len(selected) >= pageSize {
			if next == "" {
				last := selected[len(selected)-1]
				next = scopedCursor{Scope: project, Page: strconv.FormatInt(last.UpdatedAt, 10) + "|" + last.ID}.encode()
			}
			continue
		}
		id := strings.TrimPrefix(t.ID, b.id+":")
		row := sessions[id]
		previous := b.sessions[id]
		row.durableHistory = previous.durableHistory && previous.Cwd == row.Cwd
		if gateway != nil && !row.durableHistory && filepath.IsAbs(row.Cwd) {
			historyChecks[id] = true
		}
		b.sessions[id] = row
		selected = append(selected, t)
	}
	if project != "" && !known[project] {
		return reject(404, "这个项目已移除，请刷新项目列表。")
	}
	var unavailable string
	if row, found := sessions[selectedID]; retiredACPSession(row.Status) {
		unavailable = b.id + ":" + selectedID
	} else if gateway != nil && !found && b.sessions[selectedID].durableHistory {
		historyChecks[selectedID] = true
	}
	if gateway != nil && len(historyChecks) > 0 {
		if files, scanned := gateway.historyFiles(ctx, historyChecks); scanned {
			for id := range files {
				row := b.sessions[id]
				row.durableHistory = true
				b.sessions[id] = row
			}
			if _, found := sessions[selectedID]; !found && historyChecks[selectedID] && !files[selectedID] {
				unavailable = b.id + ":" + selectedID
			}
		}
	}
	return 200, Response{OK: true, Tasks: selected, Projects: projects, NextCursor: next, Source: source,
		CanCreateChat: canCreate && !b.newUnsupported, UnavailableTaskID: unavailable,
		SelectedTaskStatus: statusForTask(data, b.id+":"+selectedID)}
}

func (b *acpProvider) unavailableSession(id string) (int, Response) {
	return 409, Response{ErrorCode: "task_unavailable", Error: "这条 " + b.label + " 聊天已删除、已归档或不可用。",
		TaskID: b.id + ":" + id}
}

func (b *acpProvider) send(ctx context.Context, _ string, id, text string) (int, Response) {
	select {
	case b.write <- struct{}{}:
		defer func() { <-b.write }()
	case <-ctx.Done():
		return reject(409, b.label+" 正在接收另一条消息，请稍后重试。")
	}
	r, gateway, problem := b.connect(ctx)
	if r == nil {
		return reject(409, problem)
	}
	b.mu.Lock()
	row, exists := b.sessions[id]
	loaded := b.loaded[id]
	resumeMethod := b.resumeMethod
	busy := b.runs[id].state == "running"
	loading := 0
	for _, run := range b.runs {
		if run.state == "running" {
			loading++
		}
	}
	b.mu.Unlock()
	if b.desktopSession() && (busy || loading >= 4) {
		return reject(409, b.label+" 任务正在运行，请稍后重试。")
	}
	fresh, err := b.readSessions(ctx, r, gateway)
	if err != nil {
		return reject(409, "无法核对所选 "+b.label+" 任务，请刷新列表后重试。")
	}
	var current acpSession
	for _, item := range fresh {
		if item.ID == id {
			current = item
			break
		}
	}
	if retiredACPSession(current.Status) {
		return b.unavailableSession(id)
	}
	if current.ID == "" && gateway != nil && row.durableHistory {
		if files, scanned := gateway.historyFiles(ctx, map[string]bool{id: true}); scanned && !files[id] {
			return b.unavailableSession(id)
		}
	}
	if !exists || !filepath.IsAbs(row.Cwd) || current.ID == "" || current.Cwd != row.Cwd {
		return reject(409, "没有可恢复的 "+b.label+" 任务，请刷新列表后重选。")
	}
	if b.desktopSession() && (!localDirectory(row.Cwd) || loaded && !busy) {
		return reject(409, "桌面工作目录不可用或上一会话尚未释放，请稍后刷新。")
	}
	state := acpStatus(current.Status)
	if busy || loading >= 4 || state == "savedRunning" || state == "waiting" {
		return reject(409, b.label+" 任务正在运行或等待处理，请稍后重试。")
	}
	if !loaded {
		params := map[string]any{"sessionId": id, "cwd": row.Cwd, "mcpServers": []any{}}
		if err := r.call(ctx, resumeMethod, params, nil); err != nil {
			var failure *rpcError
			var detail struct {
				Details string `json:"details"`
			}
			if b.id == "deepseek" && errors.As(err, &failure) && failure.Code == -32603 &&
				json.Unmarshal(failure.Data, &detail) == nil &&
				detail.Details == fmt.Sprintf("session %q is already owned by an active write handle", id) {
				return reject(409, b.label+" 的原聊天正在使用。请在原聊天处理，或关闭电脑上的该聊天后重试。")
			}
			return reject(409, b.label+" 无法恢复所选会话，请确认电脑登录和会话可用。")
		}
		b.mu.Lock()
		b.loaded[id] = true
		b.mu.Unlock()
	}
	if ctx.Err() != nil {
		b.releaseSession(r, id)
		return reject(409, b.label+" 恢复会话耗时过长，请刷新后重试。")
	}
	return b.prompt(ctx, r, id, text)
}

// Drop our own writer after a turn so a desktop can safely resume the thread.
func (b *acpProvider) releaseSession(r *rpcClient, id string) {
	b.mu.Lock()
	release := b.rpc == r && b.releaseOnFinish
	b.mu.Unlock()
	if !release {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()
	if r.call(ctx, "session/close", map[string]string{"sessionId": id}, nil) != nil {
		return
	}
	b.mu.Lock()
	if b.rpc == r {
		delete(b.loaded, id)
	}
	b.mu.Unlock()
}

func (b *acpProvider) prompt(ctx context.Context, r *rpcClient, id, text string) (int, Response) {
	params := map[string]any{"sessionId": id, "prompt": []map[string]string{{"type": "text", "text": text}}}
	responses, remove, err := r.begin(ctx, "session/prompt", params)
	if err != nil {
		if ctx.Err() != nil {
			b.releaseSession(r, id)
		}
		return reject(502, b.label+" 发送连接中断，请先在电脑核对该任务。")
	}
	b.mu.Lock()
	b.runs[id] = acpRun{"running", time.Now()}
	b.mu.Unlock()
	finish := func(reply rpcReply) bool {
		state := "failed"
		var result struct {
			StopReason string `json:"stopReason"`
		}
		if reply.Err == nil && json.Unmarshal(reply.Result, &result) == nil {
			switch result.StopReason {
			case "end_turn":
				state = "completed"
			case "cancelled", "max_tokens", "max_turn_requests":
				state = "interrupted"
			}
		}
		b.releaseSession(r, id)
		b.mu.Lock()
		b.runs[id] = acpRun{state, time.Now()}
		b.mu.Unlock()
		return state != "failed"
	}
	// ACP answers after the whole turn. Catch an immediate refusal before
	// acknowledging the queued prompt, then track long-running turns asynchronously.
	probe, stop := context.WithTimeout(ctx, 120*time.Millisecond)
	first := r.await(probe, responses)
	stop()
	if errors.Is(first.Err, context.DeadlineExceeded) && (ctx.Err() == nil || b.id == "deepseek" || b.desktopSession()) {
		go func() { defer remove(); finish(r.await(context.Background(), responses)) }()
		if ctx.Err() != nil {
			return reject(502, b.label+" 未确认本次投递，请在电脑核对这条聊天。")
		}
	} else {
		remove()
		if !finish(first) {
			return reject(502, b.label+" 未确认本次投递，请在电脑核对这条聊天。")
		}
	}
	reply := Response{OK: true, Accepted: true, Queued: true}
	if b.desktopSession() {
		reply.TaskID = b.id + ":" + id
	}
	return 202, reply
}

func (b *acpProvider) newChat(ctx context.Context, in newChatInput, j *newChatReceipt) (int, Response) {
	select {
	case b.write <- struct{}{}:
		defer func() { <-b.write }()
	case <-ctx.Done():
		return newChatNotStarted(409, b.label+" 正在接收另一条消息，请稍后重试。")
	}
	r, gateway, reason := b.connect(ctx)
	if r == nil {
		return newChatNotStarted(409, reason)
	}
	b.mu.Lock()
	unavailable := b.newUnsupported
	working := 0
	for _, run := range b.runs {
		if run.state == "running" {
			working++
		}
	}
	b.mu.Unlock()
	if unavailable {
		return newChatNotStarted(409, "此 "+b.label+" 版本没有开放新建聊天。")
	}
	if working >= 4 {
		return newChatNotStarted(409, b.label+" 正在运行多项任务，请稍后再发送。")
	}
	var cwd string
	if b.fixedCwd != "" {
		if in.ProjectID == "" || cwdProject(b.fixedCwd).ID != in.ProjectID || !localDirectory(b.fixedCwd) {
			return newChatNotStarted(409, b.label+" 桌面工作区已变化，请刷新后重选。")
		}
		cwd = b.fixedCwd
	} else if in.ProjectID != "" {
		rows, err := b.readSessions(ctx, r, gateway)
		if err != nil {
			return newChatNotStarted(409, "无法核对 "+b.label+" 项目，请刷新后重试。")
		}
		for _, row := range rows {
			if !retiredACPSession(row.Status) && cwdProject(row.Cwd).ID == in.ProjectID {
				if cwd = availableDirectory([]string{row.Cwd}); cwd != "" {
					break
				}
			}
		}
		if cwd == "" {
			return newChatNotStarted(409, "所选 "+b.label+" 项目或工作目录不可用。")
		}
	} else {
		var err error
		cwd, err = newWorkspace(in.ID)
		if err != nil {
			return newChatNotStarted(409, "无法准备新聊天的独立工作目录。")
		}
	}
	if ctx.Err() != nil {
		return newChatNotStarted(409, "连接耗时过长，请重试。")
	}
	if status, answer, ok := j.claim(); !ok {
		return status, answer
	}
	var created acpSession
	if err := r.call(ctx, "session/new", map[string]any{"cwd": cwd, "mcpServers": []any{}}, &created); err != nil {
		var rpcErr *rpcError
		if errors.As(err, &rpcErr) {
			switch rpcErr.Code {
			case -32601:
				b.mu.Lock()
				b.newUnsupported = true
				b.mu.Unlock()
				return newChatNotStarted(409, "此 "+b.label+" 版本没有开放新建聊天。")
			case -32000:
				var data struct {
					Category string `json:"category"`
				}
				// This authentication check runs before WorkBuddy creates a session.
				if b.id == "workbuddy" && rpcErr.Message == "Authentication required" && json.Unmarshal(rpcErr.Data, &data) == nil && data.Category == "auth" {
					return newChatNotStarted(409, "声桥的 WorkBuddy 连接缺少登录授权，首条消息未发送。")
				}
			}
		}
		return reject(502, b.label+" 未确认新聊天，请核对电脑上的会话列表。")
	}
	if !safeTaskID.MatchString(created.ID) || (b.desktopSession() && created.ID == "foreground") {
		return reject(502, b.label+" 未返回新聊天编号，请核对电脑上的会话列表。")
	}
	if err := j.track(created.ID); err != nil || (created.Cwd != "" && normalizedRoot(created.Cwd) != normalizedRoot(cwd)) {
		b.releaseSession(r, created.ID)
		return j.failure(created.ID, "聊天已建立，但工作目录或本地回执未确认，首条消息尚未发送。")
	}
	created.Cwd = cwd
	created.Title = title(in.Text, "")
	b.mu.Lock()
	b.sessions[created.ID] = created
	b.loaded[created.ID] = true
	b.mu.Unlock()
	status, answer := b.prompt(ctx, r, created.ID, in.Text)
	if !answer.Accepted {
		return j.failure(created.ID, "聊天已建立。"+answer.Error)
	}
	result := j.target(created.ID)
	result.OK = true
	result.Accepted = true
	result.Queued = answer.Queued
	return status, result
}
