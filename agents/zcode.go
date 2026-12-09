package agents

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

const zCodeProvider = "zcode"

type zCodeBackend struct {
	mu                sync.Mutex
	rpc               *rpcClient
	closed            bool
	createUnsupported bool
}

type zCodeWorkspace struct {
	Path string `json:"workspacePath"`
	Key  string `json:"workspaceKey"`
}

type zCodeSession struct {
	ID        string         `json:"sessionId"`
	Title     string         `json:"title"`
	Status    string         `json:"status"`
	UpdatedAt int64          `json:"updatedAt"`
	Workspace zCodeWorkspace `json:"workspace"`
}

type zCodeAck struct {
	ID      string `json:"commandId"`
	Status  string `json:"status"`
	Reason  string `json:"reasonCode"`
	Message string `json:"message"`
	Result  struct {
		Type      string `json:"type"`
		SessionID string `json:"sessionId"`
		Input     struct {
			ID string `json:"inputId"`
		} `json:"input"`
	} `json:"result"`
}

func newZCode() provider { return &zCodeBackend{} }

func zCodeLaunch() (string, []string, []string) {
	args := []string{"app-server", "--surface", "desktop"}
	if os.Getenv("VOICEBRIDGE_ZCODE_CLI") != "" {
		return executable("VOICEBRIDGE_ZCODE_CLI", "zcode"), args, nil
	}
	var roots []string
	if root := os.Getenv("VOICEBRIDGE_ZCODE_ROOT"); root != "" {
		if !filepath.IsAbs(root) {
			return "", nil, nil
		}
		roots = append(roots, root)
	} else {
		switch runtime.GOOS {
		case "windows":
			if dir := os.Getenv("LOCALAPPDATA"); dir != "" {
				roots = append(roots, filepath.Join(dir, "Programs", "ZCode"))
			}
			if dir := os.Getenv("ProgramFiles"); dir != "" {
				roots = append(roots, filepath.Join(dir, "ZCode"))
			}
		case "darwin":
			roots = append(roots, "/Applications/ZCode.app")
			if home, err := os.UserHomeDir(); err == nil {
				roots = append(roots, filepath.Join(home, "Applications", "ZCode.app"))
			}
		}
	}
	for _, root := range roots {
		resources, host := filepath.Join(root, "resources"), filepath.Join(root, "ZCode.exe")
		if runtime.GOOS == "darwin" {
			resources = filepath.Join(root, "Contents", "Resources")
			host = filepath.Join(root, "Contents", "MacOS", "ZCode")
		}
		entry := filepath.Join(resources, "glm", "zcode.cjs")
		config := filepath.Join(resources, "config", "provider", "zcode-builtin.json")
		if zCodeFile(host) && zCodeFile(entry) && zCodeFile(config) {
			return host, append([]string{entry}, args...), []string{
				"ELECTRON_RUN_AS_NODE=1", "ZCODE_BUILTIN_PROVIDER_CONFIG_FILE=" + config,
			}
		}
	}
	if os.Getenv("VOICEBRIDGE_ZCODE_ROOT") != "" {
		return "", nil, nil
	}
	return executable("VOICEBRIDGE_ZCODE_CLI", "zcode"), args, nil
}

func zCodeFile(path string) bool {
	info, err := os.Stat(path)
	return err == nil && info.Mode().IsRegular()
}

func zCodeReply(method string) any {
	if method == "session/requestRuntimePreferences" {
		return map[string]bool{
			"nativeSearchEnhancementsEnabled":      false,
			"askUserQuestionAutoResolutionEnabled": false,
		}
	}
	return nil
}

func (z *zCodeBackend) connect(ctx context.Context) (*rpcClient, string) {
	z.mu.Lock()
	defer z.mu.Unlock()
	if z.closed {
		return nil, "任务通道已关闭。"
	}
	if z.rpc.running() {
		return z.rpc, ""
	}
	program, args, env := zCodeLaunch()
	if program == "" {
		return nil, "没有找到 ZCode 桌面版或官方命令行。"
	}
	r, err := startRPC(program, args, rpcOptions{env: env, onCall: zCodeReply})
	if err != nil {
		return nil, "无法启动 ZCode 本地接收服务。"
	}
	ready, cancel := context.WithTimeout(ctx, 7*time.Second)
	defer cancel()
	var capabilities struct {
		HistoryFirst bool `json:"historyFirst"`
	}
	if err := r.call(ready, "runtime/capabilities", struct{}{}, &capabilities); err != nil || !capabilities.HistoryFirst {
		r.close()
		return nil, "当前 ZCode 未提供兼容的本地聊天接口。"
	}
	if _, err := zCodeQuery(ready, r, "voicebridge-capability-check", nil); err != nil {
		r.close()
		return nil, "当前 ZCode 未提供兼容的本地消息接口。"
	}
	z.rpc = r
	z.createUnsupported = false
	return r, ""
}

func (z *zCodeBackend) canCreate(r *rpcClient) bool {
	z.mu.Lock()
	defer z.mu.Unlock()
	return z.rpc == r && !z.createUnsupported
}

func (z *zCodeBackend) close() {
	z.mu.Lock()
	defer z.mu.Unlock()
	z.closed = true
	if z.rpc != nil {
		z.rpc.close()
	}
}

func zCodeList(ctx context.Context, r *rpcClient, ids ...string) ([]zCodeSession, error) {
	params := map[string]any{"limit": 256}
	if len(ids) > 0 {
		params = map[string]any{"sessionIds": ids}
	}
	var response struct {
		Sessions []zCodeSession `json:"sessions"`
	}
	if err := r.call(ctx, "session/list", params, &response); err != nil {
		return nil, err
	}
	if response.Sessions == nil {
		return nil, fmt.Errorf("ZCode did not return a sessions array")
	}
	return response.Sessions, nil
}

func zCodeStatus(row zCodeSession) (string, bool) {
	switch strings.ToLower(row.Status) {
	case "idle", "ready", "completed":
		return "idle", zCodeLocalWorkspace(row.Workspace)
	case "running", "busy", "working":
		return "running", false
	case "waiting", "pending", "awaiting_permission":
		return "waiting", false
	case "failed", "error":
		return "failed", false
	default:
		return "unknown", false
	}
}

func zCodeLocalWorkspace(workspace zCodeWorkspace) bool {
	return filepath.IsAbs(workspace.Path) &&
		filepath.IsAbs(workspace.Key) &&
		normalizedRoot(workspace.Path) == normalizedRoot(workspace.Key)
}

func (z *zCodeBackend) list(ctx context.Context, project, cursor, selected string) (int, Response) {
	scope, err := decodeScope(cursor, project)
	if err != nil {
		return reject(400, "项目分页参数无效。")
	}
	var anchor int64
	var anchorID string
	if scope.Page != "" {
		stamp, id, ok := strings.Cut(scope.Page, "|")
		anchor, err = strconv.ParseInt(stamp, 10, 64)
		if err != nil || !ok || !safeTaskID.MatchString(id) {
			return reject(400, "项目分页参数无效。")
		}
		anchorID = id
	}
	r, issue := z.connect(ctx)
	if r == nil {
		return reject(503, issue)
	}
	rows, err := zCodeList(ctx, r)
	if err != nil {
		return reject(503, "无法读取 ZCode 聊天，请刷新后重试。")
	}
	sort.Slice(rows, func(i, j int) bool {
		if rows[i].UpdatedAt != rows[j].UpdatedAt {
			return rows[i].UpdatedAt > rows[j].UpdatedAt
		}
		return rows[i].ID < rows[j].ID
	})
	const pageSize = 40
	tasks := make([]Task, 0, pageSize)
	projects := []Project{}
	seenProjects, seenSessions := map[string]bool{}, map[string]bool{}
	var selectedStatus *TaskStatus
	next := ""
	for _, row := range rows {
		if !safeTaskID.MatchString(row.ID) || seenSessions[row.ID] || retiredACPSession(row.Status) ||
			!zCodeLocalWorkspace(row.Workspace) {
			continue
		}
		seenSessions[row.ID] = true
		if row.ID == selected {
			status, _ := zCodeStatus(row)
			selectedStatus = &TaskStatus{ID: zCodeProvider + ":" + row.ID, Status: status}
		}
		group := cwdProject(row.Workspace.Path)
		if group.ID != "" && !seenProjects[group.ID] {
			seenProjects[group.ID] = true
			projects = append(projects, group)
		}
		if project != "" && group.ID != project {
			continue
		}
		if anchorID != "" && (row.UpdatedAt > anchor || row.UpdatedAt == anchor && row.ID <= anchorID) {
			continue
		}
		if len(tasks) == pageSize {
			if next == "" {
				tail := tasks[len(tasks)-1]
				next = scopedCursor{Scope: project, Page: strconv.FormatInt(tail.UpdatedAt, 10) + "|" +
					strings.TrimPrefix(tail.ID, zCodeProvider+":")}.encode()
			}
			continue
		}
		status, writable := zCodeStatus(row)
		tasks = append(tasks, Task{
			ID: zCodeProvider + ":" + row.ID, Title: title(row.Title, ""), Status: status, UpdatedAt: row.UpdatedAt,
			CanSend: writable, ProjectID: group.ID, ProjectTitle: group.Title,
		})
	}
	if project != "" && !seenProjects[project] {
		return reject(404, "这个 ZCode 项目已不可用，请刷新项目列表。")
	}
	response := Response{OK: true, Tasks: tasks, Projects: projects, NextCursor: next, Source: "saved", CanCreateChat: z.canCreate(r),
		SelectedTaskStatus: selectedStatus}
	if selected != "" && anchorID == "" && !seenSessions[selected] {
		// Saved/active rows can legitimately be absent from the index.
		if exact, err := zCodeList(ctx, r, selected); err == nil && len(exact) == 1 && exact[0].ID == selected {
			if retiredACPSession(exact[0].Status) {
				response.UnavailableTaskID = zCodeProvider + ":" + selected
			} else if zCodeLocalWorkspace(exact[0].Workspace) {
				status, _ := zCodeStatus(exact[0])
				response.SelectedTaskStatus = &TaskStatus{ID: zCodeProvider + ":" + selected, Status: status}
			}
		}
	}
	return 200, response
}

func zCodeCommand(ctx context.Context, r *rpcClient, command, kind string, workspace zCodeWorkspace, session *string, payload any) (zCodeAck, error) {
	var answer zCodeAck
	err := r.call(ctx, "v4/command", map[string]any{
		"commandId": command, "clientId": "voicebridge", "sessionId": session,
		"workspace": workspace, "type": kind, "payload": payload, "issuedAt": time.Now().UnixMilli(),
	}, &answer)
	if err == nil && answer.ID != command {
		err = fmt.Errorf("ZCode returned a different request ID")
	}
	if err == nil && answer.Status == "duplicate" {
		answer, err = zCodeQuery(ctx, r, command, session)
	}
	return answer, err
}

func zCodeQuery(ctx context.Context, r *rpcClient, command string, session *string) (zCodeAck, error) {
	var response struct {
		Results []struct {
			Key struct {
				Command string  `json:"commandId"`
				Session *string `json:"sessionId"`
			} `json:"key"`
			Result json.RawMessage `json:"result"`
		} `json:"results"`
	}
	if err := r.call(ctx, "v4/commands/query", map[string]any{"commands": []map[string]any{
		{"commandId": command, "sessionId": session},
	}}, &response); err != nil {
		return zCodeAck{}, err
	}
	if len(response.Results) != 1 {
		return zCodeAck{}, fmt.Errorf("ZCode returned an invalid command lookup")
	}
	row := response.Results[0]
	if row.Key.Command != command || (row.Key.Session == nil) != (session == nil) ||
		(session != nil && *row.Key.Session != *session) {
		return zCodeAck{}, fmt.Errorf("ZCode command lookup did not match the requested target")
	}
	if string(row.Result) == `"unknown"` {
		return zCodeAck{}, nil
	}
	var answer zCodeAck
	if err := json.Unmarshal(row.Result, &answer); err != nil || answer.ID != command {
		return zCodeAck{}, fmt.Errorf("ZCode command lookup did not confirm the request ID")
	}
	return answer, nil
}

func (ack zCodeAck) modelMissing() bool {
	return ack.Status == "failed" && ack.Reason == "fault.command.executionFailed" &&
		strings.TrimSpace(ack.Message) == "Session model must be provider-qualified:"
}

func (z *zCodeBackend) send(ctx context.Context, request, id, text string) (int, Response) {
	r, issue := z.connect(ctx)
	if r == nil {
		return reject(409, issue)
	}
	rows, err := zCodeList(ctx, r, id)
	if err != nil || len(rows) > 1 || len(rows) == 1 && rows[0].ID != id {
		return reject(409, "无法核对所选 ZCode 聊天，请先刷新。")
	}
	if len(rows) == 0 {
		return reject(409, "无法核对所选 ZCode 聊天，请先刷新。")
	}
	if retiredACPSession(rows[0].Status) {
		return 409, Response{ErrorCode: "task_unavailable", TaskID: zCodeProvider + ":" + id,
			Error: "这条 ZCode 聊天已删除或不可用。"}
	}
	row := rows[0]
	if _, canSend := zCodeStatus(row); !canSend || availableDirectory([]string{row.Workspace.Path}) == "" {
		return reject(409, "所选 ZCode 聊天当前无法发送，请在电脑上核对。")
	}
	var resumed struct {
		Session zCodeSession `json:"session"`
	}
	if err := r.call(ctx, "session/resume", map[string]any{"sessionId": id, "workspace": row.Workspace}, &resumed); err != nil ||
		resumed.Session.ID != id || !zCodeLocalWorkspace(resumed.Session.Workspace) ||
		normalizedRoot(resumed.Session.Workspace.Path) != normalizedRoot(row.Workspace.Path) {
		return reject(409, "无法恢复所选 ZCode 聊天，草稿已保留。")
	}
	if _, canSend := zCodeStatus(resumed.Session); !canSend {
		return reject(409, "ZCode 聊天正在处理另一轮消息，请稍后重试。")
	}
	ack, err := zCodeCommand(ctx, r, request, "sendText", row.Workspace, &id, map[string]string{"text": text})
	if err == nil && ack.Status == "accepted" {
		return 202, Response{OK: true, Accepted: true, Queued: true}
	}
	if err == nil && ack.modelMissing() {
		return reject(409, "ZCode 缺少可用的模型配置。请在电脑上配置模型后重试。")
	}
	if err == nil && (ack.Status == "rejected" || ack.Status == "stale" || ack.Status == "noop") {
		return reject(409, "ZCode 拒绝了本次投递。请在电脑核对聊天或模型配置。")
	}
	return reject(502, "ZCode 未确认本次投递，请先在电脑核对这条聊天。")
}

func (z *zCodeBackend) newChat(ctx context.Context, in newChatInput, receipt *newChatReceipt) (int, Response) {
	r, issue := z.connect(ctx)
	if r == nil {
		return newChatNotStarted(409, issue)
	}
	if !z.canCreate(r) {
		return newChatNotStarted(409, "当前 ZCode 未开放兼容的新建聊天接口。")
	}
	var cwd string
	if in.ProjectID == "" {
		var err error
		cwd, err = newWorkspace(in.ID)
		if err != nil {
			return newChatNotStarted(409, "无法准备新聊天的独立工作目录。")
		}
	} else {
		rows, err := zCodeList(ctx, r)
		if err != nil {
			return newChatNotStarted(409, "无法核对 ZCode 项目，请刷新后重试。")
		}
		for _, row := range rows {
			if zCodeLocalWorkspace(row.Workspace) && !retiredACPSession(row.Status) &&
				cwdProject(row.Workspace.Path).ID == in.ProjectID {
				cwd = availableDirectory([]string{row.Workspace.Path})
				break
			}
		}
		if cwd == "" {
			return newChatNotStarted(409, "所选 ZCode 项目或工作目录不可用。")
		}
	}
	if status, answer, ok := receipt.claim(); !ok {
		return status, answer
	}
	id := "session_" + strings.ReplaceAll(in.ID, "-", "")
	ack, err := zCodeCommand(ctx, r, in.ID, "createSession", zCodeWorkspace{Path: cwd, Key: cwd}, nil, map[string]any{
		"workspaceId": cwd, "sessionId": id, "firstInput": map[string]string{"text": in.Text},
	})
	if err == nil && ack.Status == "accepted" &&
		ack.Result.Type == "createSession" && ack.Result.SessionID == id && ack.Result.Input.ID == in.ID {
		if err := receipt.track(id); err != nil {
			return receipt.failure(id, "ZCode 已确认创建，但本地回执无法保存。请先核对电脑上的聊天。")
		}
		answer := receipt.target(id)
		answer.OK, answer.Accepted, answer.Queued = true, true, true
		return 202, answer
	}
	var rpcErr *rpcError
	if errors.As(err, &rpcErr) && rpcErr.Code == -32601 {
		z.mu.Lock()
		if z.rpc == r {
			z.createUnsupported = true
		}
		z.mu.Unlock()
		return newChatNotStarted(409, "当前 ZCode 未开放兼容的新建聊天接口。")
	}
	if err == nil && (ack.Status == "rejected" || ack.Status == "stale" || ack.Status == "noop") {
		return newChatNotStarted(409, "ZCode 拒绝了该请求。请在电脑核对模型配置和登录状态。")
	}
	if err == nil && ack.modelMissing() {
		return newChatNotStarted(409, "ZCode 缺少可用的模型配置。请在电脑上配置模型后重试。")
	}
	return reject(502, "ZCode 未确认新聊天，请先在电脑核对会话列表。")
}
