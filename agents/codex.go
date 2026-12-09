package agents

import (
	"context"
	"encoding/json"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"slices"
	"strings"
	"sync"
	"time"
)

const pageSize = 20

var clientInfo = map[string]string{"name": "voicebridge", "title": "Vibe 声桥", "version": "0.2.8"}

type codex struct {
	mu           sync.Mutex
	rpc          *rpcClient
	shared       bool
	closed       bool
	write        chan struct{}
	openDesktop  func(string)
	awaitingOpen sync.Map // thread ID -> private RPC connection
}

type threadStatus struct {
	Type  string   `json:"type"`
	Flags []string `json:"activeFlags"`
}

type codexThread struct {
	ID        string       `json:"id"`
	Name      string       `json:"name"`
	Preview   string       `json:"preview"`
	UpdatedAt int64        `json:"updatedAt"`
	Status    threadStatus `json:"status"`
	Cwd       string       `json:"cwd"`
	ProjectID string       `json:"projectId"`
}

type codexPage struct {
	Data       []codexThread `json:"data"`
	NextCursor string        `json:"nextCursor"`
}

type codexTurn struct {
	ID     string `json:"id"`
	Status string `json:"status"`
}

func newCodex(openDesktop func(string)) *codex {
	return &codex{write: make(chan struct{}, 1), openDesktop: openDesktop}
}

func executable(override, command string, candidates ...string) string {
	if configured := os.Getenv(override); configured != "" {
		if path, err := exec.LookPath(configured); err == nil {
			return path
		}
		return ""
	}
	if path, err := exec.LookPath(command); err == nil {
		return path
	}
	for _, candidate := range candidates {
		if path, err := exec.LookPath(candidate); err == nil {
			return path
		}
	}
	return ""
}

func codexExecutable() string {
	home, _ := os.UserHomeDir()
	if runtime.GOOS == "windows" {
		return executable("VOICEBRIDGE_CODEX", "codex.exe", filepath.Join(os.Getenv("LOCALAPPDATA"), "Microsoft", "WindowsApps", "codex.exe"))
	}
	return executable("VOICEBRIDGE_CODEX", "codex", "/opt/homebrew/bin/codex", "/usr/local/bin/codex",
		"/Applications/Codex.app/Contents/Resources/codex", filepath.Join(home, "Applications/Codex.app/Contents/Resources/codex"))
}

func codexHeadlessReply(method string) any {
	switch method {
	case "item/commandExecution/requestApproval", "item/fileChange/requestApproval", "execCommandApproval", "applyPatchApproval":
		return map[string]string{"decision": "decline"}
	case "item/permissions/requestApproval":
		return map[string]any{"permissions": map[string]any{}, "scope": "turn"}
	default:
		return nil
	}
}

func (c *codex) connect(ctx context.Context) (*rpcClient, bool, string) {
	c.mu.Lock()
	defer c.mu.Unlock()
	if c.closed {
		return nil, false, "任务通道已关闭。"
	}
	if c.rpc.running() {
		return c.rpc, c.shared, ""
	}
	c.awaitingOpen.Clear()
	program := codexExecutable()
	if program == "" {
		return nil, false, "电脑上找不到已登录的 Codex CLI。"
	}
	for _, shared := range []bool{true, false} {
		args := []string{"app-server"}
		onCall := codexHeadlessReply
		onEvent := c.onLocalEvent
		if shared {
			args = append(args, "proxy")
			if socket := os.Getenv("VOICEBRIDGE_CODEX_SOCKET"); socket != "" {
				args = append(args, "--sock", socket)
			}
			onCall = nil
			onEvent = nil
		} else {
			// A private server should give up an idle writer as soon as we unsubscribe.
			args = append(args, "-c", "thread_unload_delay_secs=0")
		}
		r, err := startRPC(program, args, rpcOptions{onCall: onCall, onEvent: onEvent})
		if err != nil {
			continue
		}
		ready, cancel := context.WithTimeout(ctx, 3500*time.Millisecond)
		var result struct {
			UserAgent string `json:"userAgent"`
		}
		err = r.call(ready, "initialize", map[string]any{"clientInfo": clientInfo, "capabilities": map[string]bool{"experimentalApi": true}}, &result)
		if err == nil && result.UserAgent != "" {
			err = r.send(ready, map[string]any{"method": "initialized"})
		}
		cancel()
		if err == nil && result.UserAgent != "" {
			c.rpc, c.shared = r, shared
			return r, shared, ""
		}
		r.close()
	}
	return nil, false, "无法连接电脑上的 Codex，请打开 Codex 后重试。"
}

func (c *codex) onLocalEvent(r *rpcClient, method string, raw json.RawMessage) {
	if method != "turn/completed" && method != "thread/closed" {
		return
	}
	var event struct {
		ThreadID string    `json:"threadId"`
		Turn     codexTurn `json:"turn"`
	}
	if json.Unmarshal(raw, &event) != nil || !safeTaskID.MatchString(event.ThreadID) {
		return
	}
	if method == "thread/closed" {
		if c.openDesktop != nil && c.awaitingOpen.CompareAndDelete(event.ThreadID, r) {
			go c.openDesktop(event.ThreadID)
		}
	} else if event.Turn.ID != "" {
		go c.releaseIdle(r, event.ThreadID, event.Turn.ID)
	}
}

func (c *codex) releaseIdle(r *rpcClient, id, completedTurn string) {
	ctx, cancel := context.WithTimeout(context.Background(), 16*time.Second)
	defer cancel()
	select {
	case c.write <- struct{}{}:
		defer func() { <-c.write }()
	case <-r.done:
		return
	case <-ctx.Done():
		return
	}
	last, err := lastCodexTurn(ctx, r, id)
	if err != nil || last.Status == "inProgress" || (completedTurn != "" && last.ID != completedTurn) {
		return
	}
	// Release the saved conversation so the desktop can reopen it after our turn.
	_ = r.call(ctx, "thread/unsubscribe", map[string]string{"threadId": id}, nil)
}

func (c *codex) close() {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.closed = true
	c.awaitingOpen.Clear()
	if c.rpc != nil {
		c.rpc.close()
	}
}

func lastCodexTurn(ctx context.Context, r *rpcClient, id string) (codexTurn, error) {
	var result struct {
		Data []codexTurn `json:"data"`
	}
	err := r.call(ctx, "thread/turns/list", map[string]any{"threadId": id, "limit": 1, "itemsView": "notLoaded"}, &result)
	if err == nil && len(result.Data) > 0 {
		return result.Data[0], nil
	}
	return codexTurn{}, err
}

func engineStatus(status threadStatus, last codexTurn) string {
	switch status.Type {
	case "active":
		for _, flag := range status.Flags {
			switch flag {
			case "waitingOnApproval", "waitingOnUserInput":
				return "waiting"
			}
		}
		return "running"
	case "systemError":
		return "failed"
	}
	switch last.Status {
	case "completed", "failed", "interrupted":
		return last.Status
	case "inProgress":
		return "savedRunning"
	}
	if status.Type == "idle" {
		return "idle"
	}
	return "unknown"
}

func codexProjects(ctx context.Context, r *rpcClient) projectCatalog {
	return codexProjectsFrom(ctx, r, readSidebar(ctx, codexHome()))
}

func codexProjectsFrom(ctx context.Context, r *rpcClient, state sidebarState) projectCatalog {
	home := codexHome()
	discovery, stop := context.WithTimeout(ctx, 1200*time.Millisecond)
	defer stop()
	var native []nativeProject
	cursor := ""
	seen := map[string]bool{}
	for {
		var page struct {
			Data []nativeProject `json:"data"`
			Next string          `json:"nextCursor"`
		}
		args := map[string]any{"sortKey": "position", "limit": 100}
		if cursor != "" {
			args["cursor"] = cursor
		}
		if err := r.call(discovery, "project/list", args, &page); err != nil {
			break
		} // Older servers expose sidebar data only via desktop state.
		native = append(native, page.Data...)
		if page.Next == "" || len(page.Next) > maxUpstreamCursor || seen[page.Next] {
			break
		}
		seen[page.Next] = true
		cursor = page.Next
	}
	return makeCatalog(state, native, home)
}

func readCodexPage(ctx context.Context, r *rpcClient, cursor string, limit int, deleted map[string]bool) (codexPage, error) {
	args := map[string]any{"archived": false, "currentAccountOnly": true, "limit": limit, "sortKey": "updated_at", "sortDirection": "desc", "useStateDbOnly": true}
	if cursor != "" {
		args["cursor"] = cursor
	}
	var page codexPage
	err := r.call(ctx, "thread/list", args, &page)
	if err == nil && len(page.NextCursor) > maxUpstreamCursor {
		err = errors.New("invalid upstream cursor")
	}
	page.Data = slices.DeleteFunc(page.Data, func(row codexThread) bool { return deleted[row.ID] })
	return page, err
}

func codexProjectPage(ctx context.Context, r *rpcClient, catalog projectCatalog, current scopedCursor, deleted map[string]bool) (codexPage, error) {
	result := codexPage{}
	seen := map[string]bool{}
	matches := func(rows []codexThread) []codexThread {
		var selected []codexThread
		for _, row := range rows {
			if safeTaskID.MatchString(row.ID) && catalog.forThread(row).ID == current.Scope {
				selected = append(selected, row)
			}
		}
		return selected
	}
	// Leave time for status lookups even if this project is sparse. A page
	// with no matching chats can still lead to older matching conversations.
	scan, stop := context.WithTimeout(ctx, 4*time.Second)
	defer stop()
	for n := 0; ; n++ {
		if n > 0 && (n >= 6 || scan.Err() != nil) {
			result.NextCursor = current.encode()
			return result, nil
		}
		page, err := readCodexPage(scan, r, current.Page, 100, deleted)
		members := matches(page.Data)
		remaining := pageSize - len(result.Data)
		if err == nil && len(members) > remaining {
			// Consume a whole, smaller native page. A count into a previous
			// snapshot could skip chats if a user moved or archived a thread.
			page, err = readCodexPage(scan, r, current.Page, remaining, deleted)
			members = matches(page.Data)
		}
		if err != nil {
			if n > 0 && scan.Err() != nil && ctx.Err() == nil {
				result.NextCursor = current.encode()
				return result, nil
			}
			return result, err
		}
		result.Data = append(result.Data, members...)
		if page.NextCursor == "" {
			return result, nil
		}
		if seen[page.NextCursor] {
			return result, errors.New("repeated Codex cursor")
		}
		seen[page.NextCursor] = true
		current.Page = page.NextCursor
		if len(result.Data) >= pageSize {
			result.NextCursor = current.encode()
			return result, nil
		}
	}
}

func (c *codex) list(ctx context.Context, project, cursor, selected string) (int, Response) {
	r, shared, problem := c.connect(ctx)
	if r == nil {
		return reject(409, problem)
	}
	state := readSidebar(ctx, codexHome())
	catalog := codexProjectsFrom(ctx, r, state)
	var page codexPage
	var err error
	if project == "" {
		page, err = readCodexPage(ctx, r, cursor, pageSize, state.Deleted)
	} else {
		if catalog.get(project).ID != project {
			return reject(404, "这个项目已移除，请刷新项目列表。")
		}
		current, invalid := decodeScope(cursor, project)
		if invalid != nil {
			return reject(400, "项目分页参数无效。")
		}
		page, err = codexProjectPage(ctx, r, catalog, current, state.Deleted)
	}
	if err != nil {
		return reject(503, "无法从 Codex 读取任务，请刷新重试。")
	}
	var unavailable string
	var selectedStatus *TaskStatus
	if selected != "" && !slices.ContainsFunc(page.Data, func(row codexThread) bool { return row.ID == selected }) {
		if state.Deleted[selected] {
			unavailable = "codex:" + selected
		} else {
			check, stop := context.WithTimeout(ctx, time.Second)
			row, err := lookupCodexThread(check, r, selected)
			// An accepted chat can be absent until the saved index catches up.
			if err == nil && row != nil {
				var last codexTurn
				if row.Status.Type != "active" {
					last, _ = lastCodexTurn(check, r, selected)
				}
				selectedStatus = &TaskStatus{ID: "codex:" + selected, Status: engineStatus(row.Status, last)}
			}
			stop()
		}
	}
	data := make([]Task, 0, len(page.Data))
	last := make([]codexTurn, len(page.Data))
	var group sync.WaitGroup
	for lane := range 5 {
		group.Go(func() {
			for i := lane; i < len(page.Data) && i < pageSize; i += 5 {
				row := page.Data[i]
				if row.Status.Type == "active" || !safeTaskID.MatchString(row.ID) {
					continue
				}
				query, stop := context.WithTimeout(ctx, 2500*time.Millisecond)
				last[i], _ = lastCodexTurn(query, r, row.ID)
				stop()
			}
		})
	}
	group.Wait()
	for i, row := range page.Data {
		if len(data) >= pageSize || !safeTaskID.MatchString(row.ID) {
			continue
		}
		state := engineStatus(row.Status, last[i])
		p := catalog.forThread(row)
		data = append(data, Task{ID: "codex:" + row.ID, Title: title(row.Name, row.Preview), Status: state, ProjectID: p.ID, ProjectTitle: p.Title,
			UpdatedAt: row.UpdatedAt * 1000, CanSend: state != "savedRunning" && (shared || state != "waiting")})
	}
	source := "saved"
	if shared {
		source = "shared"
	}
	canCreate := project == ""
	if project != "" {
		p := catalog.get(project)
		canCreate = p.serverID != "" && availableDirectory(p.directories) != ""
	}
	if selected != "" && selectedStatus == nil {
		selectedStatus = statusForTask(data, "codex:"+selected)
	}
	return 200, Response{OK: true, Tasks: data, Projects: catalog.list, NextCursor: page.NextCursor, Source: source,
		CanCreateChat: canCreate, UnavailableTaskID: unavailable, SelectedTaskStatus: selectedStatus}
}

func codexSendError(err error) (int, Response) {
	var rejected *rpcError
	if isCodexWriterConflict(err) {
		return 409, Response{ErrorCode: codexWriterConflict, Error: writerConflictMessage}
	}
	if errors.As(err, &rejected) && rejected.Code == -32602 {
		return reject(409, "Codex 未接受这条消息，请刷新任务状态后重试。")
	}
	return reject(502, "Codex 没有返回发送确认，请先在电脑核对该任务。")
}

const codexWriterConflict = "task_writer_conflict"
const writerConflictMessage = "电脑端 Codex 正在使用这条聊天。这条消息尚未发送。"
const savedTurnBusyMessage = "电脑上这条聊天仍显示为进行中。这条消息尚未发送。"

// Receipt timeouts and generic RPC failures cannot establish whether a send
// was accepted. Only a definite writer rejection permits a new-chat action.
func isCodexWriterConflict(err error) bool {
	var rejected *rpcError
	return errors.As(err, &rejected) && strings.Contains(strings.ToLower(rejected.Message), "already has an active writer")
}

func existingWriterConflict(ctx context.Context, r *rpcClient, row codexThread, reason string) (int, Response) {
	catalog := codexProjects(ctx, r)
	p := catalog.forThread(row)
	known := (p.serverID != "" && availableDirectory(p.directories) != "") || catalog.unassigned[row.ID]
	if _, explicit := catalog.explicit[row.ID]; !explicit && row.ProjectID == "" && isChatWorkspace(row.Cwd) {
		known = true
	}
	action := "可以在电脑的原聊天中发送。"
	if known {
		action = "可以在电脑的原聊天中发送，或在手机新建聊天。"
	}
	return 409, Response{ErrorCode: codexWriterConflict, Error: reason + action, TaskID: "codex:" + row.ID, ProjectID: p.ID, ProjectTitle: p.Title, ProjectScopeKnown: known}
}

func lookupCodexThread(ctx context.Context, r *rpcClient, id string) (*codexThread, error) {
	var page codexPage
	args := map[string]any{"includedThreadIds": []string{id}, "currentAccountOnly": true, "archived": false, "limit": 1, "useStateDbOnly": true}
	if err := r.call(ctx, "thread/list", args, &page); err != nil {
		return nil, err
	}
	for _, row := range page.Data {
		if row.ID == id {
			return &row, nil
		}
	}
	return nil, nil
}

func unavailableCodexThread(id string) (int, Response) {
	return 409, Response{ErrorCode: "task_unavailable", Error: "这条 Codex 聊天已删除。请选择新的发送对象。", TaskID: "codex:" + id}
}

func (c *codex) send(ctx context.Context, requestID, id, text string) (int, Response) {
	select {
	case c.write <- struct{}{}:
		defer func() { <-c.write }()
	case <-ctx.Done():
		return reject(409, "任务通道正在处理上一条消息，请稍候重试。")
	}
	r, shared, problem := c.connect(ctx)
	if r == nil {
		return reject(409, problem)
	}
	if readSidebar(ctx, codexHome()).Deleted[id] {
		return unavailableCodexThread(id)
	}
	thread, err := lookupCodexThread(ctx, r, id)
	if err != nil || thread == nil {
		return reject(409, "暂时无法核对 Codex 聊天，请稍后重试。")
	}
	row := *thread
	resumedLocally := false
	if row.Status.Type == "notLoaded" {
		last, _ := lastCodexTurn(ctx, r, id)
		if last.Status == "inProgress" {
			return existingWriterConflict(ctx, r, row, savedTurnBusyMessage)
		}
		var resumed struct {
			Thread codexThread `json:"thread"`
		}
		err := r.call(ctx, "thread/resume", map[string]any{"threadId": id, "excludeTurns": true}, &resumed)
		if err != nil || resumed.Thread.ID != id {
			if isCodexWriterConflict(err) {
				return existingWriterConflict(ctx, r, row, writerConflictMessage)
			}
			return reject(409, "Codex 无法恢复所选任务，请在电脑检查该对话。")
		}
		row = resumed.Thread
		resumedLocally = !shared
	}
	request := codexUserMessage(id, requestID, text)
	if row.Status.Type == "active" {
		if !shared && engineStatus(row.Status, codexTurn{}) == "waiting" {
			return reject(409, "该任务正在等待交互，请在电脑处理后再发送。")
		}
		last, err := lastCodexTurn(ctx, r, id)
		if err != nil || last.ID == "" || last.Status != "inProgress" {
			return reject(409, "任务状态刚刚变化，请刷新后重试。")
		}
		request["expectedTurnId"] = last.ID
		var result struct {
			TurnID string `json:"turnId"`
		}
		if err := r.call(ctx, "turn/steer", request, &result); err != nil {
			if isCodexWriterConflict(err) {
				return existingWriterConflict(ctx, r, row, writerConflictMessage)
			}
			return codexSendError(err)
		}
		if result.TurnID != last.ID {
			return reject(502, "Codex 未确认追加到所选回合，请先核对任务。")
		}
		return 200, Response{OK: true, Accepted: true}
	}
	if ctx.Err() != nil {
		if resumedLocally {
			go c.releaseIdle(r, id, "")
		}
		return reject(409, "连接耗时过长，请刷新后重试。")
	}
	status, reply := startCodexTurn(ctx, r, request)
	if status != 200 {
		if resumedLocally && status == 409 {
			go c.releaseIdle(r, id, "")
		}
		if reply.ErrorCode == codexWriterConflict {
			return existingWriterConflict(ctx, r, row, writerConflictMessage)
		}
		return status, reply
	}
	return status, reply
}

func codexUserMessage(thread, request, text string) map[string]any {
	return map[string]any{"threadId": thread, "clientUserMessageId": request, "input": []map[string]string{{"type": "text", "text": text}}}
}

func startCodexTurn(ctx context.Context, r *rpcClient, input map[string]any) (int, Response) {
	var result struct {
		Turn codexTurn `json:"turn"`
	}
	if err := r.call(ctx, "turn/start", input, &result); err != nil {
		return codexSendError(err)
	}
	if result.Turn.ID == "" {
		return reject(502, "Codex 没有返回新一轮的确认，请先核对任务。")
	}
	return 200, Response{OK: true, Accepted: true}
}

func (c *codex) newChat(ctx context.Context, in newChatInput, j *newChatReceipt) (int, Response) {
	select {
	case c.write <- struct{}{}:
		defer func() { <-c.write }()
	case <-ctx.Done():
		return newChatNotStarted(409, "Codex 正在处理另一条消息，请稍后重试。")
	}
	r, shared, reason := c.connect(ctx)
	if r == nil {
		return newChatNotStarted(409, reason)
	}
	params := map[string]any{"threadSource": "user"}
	var cwd, nativeID string
	if in.ProjectID != "" {
		p := codexProjects(ctx, r).get(in.ProjectID)
		if p.ID != in.ProjectID || p.serverID == "" {
			return newChatNotStarted(409, "Codex 当前无法确认此本地项目，请刷新后重选。")
		}
		cwd = availableDirectory(p.directories)
		if cwd == "" {
			return newChatNotStarted(409, "项目的工作目录在电脑上不可用。")
		}
		nativeID = p.serverID
		params["projectId"] = nativeID
	} else {
		var err error
		cwd, err = newWorkspace(in.ID)
		if err != nil {
			return newChatNotStarted(409, "无法准备新聊天的独立工作目录。")
		}
	}
	params["cwd"] = cwd
	if ctx.Err() != nil {
		return newChatNotStarted(409, "连接耗时过长，请重试。")
	}
	if status, answer, ok := j.claim(); !ok {
		return status, answer
	}
	var created struct {
		Thread codexThread `json:"thread"`
	}
	if err := r.call(ctx, "thread/start", params, &created); err != nil {
		var rpcErr *rpcError
		if errors.As(err, &rpcErr) && rpcErr.Code == -32602 {
			return newChatNotStarted(409, "Codex 未接受新聊天参数，请刷新并核对项目。")
		}
		return reject(502, "Codex 未确认新聊天。请核对电脑上的聊天列表。")
	}
	row := created.Thread
	if !safeTaskID.MatchString(row.ID) {
		return reject(502, "Codex 未返回新聊天编号，请核对电脑上的聊天列表。")
	}
	if err := j.track(row.ID); err != nil || row.ProjectID != nativeID || normalizedRoot(row.Cwd) != normalizedRoot(cwd) {
		if !shared {
			go c.releaseIdle(r, row.ID, "")
		}
		return j.failure(row.ID, "聊天已建立，但工作目录、项目或本地回执未确认，首条消息尚未发送。")
	}
	status, answer := startCodexTurn(ctx, r, codexUserMessage(row.ID, in.ID, in.Text))
	if !answer.Accepted {
		if status == 409 && !shared {
			go c.releaseIdle(r, row.ID, "")
		}
		return j.failure(row.ID, "聊天已建立。"+answer.Error)
	}
	result := j.target(row.ID)
	result.OK = true
	result.Accepted = true
	// The shared server can open a running chat. The private server waits until
	// thread/closed confirms its writer has been released after the first turn.
	result.OpenOnDesktop = shared
	if !shared && c.openDesktop != nil {
		c.awaitingOpen.Store(row.ID, r)
	}
	return status, result
}
