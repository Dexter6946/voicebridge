package agents

import "context"

// EnableDesktopComposers exposes exactly one destination for clients which
// have no verified API for the conversation selected in the desktop UI.
// The native receiver must recheck the focused app and composer at write time.
func (m *Manager) EnableDesktopComposers(send func(context.Context, string, string, string) (int, Response)) {
	for _, name := range []string{"claude", "cursor", "trae", "antigravity", "doubaowork"} {
		m.providers[name] = &desktopComposer{name: name, submit: send, present: m.listPresence}
	}
	m.EnableSessionWindows(send)
}

// EnableSessionWindows adds an explicit, app-specific current chat alongside
// desktop history. On Windows the native receiver handles this ID itself.
func (m *Manager) EnableSessionWindows(send func(context.Context, string, string, string) (int, Response)) {
	for _, p := range m.providers {
		if d, ok := p.(*desktopSource); ok {
			d.window = &desktopComposer{name: d.name, submit: send, present: m.listPresence}
		}
	}
}

type desktopComposer struct {
	name    string
	present func(string) bool
	submit  func(context.Context, string, string, string) (int, Response)
}

func (p *desktopComposer) close() {}
func (p *desktopComposer) target() Task {
	return Task{ID: p.name + ":foreground", Title: "当前聊天", Status: "foreground", CanSend: true}
}

func (p *desktopComposer) list(_ context.Context, project, cursor, selected string) (int, Response) {
	if project != "" || cursor != "" || selected != "" && selected != "foreground" {
		return reject(400, "该应用仅支持当前窗口。")
	}
	tasks := []Task{p.target()}
	return 200, Response{OK: true, Source: "foreground", Tasks: tasks, Projects: []Project{}, SelectedTaskStatus: statusForTask(tasks, p.name+":"+selected)}
}
func (p *desktopComposer) send(ctx context.Context, request, id, text string) (int, Response) {
	if id != "foreground" {
		return reject(400, "请选择对应桌面应用的当前窗口。")
	}
	if p.present == nil || !p.present(p.name) || p.submit == nil {
		return reject(409, "桌面应用已关闭，请重新打开并选择聊天。")
	}
	return p.submit(ctx, request, p.name, text)
}
func (p *desktopComposer) newChat(context.Context, newChatInput, *newChatReceipt) (int, Response) {
	return newChatNotStarted(409, "请在电脑上新建聊天，再选择当前窗口。")
}
