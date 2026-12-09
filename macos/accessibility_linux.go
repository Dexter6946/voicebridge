package main

import (
	"context"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"time"
	"unicode/utf8"

	"github.com/godbus/dbus/v5"
)

const (
	atspiRegistry   = "org.a11y.atspi.Registry"
	atspiAccessible = "org.a11y.atspi.Accessible"
	atspiText       = "org.a11y.atspi.Text"
	atspiEditable   = "org.a11y.atspi.EditableText"
	atspiRoot       = "/org/a11y/atspi/accessible/root"
	atspiFocusEvent = "org.a11y.atspi.Event.Object.StateChanged"
)

// AT-SPI represents AtspiStateType values as indexes into a bit set.
const (
	atspiActive        = 1
	atspiDefunct       = 6
	atspiEditableState = 7
	atspiFocused       = 12
	atspiMultiLine     = 17
	atspiSensitive     = 24
	atspiShowing       = 25
	atspiVisible       = 30
)

type linuxDesktop struct {
	mu      sync.Mutex
	session *atspiSession
}

func openDesktop() (desktop, error) {
	d := &linuxDesktop{}
	// Observe focus changes before the local control page opens.
	d.ready()
	return d, nil
}

func (d *linuxDesktop) ready() bool {
	ctx, cancel := context.WithTimeout(context.Background(), time.Second)
	defer cancel()
	return d.accessibility(ctx) != nil
}

func (d *linuxDesktop) supportsSubmit() bool { return false }

func (d *linuxDesktop) Close() error {
	d.mu.Lock()
	defer d.mu.Unlock()
	if d.session != nil {
		return d.session.bus.Close()
	}
	return nil
}

func (d *linuxDesktop) accessibility(ctx context.Context) *atspiSession {
	d.mu.Lock()
	defer d.mu.Unlock()
	if d.session != nil && d.session.bus.Connected() {
		return d.session
	}
	d.session = connectATSPI(ctx)
	return d.session
}

func (d *linuxDesktop) insert(ctx context.Context, draft string, submit bool) result {
	if submit {
		return reject(409, "Linux 接收端支持写入草稿。请在电脑上核对后发送。")
	}
	ctx, cancel := context.WithTimeout(ctx, 4*time.Second)
	defer cancel()
	session := d.accessibility(ctx)
	if session == nil {
		return reject(409, "未连接 Linux 桌面辅助功能。可以从接收端控制页复制草稿。")
	}
	editor, window := session.focusedEditor(ctx)
	if !editor.valid() {
		return reject(409, "请在 Linux 上点击可编辑的正文或聊天输入框，也可以从接收端控制页复制草稿。")
	}
	before, offset, ok := session.snapshot(ctx, editor)
	if !ok {
		return reject(409, "请取消文字选区并确认输入框中的光标位置。")
	}
	current, caret, ok := session.snapshot(ctx, editor)
	if !ok || current != before || caret != offset || !session.hasFocus(ctx, editor, window) {
		return reject(409, "输入框或草稿已变化，请确认光标位置后重试。")
	}
	runes := []rune(before)
	expected := string(runes[:offset]) + draft + string(runes[offset:])
	var inserted bool
	err := session.call(ctx, editor, atspiEditable+".InsertText", &inserted, offset, draft, int32(len(draft)))
	after, readable := session.readText(ctx, editor)
	if err == nil && inserted && readable && after == expected {
		return success()
	}
	if err == nil && !inserted && readable && after == before {
		return reject(409, "当前输入框拒绝写入，可以从接收端控制页复制草稿。")
	}
	return reject(502, "写入结果暂时无法确认，请先核对电脑上的原输入框。")
}

type atspiRef struct {
	Bus  string
	Path dbus.ObjectPath
}

func (r atspiRef) valid() bool {
	return r.Bus != "" && r.Path.IsValid() && r.Path != "/org/a11y/atspi/null"
}

type atspiSession struct {
	bus *dbus.Conn

	focusMu sync.Mutex
	focus   atspiRef
}

func connectATSPI(ctx context.Context) *atspiSession {
	address := os.Getenv("DBUS_SESSION_BUS_ADDRESS")
	if address == "" {
		dir := os.Getenv("XDG_RUNTIME_DIR")
		if dir == "" {
			return nil
		}
		busPath := filepath.Join(dir, "bus")
		if _, err := os.Stat(busPath); err != nil {
			return nil
		}
		address = "unix:path=" + busPath
	}
	desktopBus, err := dbus.Connect(address)
	if err != nil {
		return nil
	}
	defer desktopBus.Close()
	busObject := desktopBus.Object("org.a11y.Bus", "/org/a11y/bus")
	var accessibilityAddress string
	if busObject.CallWithContext(ctx, "org.a11y.Bus.GetAddress", 0).Store(&accessibilityAddress) != nil {
		return nil
	}
	bus, err := dbus.Connect(accessibilityAddress)
	if err != nil {
		return nil
	}
	events := make(chan *dbus.Signal, 32)
	bus.Signal(events)
	if err := bus.AddMatchSignalContext(ctx,
		dbus.WithMatchInterface("org.a11y.atspi.Event.Object"),
		dbus.WithMatchMember("StateChanged"), dbus.WithMatchArg(0, "focused")); err != nil {
		bus.Close()
		return nil
	}
	registry := bus.Object(atspiRegistry, "/org/a11y/atspi/registry")
	if registry.CallWithContext(ctx, atspiRegistry+".RegisterEvent", 0,
		"Object:StateChanged:focused", []string{}, "").Err != nil {
		bus.Close()
		return nil
	}
	session := &atspiSession{bus: bus}
	go session.observeFocus(events)
	return session
}

func (s *atspiSession) observeFocus(events <-chan *dbus.Signal) {
	for {
		select {
		case <-s.bus.Context().Done():
			return
		case sig, open := <-events:
			if !open {
				return
			}
			if sig.Name != atspiFocusEvent || len(sig.Body) < 2 || sig.Body[0] != "focused" {
				continue
			}
			focused, ok := sig.Body[1].(int32)
			if !ok {
				continue
			}
			ref := atspiRef{sig.Sender, sig.Path}
			s.focusMu.Lock()
			if focused != 0 {
				s.focus = ref
			} else if s.focus == ref {
				s.focus = atspiRef{}
			}
			s.focusMu.Unlock()
		}
	}
}

func (s *atspiSession) call(ctx context.Context, ref atspiRef, method string, out any, args ...any) error {
	return s.bus.Object(ref.Bus, ref.Path).CallWithContext(ctx, method, 0, args...).Store(out)
}

func (s *atspiSession) property(ctx context.Context, ref atspiRef, iface, name string, out any) bool {
	var value dbus.Variant
	return s.call(ctx, ref, "org.freedesktop.DBus.Properties.Get", &value, iface, name) == nil &&
		value.Store(out) == nil
}

func (s *atspiSession) children(ctx context.Context, ref atspiRef) []atspiRef {
	var children []atspiRef
	if s.call(ctx, ref, atspiAccessible+".GetChildren", &children) != nil {
		return nil
	}
	return children
}

type atspiState []uint32

func (state atspiState) has(values ...int) bool {
	for _, value := range values {
		if value/32 >= len(state) || state[value/32]&(1<<uint(value%32)) == 0 {
			return false
		}
	}
	return true
}

func (s *atspiSession) state(ctx context.Context, ref atspiRef) atspiState {
	var state []uint32
	if s.call(ctx, ref, atspiAccessible+".GetState", &state) != nil {
		return nil
	}
	return state
}

func (s *atspiSession) hasFocus(ctx context.Context, editor, window atspiRef) bool {
	state := s.state(ctx, editor)
	// GTK 4 reports Sensitive without the older Enabled state.
	return state.has(atspiFocused, atspiEditableState, atspiSensitive, atspiShowing, atspiVisible) &&
		!state.has(atspiDefunct) && s.state(ctx, window).has(atspiActive, atspiShowing, atspiVisible)
}

func (s *atspiSession) focusedEditor(ctx context.Context) (atspiRef, atspiRef) {
	s.focusMu.Lock()
	candidate := s.focus
	s.focusMu.Unlock()
	if candidate.valid() {
		// A focused password field or terminal must not fall back to an older editor.
		if s.state(ctx, candidate).has(atspiFocused) {
			window := s.editorWindow(ctx, candidate)
			if window.valid() && s.hasFocus(ctx, candidate, window) {
				return candidate, window
			}
			return atspiRef{}, atspiRef{}
		}
	}

	// An editor may already have focus before the receiver subscribes to events.
	// In that case inspect only currently active windows and bound the tree walk.
	root := atspiRef{atspiRegistry, atspiRoot}
	var active []atspiRef
	for _, app := range s.children(ctx, root) {
		for _, window := range s.children(ctx, app) {
			if s.state(ctx, window).has(atspiActive, atspiShowing, atspiVisible) {
				active = append(active, window)
			}
		}
	}
	if len(active) != 1 {
		return atspiRef{}, atspiRef{}
	}
	window := active[0]
	queue := s.children(ctx, window)
	for visited := 0; visited < 600 && len(queue) > 0 && ctx.Err() == nil; visited++ {
		editor := queue[0]
		queue = queue[1:]
		state := s.state(ctx, editor)
		if state.has(atspiFocused) {
			if s.editorWindow(ctx, editor) == window && s.hasFocus(ctx, editor, window) {
				return editor, window
			}
			return atspiRef{}, atspiRef{}
		}
		if state.has(atspiShowing, atspiVisible) && len(queue)+visited < 600 {
			queue = append(queue, s.children(ctx, editor)...)
		}
	}
	return atspiRef{}, atspiRef{}
}

func (s *atspiSession) editorWindow(ctx context.Context, editor atspiRef) atspiRef {
	var interfaces []string
	if s.call(ctx, editor, atspiAccessible+".GetInterfaces", &interfaces) != nil ||
		!slices.Contains(interfaces, atspiEditable) || !slices.Contains(interfaces, atspiText) {
		return atspiRef{}
	}
	ref := editor
	for depth := 0; depth < 32 && ref.valid() && ref.Bus == editor.Bus && ctx.Err() == nil; depth++ {
		var role string
		if s.call(ctx, ref, atspiAccessible+".GetRoleName", &role) != nil {
			return atspiRef{}
		}
		if depth == 0 && role != "entry" && role != "text" && role != "text box" {
			return atspiRef{}
		}
		switch role {
		case "password text", "terminal", "dialog", "alert":
			return atspiRef{}
		case "frame", "window":
			return ref
		}
		var name string
		s.property(ctx, ref, atspiAccessible, "Name", &name)
		var attributes map[string]string
		s.call(ctx, ref, atspiAccessible+".GetAttributes", &attributes)
		metadata := strings.ToLower(strings.Join([]string{
			name, attributes["id"], attributes["class"], attributes["type"], attributes["text-input-type"],
		}, " "))
		if containsAny(metadata, "terminal", "xterm", "password", "passcode", "密码", "终端", "address bar", "address and search bar", "location bar", "地址栏") {
			return atspiRef{}
		}
		// GTK 4 can expose both plain and masked entries as "text box".
		// Require a multiline editor or an identified draft field for that role.
		if depth == 0 && role == "text box" && !s.state(ctx, ref).has(atspiMultiLine) &&
			!containsAny(metadata, "chat", "draft", "message", "prompt", "聊天", "草稿", "消息", "提示词", "正文") {
			return atspiRef{}
		}
		var parent atspiRef
		if !s.property(ctx, ref, atspiAccessible, "Parent", &parent) {
			return atspiRef{}
		}
		ref = parent
	}
	return atspiRef{}
}

func (s *atspiSession) readText(ctx context.Context, editor atspiRef) (string, bool) {
	var count int32
	if !s.property(ctx, editor, atspiText, "CharacterCount", &count) || count < 0 || count > 65536 {
		return "", false
	}
	var value string
	err := s.call(ctx, editor, atspiText+".GetText", &value, int32(0), count)
	return value, err == nil && int32(utf8.RuneCountInString(value)) == count
}

func (s *atspiSession) snapshot(ctx context.Context, editor atspiRef) (string, int32, bool) {
	var selections int32
	if s.call(ctx, editor, atspiText+".GetNSelections", &selections) != nil || selections != 0 {
		return "", 0, false
	}
	value, ok := s.readText(ctx, editor)
	var offset int32
	ok = ok && s.property(ctx, editor, atspiText, "CaretOffset", &offset) &&
		offset >= 0 && offset <= int32(utf8.RuneCountInString(value))
	return value, offset, ok
}
