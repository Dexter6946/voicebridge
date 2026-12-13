package agents

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"net/url"
	"regexp"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf16"
	"unicode/utf8"
)

const (
	ListPath          = "/v1/tasks"
	MessagePath       = "/v1/tasks/message"
	NewChatPath       = "/v1/tasks/new"
	maxReceipts       = 4096
	maxUpstreamCursor = 1536
	// A project cursor wraps the provider cursor and 160-byte project ID in base64url.
	maxTaskCursor = 2300
)

type Task struct {
	ID           string `json:"id"`
	Title        string `json:"title"`
	Status       string `json:"status"`
	UpdatedAt    int64  `json:"updatedAt,omitempty"`
	CanSend      bool   `json:"canSend"`
	ProjectID    string `json:"projectId,omitempty"`
	ProjectTitle string `json:"projectTitle,omitempty"`
}

type TaskStatus struct {
	ID     string `json:"id"`
	Status string `json:"status"`
}

func statusForTask(tasks []Task, id string) *TaskStatus {
	for _, task := range tasks {
		if task.ID == id {
			return &TaskStatus{ID: task.ID, Status: task.Status}
		}
	}
	return nil
}

type Project struct {
	ID          string `json:"id"`
	Title       string `json:"title"`
	roots       []string
	directories []string
	serverID    string
}

type Response struct {
	OK                 bool        `json:"ok"`
	AgentRunning       *bool       `json:"agentRunning,omitempty"`
	Error              string      `json:"error,omitempty"`
	ErrorCode          string      `json:"errorCode,omitempty"`
	ProjectID          string      `json:"projectId,omitempty"`
	ProjectTitle       string      `json:"projectTitle,omitempty"`
	ProjectScopeKnown  bool        `json:"projectScopeKnown,omitempty"`
	UnavailableTaskID  string      `json:"unavailableTaskId,omitempty"`
	SelectedTaskStatus *TaskStatus `json:"selectedTaskStatus,omitempty"`
	DeletedTaskIDs     []string    `json:"deletedTaskIds,omitzero"`
	Tasks              []Task      `json:"tasks,omitempty"`
	Projects           []Project   `json:"projects,omitzero"`
	NextCursor         string      `json:"nextCursor,omitempty"`
	Source             string      `json:"source,omitempty"`
	WindowNote         string      `json:"windowNote,omitempty"`
	Accepted           bool        `json:"accepted,omitempty"`
	Queued             bool        `json:"queued,omitempty"`
	CanCreateChat      bool        `json:"canCreateChat,omitempty"`
	TaskID             string      `json:"taskId,omitempty"`
	Title              string      `json:"title,omitempty"`
	OpenOnDesktop      bool        `json:"openOnDesktop,omitempty"`
}

type message struct {
	ID     string `json:"id"`
	TaskID string `json:"taskId"`
	Text   string `json:"text"`
}

type provider interface {
	list(context.Context, string, string, string) (int, Response)
	send(context.Context, string, string, string) (int, Response)
	newChat(context.Context, newChatInput, *newChatReceipt) (int, Response)
	close()
}

type delivery struct {
	hash   [32]byte
	ready  chan struct{}
	status int
	answer Response
}

type Manager struct {
	providers    map[string]provider
	listPresence func(string) bool
	mu           sync.Mutex
	deliveries   map[string]*delivery
}

func New() *Manager {
	return NewWithCodexDesktopOpener(nil)
}

// NewWithDesktopPresence gates list requests on the desktop application's presence.
// Presence does not affect deletion lookups or the handling of message requests.
func NewWithDesktopPresence(running func(string) bool) *Manager {
	m := New()
	m.listPresence = running
	return m
}

// NewWithCodexDesktopOpener opens a new Codex chat once the private writer releases it.
func NewWithCodexDesktopOpener(open func(string)) *Manager {
	return newManager(map[string]provider{
		"codex":     newCodex(open),
		"workbuddy": newWorkBuddy(),
		"deepseek":  newDeepSeek(),
		"zcode":     newZCode(),
	})
}

// NewForWindowsDesktop creates the agent relay used by the Windows receiver.
// The receiver routes WorkBuddy requests to its own native desktop client.
func NewForWindowsDesktop(open func(string)) *Manager {
	return newManager(map[string]provider{
		"codex":    newCodex(open),
		"deepseek": newDSHDesktop(),
		"zcode":    newZCode(),
	})
}

func newManager(providers map[string]provider) *Manager {
	return &Manager{providers: providers, deliveries: make(map[string]*delivery)}
}

func (m *Manager) Close() {
	for _, p := range m.providers {
		p.close()
	}
}

func reject(status int, text string) (int, Response) {
	return status, Response{Error: text}
}

var requestID = regexp.MustCompile(`^[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}$`)
var safeTaskID = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9:_-]{0,159}$`)

func title(first, fallback string) string {
	if strings.TrimSpace(first) == "" {
		first = fallback
	}
	first = strings.Join(strings.FieldsFunc(first, func(r rune) bool { return unicode.IsSpace(r) || unicode.IsControl(r) }), " ")
	if first == "" {
		return "未命名任务"
	}
	visible := []rune(first)
	if len(visible) > 120 {
		return string(visible[:120]) + "…"
	}
	return first
}

func validText(text string) bool {
	if !utf8.ValidString(text) || strings.TrimSpace(text) == "" || len(utf16.Encode([]rune(text))) > 8000 {
		return false
	}
	for _, ch := range text {
		if unicode.IsControl(ch) && ch != '\t' && ch != '\n' && ch != '\r' {
			return false
		}
	}
	return true
}

func (m *Manager) Handle(ctx context.Context, method, path string, body []byte) (int, Response) {
	if len(path) > 6144 || len(body) > 65536 || !utf8.Valid(body) {
		return reject(400, "任务请求无效。")
	}
	endpoint, err := url.ParseRequestURI(path)
	if err != nil {
		return reject(400, "任务请求无效。")
	}
	ctx, cancel := context.WithTimeout(ctx, 13*time.Second)
	defer cancel()
	switch {
	case method == "GET" && endpoint.Path == ListPath && len(body) == 0:
		query, err := url.ParseQuery(endpoint.RawQuery)
		if values, ok := query["checkDeleted"]; ok {
			if err != nil || len(query) != 1 || len(values) != 1 {
				return reject(400, "聊天状态查询参数无效。")
			}
			return checkDeletedChats(ctx, values[0])
		}
		project := query.Get("project")
		if err != nil || len(query["provider"]) > 1 || len(query["project"]) > 1 || (project != "" && !safeTaskID.MatchString(project)) || len(query["cursor"]) > 1 || len(query.Get("cursor")) > maxTaskCursor {
			return reject(400, "任务分页参数无效。")
		}
		name := query.Get("provider")
		if name == "" {
			name = "codex"
		}
		selected, hasSelected := query["selected"]
		var selectedID string
		if hasSelected {
			if len(selected) != 1 {
				return reject(400, "所选聊天编号无效。")
			}
			id, valid := strings.CutPrefix(selected[0], name+":")
			if !valid || !safeTaskID.MatchString(id) {
				return reject(400, "所选聊天编号无效。")
			}
			selectedID = id
		}
		p := m.providers[name]
		if p == nil {
			return reject(404, "此任务来源不可用。")
		}
		if m.listPresence == nil {
			return p.list(ctx, project, query.Get("cursor"), selectedID)
		}
		running := m.listPresence(name)
		if !running {
			return 200, Response{OK: true, AgentRunning: &running}
		}
		status, response := p.list(ctx, project, query.Get("cursor"), selectedID)
		if response.OK {
			running = m.listPresence(name)
			if !running {
				return 200, Response{OK: true, AgentRunning: &running}
			}
			response.AgentRunning = &running
		}
		return status, response
	case method == "POST" && endpoint.Path == MessagePath && endpoint.RawQuery == "":
		var input message
		if json.Unmarshal(body, &input) != nil || !requestID.MatchString(input.ID) || !validText(input.Text) {
			return reject(400, "请选择任务并输入有效的消息。")
		}
		name, id, found := strings.Cut(input.TaskID, ":")
		p := m.providers[name]
		if p == nil || !found || !safeTaskID.MatchString(id) {
			return reject(400, "任务编号无效，请重新选择任务。")
		}
		return m.deliverOnce(ctx, strings.ToLower(input.ID), sha256.Sum256([]byte("send\x00"+input.TaskID+"\x00"+input.Text)), true, func() (int, Response) { return p.send(ctx, strings.ToLower(input.ID), id, input.Text) })
	case method == "POST" && endpoint.Path == NewChatPath && endpoint.RawQuery == "":
		var input newChatInput
		if json.Unmarshal(body, &input) != nil || input.Provider == "" || !requestID.MatchString(input.ID) || !validText(input.Text) || (input.ProjectID != "" && !safeTaskID.MatchString(input.ProjectID)) {
			return newChatNotStarted(400, "请选择有效项目并输入新聊天的首条消息。")
		}
		p := m.providers[input.Provider]
		if p == nil {
			return newChatNotStarted(404, "此聊天来源不可用。")
		}
		input.ID = strings.ToLower(input.ID)
		fingerprint := sha256.Sum256([]byte("new\x00" + input.Provider + "\x00" + input.ProjectID + "\x00" + input.Text))
		openOnDesktop := false
		status, answer := m.deliverOnce(ctx, input.ID, fingerprint, false, func() (int, Response) {
			receipt, err := newReceipt(input, fingerprint)
			if err != nil {
				return newChatNotStarted(503, "无法打开新聊天的本地回执目录。")
			}
			if status, answer, found := receipt.replay(); found {
				return status, answer
			}
			status, answer := p.newChat(ctx, input, receipt)
			openOnDesktop = receipt.owned && status == 200 && answer.OpenOnDesktop
			answer.OpenOnDesktop = false
			if receipt.owned {
				receipt.finish(status, answer)
			}
			return status, answer
		})
		answer.OpenOnDesktop = openOnDesktop
		return status, answer
	default:
		return reject(404, "找不到任务接口。")
	}
}

func (m *Manager) deliverOnce(ctx context.Context, request string, hash [32]byte, retainUncertain bool, send func() (int, Response)) (int, Response) {
	m.mu.Lock()
	if old := m.deliveries[request]; old != nil {
		m.mu.Unlock()
		if old.hash != hash {
			return reject(409, "此发送编号已用于其他任务或文字。")
		}
		select {
		case <-old.ready:
			return old.status, old.answer
		case <-ctx.Done():
			return reject(503, "任务通道仍在等待确认，请核对后重试原文。")
		}
	}
	if len(m.deliveries) >= maxReceipts {
		m.mu.Unlock()
		return reject(409, "任务通道的发送记录已满，请核对后重新打开接收端。")
	}
	entry := &delivery{hash: hash, ready: make(chan struct{})}
	m.deliveries[request] = entry
	m.mu.Unlock()
	status, answer := send()
	m.mu.Lock()
	entry.status, entry.answer = status, answer
	close(entry.ready)
	if status >= 400 && (status < 500 || !retainUncertain) {
		delete(m.deliveries, request)
	}
	m.mu.Unlock()
	return status, answer
}
