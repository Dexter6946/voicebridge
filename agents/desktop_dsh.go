package agents

import (
	"bytes"
	"context"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

const dshDesktopProviderID = "deepseek"

type dshDesktop struct {
	endpointFile func() (string, error)
	client       *http.Client
}

type dshDesktopEndpoint struct {
	Version int    `json:"version"`
	Port    int    `json:"port"`
	Token   string `json:"token"`
}

type dshDesktopSession struct {
	ID        string `json:"id"`
	Title     string `json:"title"`
	Cwd       string `json:"cwd"`
	UpdatedAt int64  `json:"updatedAt"`
	Status    string `json:"status"`
	CanSend   bool   `json:"canSend"`
}

type dshDesktopResult struct {
	Sessions []dshDesktopSession `json:"sessions"`
	ID       string              `json:"id"`
	Accepted bool                `json:"accepted"`
	Code     string              `json:"code"`
}

func dshDesktopEndpointFile() (string, error) {
	base, err := os.UserCacheDir()
	if err != nil || !filepath.IsAbs(base) {
		return "", errors.New("desktop endpoint unavailable")
	}
	return filepath.Join(base, "VibeVoidge", "DSHDesktop", "endpoint.json"), nil
}

func newDSHDesktop() provider {
	return &dshDesktop{endpointFile: dshDesktopEndpointFile, client: &http.Client{
		Timeout: 10 * time.Second,
		Transport: &http.Transport{DisableKeepAlives: true, MaxResponseHeaderBytes: 8192,
			DialContext: (&net.Dialer{Timeout: time.Second}).DialContext},
		CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
	}}
}

func (d *dshDesktop) close() { d.client.CloseIdleConnections() }

func (d *dshDesktop) endpoint() (dshDesktopEndpoint, error) {
	var endpoint dshDesktopEndpoint
	path, err := d.endpointFile()
	if err != nil {
		return endpoint, err
	}
	info, err := os.Lstat(path)
	if err != nil || !info.Mode().IsRegular() || info.Size() > 4096 {
		return endpoint, errors.New("desktop endpoint unavailable")
	}
	file, err := os.Open(path)
	if err != nil {
		return endpoint, err
	}
	defer file.Close()
	err = json.NewDecoder(io.LimitReader(file, 4097)).Decode(&endpoint)
	key, keyErr := hex.DecodeString(endpoint.Token)
	if err != nil || endpoint.Version != 1 || endpoint.Port < 1024 || endpoint.Port > 65535 || keyErr != nil || len(key) != 32 {
		return dshDesktopEndpoint{}, errors.New("invalid desktop endpoint")
	}
	return endpoint, nil
}

func (d *dshDesktop) call(ctx context.Context, ep dshDesktopEndpoint, method, route string, input any) (int, dshDesktopResult, error) {
	var result dshDesktopResult
	var body io.Reader
	if input != nil {
		data, err := json.Marshal(input)
		if err != nil {
			return 0, result, err
		}
		body = bytes.NewReader(data)
	}
	request, err := http.NewRequestWithContext(ctx, method, "http://127.0.0.1:"+strconv.Itoa(ep.Port)+route, body)
	if err != nil {
		return 0, result, err
	}
	request.Header.Set("Authorization", "Bearer "+ep.Token)
	if body != nil {
		request.Header.Set("Content-Type", "application/json")
	}
	response, err := d.client.Do(request)
	if err != nil {
		return 0, result, err
	}
	defer response.Body.Close()
	if response.StatusCode == http.StatusUnauthorized {
		return response.StatusCode, result, nil
	}
	if err = json.NewDecoder(io.LimitReader(response.Body, 8<<20)).Decode(&result); err != nil {
		return 0, dshDesktopResult{}, err
	}
	return response.StatusCode, result, nil
}

func (d *dshDesktop) sessions(ctx context.Context, ep dshDesktopEndpoint, selected string) ([]dshDesktopSession, bool) {
	if selected != "" {
		status, response, err := d.call(ctx, ep, "GET", "/v1/sessions?selected="+url.QueryEscape(selected), nil)
		// The previous desktop plugin rejects query parameters. Its ordinary list
		// still carries a conservative snapshot of this exact session's status.
		if err != nil || status != http.StatusNotFound || response.Code != "route_unavailable" {
			return response.Sessions, err == nil && status == 200 && response.Sessions != nil
		}
	}
	status, response, err := d.call(ctx, ep, "GET", "/v1/sessions", nil)
	return response.Sessions, err == nil && status == 200 && response.Sessions != nil
}

func (d *dshDesktop) list(ctx context.Context, project, cursor, selected string) (int, Response) {
	current, err := decodeScope(cursor, project)
	if err != nil {
		return reject(400, "聊天分页参数无效。")
	}
	var anchor int64
	var anchorID string
	if current.Page != "" {
		stamp, id, found := strings.Cut(current.Page, "|")
		anchor, err = strconv.ParseInt(stamp, 10, 64)
		if !found || err != nil || anchor < 0 || !safeTaskID.MatchString(id) {
			return reject(400, "聊天分页参数无效。")
		}
		anchorID = id
	}
	endpoint, err := d.endpoint()
	if err != nil {
		return reject(409, "请先打开已登录的 DeepSeek Harness 桌面端并启用声桥接入。")
	}
	rows, ok := d.sessions(ctx, endpoint, selected)
	if !ok {
		return reject(503, "暂时无法读取 DeepSeek Harness 桌面聊天，请刷新后重试。")
	}
	sort.Slice(rows, func(i, j int) bool {
		if rows[i].UpdatedAt != rows[j].UpdatedAt {
			return rows[i].UpdatedAt > rows[j].UpdatedAt
		}
		return rows[i].ID < rows[j].ID
	})
	response := Response{OK: true, Source: "desktop", CanCreateChat: project == ""}
	known := make(map[string]bool)
	seen := make(map[string]bool)
	var last dshDesktopSession
	for _, row := range rows {
		if !safeTaskID.MatchString(row.ID) || seen[row.ID] {
			continue
		}
		seen[row.ID] = true
		state := row.Status
		switch state {
		case "running", "waiting", "idle", "completed", "failed", "interrupted":
		default:
			state = "unknown"
		}
		if row.ID == selected {
			response.SelectedTaskStatus = &TaskStatus{ID: dshDesktopProviderID + ":" + row.ID, Status: state}
		}
		root := cwdProject(row.Cwd)
		if root.ID != "" && !known[root.ID] {
			known[root.ID] = true
			response.Projects = append(response.Projects, Project{ID: root.ID, Title: root.Title})
		}
		if project != "" && root.ID != project {
			continue
		}
		if !response.CanCreateChat && availableDirectory([]string{row.Cwd}) != "" {
			response.CanCreateChat = true
		}
		if anchorID != "" && (row.UpdatedAt > anchor || (row.UpdatedAt == anchor && row.ID <= anchorID)) {
			continue
		}
		if len(response.Tasks) == pageSize {
			if response.NextCursor == "" {
				response.NextCursor = scopedCursor{Scope: project, Page: strconv.FormatInt(last.UpdatedAt, 10) + "|" + last.ID}.encode()
			}
			continue
		}
		response.Tasks = append(response.Tasks, Task{ID: dshDesktopProviderID + ":" + row.ID, Title: title(row.Title, root.Title),
			UpdatedAt: row.UpdatedAt, Status: state, CanSend: row.CanSend, ProjectID: root.ID, ProjectTitle: root.Title})
		last = row
	}
	if selected != "" && !seen[selected] {
		response.UnavailableTaskID = dshDesktopProviderID + ":" + selected
	}
	return 200, response
}

func (d *dshDesktop) send(ctx context.Context, request, id, text string) (int, Response) {
	endpoint, err := d.endpoint()
	if err != nil {
		return reject(409, "请先打开已登录的 DeepSeek Harness 桌面端。")
	}
	return d.prompt(ctx, endpoint, request, id, text)
}

func (d *dshDesktop) prompt(ctx context.Context, endpoint dshDesktopEndpoint, request, id, text string) (int, Response) {
	status, result, err := d.call(ctx, endpoint, "POST", "/v1/prompt", struct {
		ID        string `json:"id"`
		RequestID string `json:"requestId"`
		Text      string `json:"text"`
	}{id, request, text})
	switch {
	case err != nil:
		return reject(502, "尚未收到 DeepSeek Harness 桌面的投递回执，请先检查原聊天。")
	case status == 404 && result.Code == "session_unavailable":
		return 409, Response{ErrorCode: "task_unavailable", Error: "这条 DeepSeek Harness 聊天已不可用，请重新选择。", TaskID: dshDesktopProviderID + ":" + id}
	case status == 409 && result.Code == "session_waiting":
		return reject(409, "这条 DeepSeek Harness 聊天正在等待你在桌面端处理。")
	case status == 409 && result.Code == "session_needs_desktop":
		return reject(409, "请先在 DeepSeek Harness 桌面端打开并恢复这条聊天。")
	case status == 401:
		return reject(409, "DeepSeek Harness 桌面连接已变更，请刷新任务后重试。")
	case status == 200 && result.Accepted && result.ID == id:
		return 202, Response{OK: true, Accepted: true, Queued: true, TaskID: dshDesktopProviderID + ":" + id}
	default:
		return reject(502, "DeepSeek Harness 桌面端没有确认收下这条消息，请先检查原聊天。")
	}
}

func (d *dshDesktop) newChat(ctx context.Context, in newChatInput, receipt *newChatReceipt) (int, Response) {
	endpoint, err := d.endpoint()
	if err != nil {
		return newChatNotStarted(409, "请先打开已登录的 DeepSeek Harness 桌面端。")
	}
	var cwd string
	if in.ProjectID == "" {
		cwd, err = newWorkspace(in.ID)
		if err != nil {
			return newChatNotStarted(409, "无法准备新聊天目录。")
		}
	} else {
		rows, ok := d.sessions(ctx, endpoint, "")
		if !ok {
			return newChatNotStarted(503, "暂时无法确认 DeepSeek Harness 项目，请刷新后重试。")
		}
		for _, row := range rows {
			if cwdProject(row.Cwd).ID == in.ProjectID {
				if cwd = availableDirectory([]string{row.Cwd}); cwd != "" {
					break
				}
			}
		}
		if cwd == "" {
			return newChatNotStarted(409, "没有找到该 DeepSeek Harness 项目的有效目录。")
		}
	}
	if status, answer, claimed := receipt.claim(); !claimed {
		return status, answer
	}
	status, created, err := d.call(ctx, endpoint, "POST", "/v1/new", map[string]string{"cwd": cwd, "requestId": in.ID})
	if err != nil || status != 200 || created.ID != in.ID {
		return reject(502, "DeepSeek Harness 桌面端尚未确认新聊天，请先查看电脑上的聊天列表。")
	}
	if err = receipt.track(created.ID); err != nil {
		return receipt.failure(created.ID, "聊天已创建，但无法保存发送目标回执。")
	}
	status, answer := d.prompt(ctx, endpoint, in.ID, created.ID, in.Text)
	if !answer.Accepted {
		return receipt.failure(created.ID, answer.Error)
	}
	target := receipt.target(created.ID)
	target.OK, target.Accepted, target.Queued = true, true, answer.Queued
	return status, target
}
