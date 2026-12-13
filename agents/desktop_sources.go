package agents

import (
	"context"
	"encoding/json"
	"io"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
)

// The native receiver supplies the installation folder of the running GUI.
// This value is never read from a phone's URL or JSON body. Neither a CLI on
// PATH nor an unattended backend is evidence that the desktop is running.
func (m *Manager) EnableDesktopSessions(root func(string) string) {
	for _, name := range []string{"opencode", "kimi", "qwen"} {
		m.providers[name] = &desktopSource{name: name, root: root, kimiOwner: kimiConnectionOwner}
	}
}

type desktopSource struct {
	name            string
	root            func(string) string
	mu              sync.Mutex
	bound           desktopBinding
	backend         provider
	window          *desktopComposer
	openTab         func(context.Context) openCodeTab
	kimiEndpoint    func() KimiEndpoint
	kimiOwner       func(net.Conn, int) bool
	kimiSelection   func() string
	requireSessions bool
	closed          bool
}

type desktopBinding struct {
	root, workspace, conversations string
	kimi                           KimiEndpoint
}

func (d *desktopSource) close() {
	d.mu.Lock()
	defer d.mu.Unlock()
	d.closed = true
	if d.backend != nil {
		d.backend.close()
		d.backend = nil
	}
}

// Keep a binding stable from the last presence check through a list/write.
// A change of desktop or its active workspace requires a new selection.
func (d *desktopSource) resolve(listing bool) (provider, string) {
	if d.closed {
		return nil, "任务通道已关闭。"
	}
	binding := desktopBinding{root: d.root(d.name)}
	if !localDirectory(binding.root) {
		return nil, "请先在电脑上打开对应的 Agent 桌面应用。"
	}
	if d.name == "kimi" {
		if d.kimiEndpoint == nil {
			return nil, kimiUnavailable
		}
		binding.kimi = d.kimiEndpoint()
		if !binding.kimi.valid() {
			return nil, kimiUnavailable
		}
	}
	if d.name == "qwen" {
		state, ok := readQwenState(qwenStatePath())
		if !ok {
			return nil, "请在 Qwen Code 桌面版中先打开一个本地工作区，再刷新列表。"
		}
		binding.workspace, binding.conversations = state.Workspace, state.Conversations
	}
	if d.backend != nil && binding == d.bound {
		return d.backend, ""
	}
	if !listing {
		return nil, "请刷新桌面会话列表，重新选择聊天或项目。"
	}
	if d.backend != nil {
		if p, ok := d.backend.(*acpProvider); ok && p.hasActiveTurn() {
			return nil, "桌面工作区已切换，请等上一条消息处理完毕后再刷新。"
		}
		d.backend.close()
		d.backend = nil
	}
	d.bound = binding
	switch d.name {
	case "kimi":
		d.backend = newKimiDesktop(binding.kimi, d.kimiOwner, d.kimiSelection)
	case "qwen":
		p := newACPProvider("qwen", "Qwen Code", binding.qwenCommand)
		p.fixedCwd = binding.workspace
		d.backend = p
	case "opencode":
		d.backend = newOpenCodeDesktop(binding.root)
	}
	return d.backend, ""
}

func (d *desktopSource) list(ctx context.Context, project, cursor, selected string) (int, Response) {
	d.mu.Lock()
	defer d.mu.Unlock()
	p, why := d.resolve(true)
	status, answer := reject(409, why)
	if p != nil {
		status, answer = p.list(ctx, project, cursor, selected)
	}
	if answer.OK {
		if _, problem := d.resolve(false); problem != "" {
			return reject(409, problem)
		}
		if d.requireSessions && project == "" && cursor == "" && (d.window == nil || !answer.CanCreateChat) {
			return reject(409, "当前桌面组件未开放完整聊天功能，请更新桌面应用和电脑接收端后刷新。")
		}
		if d.window != nil && project == "" && cursor == "" {
			// Do not attach this target to any particular project or let it
			// shift the provider's pagination cursor.
			answer.Tasks = append([]Task{d.window.target()}, answer.Tasks...)
		}
		if selected == "foreground" {
			answer.UnavailableTaskID = ""
			answer.SelectedTaskStatus = &TaskStatus{ID: d.name + ":foreground", Status: "foreground"}
		}
	} else if !d.requireSessions && (status == 409 || status == 503) && project == "" && cursor == "" && localDirectory(d.root(d.name)) &&
		(d.backend == nil || d.bound.root == d.root(d.name)) &&
		(d.window != nil || runtime.GOOS == "windows") && !d.closed {
		// Offer a separate explicit choice when the companion is absent.
		// Never treat the existing selected thread as a foreground request.
		selectedWindow := ""
		if selected == "foreground" {
			selectedWindow = selected
		}
		_, page := (&desktopComposer{name: d.name}).list(ctx, "", "", selectedWindow)
		page.WindowNote = answer.Error
		return 200, page
	}
	return status, answer
}

func (d *desktopSource) send(ctx context.Context, request, id, text string) (int, Response) {
	if id == "foreground" && d.openTab == nil && d.kimiEndpoint == nil {
		if d.window == nil || !localDirectory(d.root(d.name)) {
			return reject(409, "请在电脑上打开所选应用。")
		}
		return d.window.send(ctx, request, id, text)
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	p, why := d.resolve(id == "foreground")
	if p == nil {
		return reject(409, why)
	}
	if id == "foreground" {
		if k, ok := p.(*kimiDesktop); ok {
			return k.send(ctx, request, id, text)
		}
		if o, ok := p.(*openCodeDesktop); ok {
			return o.sendChecked(ctx, request, id, text, d.openTab)
		}
		return reject(409, "无法确认当前会话，请选择历史聊天。")
	}
	return p.send(ctx, request, id, text)
}

func (d *desktopSource) newChat(ctx context.Context, in newChatInput, j *newChatReceipt) (int, Response) {
	d.mu.Lock()
	defer d.mu.Unlock()
	p, why := d.resolve(false)
	if p == nil {
		return newChatNotStarted(409, why)
	}
	return p.newChat(ctx, in, j)
}

func desktopResources(root string) string {
	if runtime.GOOS == "darwin" {
		return filepath.Join(root, "Contents", "Resources")
	}
	return filepath.Join(root, "resources")
}

func executableName(name string) string {
	if runtime.GOOS == "windows" {
		return name + ".exe"
	}
	return name
}

type qwenState struct {
	Workspace     string `json:"workspace"`
	Conversations string `json:"conversations_dir"`
}

func qwenStatePath() string {
	base, err := os.UserConfigDir()
	if err != nil || !filepath.IsAbs(base) {
		return ""
	}
	return filepath.Join(base, "com.alibaba.qwen-code", "desktop-state.json")
}

func readQwenState(path string) (qwenState, bool) {
	var s qwenState
	f, err := os.Open(path)
	if err != nil {
		return s, false
	}
	defer f.Close()
	raw, err := io.ReadAll(io.LimitReader(f, 65537))
	if err != nil || len(raw) > 65536 || json.Unmarshal(raw, &s) != nil || !localDirectory(s.Workspace) ||
		(s.Conversations != "" && !localDirectory(s.Conversations)) {
		return qwenState{}, false
	}
	s.Workspace = filepath.Clean(s.Workspace)
	return s, true
}

func localDirectory(path string) bool {
	return filepath.IsAbs(path) && !strings.HasPrefix(strings.ReplaceAll(path, "\\", "/"), "//") &&
		availableDirectory([]string{path}) != ""
}

func (b desktopBinding) qwenCommand() (string, []string, []string) {
	root := b.root
	if runtime.GOOS == "darwin" {
		root = desktopResources(root)
	}
	dir := filepath.Join(root, "runtime", "qwen-code")
	node := filepath.Join(dir, "node", "node.exe")
	if runtime.GOOS != "windows" {
		node = filepath.Join(dir, "node", "bin", "node")
	}
	cli := filepath.Join(dir, "lib", "cli-entry.js")
	if !zCodeFile(node) || !zCodeFile(cli) {
		return "", nil, nil
	}
	env := []string{"QWEN_CONVERSATIONS_DIR=" + b.conversations}
	// Cache bytecode only in the current user's cache, never in a project.
	if cache, err := os.UserCacheDir(); err == nil && localDirectory(cache) {
		env = append(env, "NODE_COMPILE_CACHE="+filepath.Join(cache, "VoiceBridge", "qwen-node-cache"))
	}
	return node, []string{cli, "--acp"}, env
}
