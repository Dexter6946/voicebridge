package main

import (
	"context"
	"path"
	"strings"
	"time"
	"unicode/utf16"
	"unsafe"
)

type nativeAX struct {
	trusted                                 func() bool
	system                                  func() uintptr
	copyAttr                                func(uintptr, uintptr, *uintptr) int32
	setAttr                                 func(uintptr, uintptr, uintptr) int32
	settable                                func(uintptr, uintptr, *uint8) int32
	actionNames                             func(uintptr, *uintptr) int32
	press                                   func(uintptr, uintptr) int32
	pid                                     func(uintptr, *int32) int32
	timeout                                 func(uintptr, float32) int32
	rangeValue                              func(uintptr, int32, *axRange) bool
	newRange                                func(int32, *axRange) uintptr
	elemID, valueID, strID, boolID, arrayID func() uintptr
	typeID                                  func(uintptr) uintptr
	release                                 func(uintptr)
	equal                                   func(uintptr, uintptr) bool
	newString                               func(uintptr, *byte, int64, uint32, bool) uintptr
	stringLen                               func(uintptr) int64
	cString                                 func(uintptr, *byte, int64, uint32) bool
	boolean                                 func(uintptr) bool
	count                                   func(uintptr) int64
	at                                      func(uintptr, int64) uintptr
	pidPath                                 func(int32, *byte, uint32) int32
	listPIDs                                func(uint32, uint32, *int32, int32) int32
	fileURL                                 func(uintptr, *byte, int64, bool) uintptr
	filePath                                func(uintptr, bool, *byte, int64) bool
	bundle                                  func(uintptr, uintptr) uintptr
	bundleID                                func(uintptr) uintptr
	executableURL                           func(uintptr) uintptr
}
type axRange struct{ Location, Length int64 }

func (a *nativeAX) ready() bool { return a.trusted() }

func (a *nativeAX) supportsSubmit() bool { return true }

var desktopAgentBundles = [...]struct{ provider, name string }{
	{"codex", "Codex.app"},
	{"workbuddy", "WorkBuddy.app"},
	{"deepseek", "DeepSeek Harness.app"},
	{"zcode", "ZCode.app"},
	{"claude", "Claude.app"},
	{"cursor", "Cursor.app"}, {"cursor", "Grok Build.app"},
	{"opencode", "OpenCode.app"}, {"opencode", "OpenCode Desktop.app"},
	{"trae", "Trae.app"}, {"trae", "Trae CN.app"},
	{"antigravity", "Antigravity.app"}, {"antigravity", "Antigravity IDE.app"}, {"antigravity", "Google Antigravity.app"},
	{"kimi", "Kimi Code.app"}, {"kimi", "KimiCode.app"}, {"kimi", "Kimi Code Desktop.app"},
	{"qwen", "Qwen Code Desktop.app"}, {"qwen", "Qwen Code.app"},
	{"doubaowork", "DoubaoWork.app"}, {"doubaowork", "Doubao Work.app"}, {"doubaowork", "豆包工作.app"},
}

func desktopAgentBundle(executable string) (provider, bundle string) {
	if !path.IsAbs(executable) {
		return "", ""
	}
	macOS := path.Dir(executable)
	contents := path.Dir(macOS)
	if path.Base(macOS) != "MacOS" || path.Base(contents) != "Contents" {
		return "", ""
	}
	bundle = path.Dir(contents)
	for _, app := range desktopAgentBundles {
		if strings.EqualFold(path.Base(bundle), app.name) {
			return app.provider, bundle
		}
	}
	return "", ""
}

// Each delivery owns the CF objects it creates or copies. Array members, bundle
// identifiers and other Get-rule references are borrowed from those objects.
type axSession struct {
	*nativeAX
	refs                          []uintptr
	keys                          map[string]uintptr
	systemElement, editor, window uintptr
	pidNumber                     int32
	provider                      string
	codeMode                      uintptr
	ctx                           context.Context
}

func (s *axSession) own(v uintptr) uintptr {
	if v != 0 {
		s.refs = append(s.refs, v)
	}
	return v
}
func (s *axSession) close() {
	for i := len(s.refs) - 1; i >= 0; i-- {
		s.release(s.refs[i])
	}
}
func (s *axSession) str(v string) uintptr {
	b := []byte(v)
	return s.own(s.newString(0, unsafe.SliceData(b), int64(len(b)), 0x08000100, false))
}
func (s *axSession) key(k string) uintptr {
	if v := s.keys[k]; v != 0 {
		return v
	}
	v := s.str(k)
	s.keys[k] = v
	return v
}
func (s *axSession) val(e uintptr, k string) uintptr {
	if e == 0 || s.ctx.Err() != nil {
		return 0
	}
	var v uintptr
	if s.copyAttr(e, s.key(k), &v) != 0 {
		return 0
	}
	return s.own(v)
}
func (s *axSession) text(v uintptr) (string, bool) {
	if v == 0 || s.typeID(v) != s.strID() {
		return "", false
	}
	n := s.stringLen(v)
	if n < 0 || n > 512000 {
		return "", false
	}
	b := make([]byte, n*4+1)
	if !s.cString(v, &b[0], int64(len(b)), 0x08000100) {
		return "", false
	}
	t, _, _ := strings.Cut(string(b), "\x00")
	return t, len(utf16.Encode([]rune(t))) == int(n)
}
func (s *axSession) attr(e uintptr, k string) string { v, _ := s.text(s.val(e, k)); return v }
func (s *axSession) yes(e uintptr, k string) bool {
	v := s.val(e, k)
	return v != 0 && s.typeID(v) == s.boolID() && s.boolean(v)
}
func (s *axSession) canSet(e uintptr, k string) bool {
	var ok uint8
	return s.settable(e, s.key(k), &ok) == 0 && ok != 0
}
func (s *axSession) array(v uintptr, limit int64) ([]uintptr, bool) {
	if v == 0 || s.typeID(v) != s.arrayID() {
		return nil, false
	}
	n := s.count(v)
	if n < 0 || n > limit {
		return nil, false
	}
	rs := make([]uintptr, 0, n)
	for i := int64(0); i < n; i++ {
		rs = append(rs, s.at(v, i))
	}
	return rs, true
}
func (s *axSession) metadata(e uintptr) string {
	parts := []string{s.attr(e, "AXIdentifier"), s.attr(e, "AXDOMIdentifier"), s.attr(e, "AXTitle"), s.attr(e, "AXDescription"), s.attr(e, "AXPlaceholderValue")}
	classes, _ := s.array(s.val(e, "AXDOMClassList"), 96)
	for _, c := range classes {
		v, _ := s.text(c)
		parts = append(parts, v)
	}
	return strings.ToLower(strings.Join(parts, " "))
}
func (s *axSession) appID() string {
	var buf [4096]byte
	n := s.pidPath(s.pidNumber, &buf[0], uint32(len(buf)))
	if n <= 0 || int(n) > len(buf) {
		return ""
	}
	exePath := strings.TrimRight(string(buf[:n]), "\x00")
	dir := path.Dir(path.Dir(path.Dir(exePath)))
	if s.provider != "" {
		name, root := desktopAgentBundle(exePath)
		owner, ok := any(s.nativeAX).(interface{ isMainBundleExecutable(string, string) bool })
		if !ok || name != s.provider || root != dir || !owner.isMainBundleExecutable(dir, exePath) {
			return ""
		}
	}
	if !strings.HasSuffix(strings.ToLower(dir), ".app") {
		return ""
	}
	b := []byte(dir)
	url := s.own(s.fileURL(0, unsafe.SliceData(b), int64(len(b)), true))
	if url == 0 {
		return ""
	}
	bundle := s.own(s.bundle(0, url))
	if bundle == 0 {
		return ""
	}
	id, _ := s.text(s.bundleID(bundle))
	return strings.ToLower(id)
}
func (s *axSession) sameFocus() bool {
	if s.provider == "claude" && !s.activeCodeMode(s.codeMode) {
		return false
	}
	e := s.val(s.systemElement, "AXFocusedUIElement")
	app := s.val(s.systemElement, "AXFocusedApplication")
	w := s.val(app, "AXFocusedWindow")
	var pid int32
	return s.ctx.Err() == nil && e != 0 && w != 0 && s.pid(e, &pid) == 0 && pid == s.pidNumber && s.equal(e, s.editor) && s.equal(w, s.window)
}

func (s *axSession) belongsTo(element, container uintptr) bool {
	for depth := 0; element != 0 && depth < 16; depth++ {
		if s.equal(element, container) {
			return true
		}
		role := s.attr(element, "AXRole")
		if role == "AXWindow" || role == "AXWebArea" {
			return false
		}
		element = s.val(element, "AXParent")
	}
	return false
}
func containsAny(text string, words ...string) bool {
	for _, w := range words {
		if strings.Contains(text, w) {
			return true
		}
	}
	return false
}
func recognizedContainer(m string) bool {
	return containsAny(m, "composerlayoutbody-", "group/composer", "chat-input-container", "chat-composer", "chat composer", "chat-input-part", "interactive-input-part")
}
func desktopComposerGroup(m string) bool {
	return recognizedContainer(m) || containsAny(m, "composer-container", "composer-input", "composer-bar", "agent-composer",
		"chat-input-box", "chat-input-wrapper", "message-composer", "message-input-container", "code-mode-composer", "prompt-input-container", "聊天输入框")
}

func (s *axSession) activeCodeMode(el uintptr) bool {
	if el == 0 || s.yes(el, "AXHidden") {
		return false
	}
	switch s.attr(el, "AXRole") {
	case "AXRadioButton", "AXTab", "AXButton":
	default:
		return false
	}
	name := s.attr(el, "AXTitle")
	if name == "" {
		name = s.attr(el, "AXDescription")
	}
	switch strings.ToLower(strings.TrimSpace(name)) {
	case "code", "claude code", "代码", "编程":
		return s.yes(el, "AXSelected") || s.yes(el, "AXValue") || s.attr(el, "AXValue") == "1"
	}
	return false
}

func (s *axSession) selectedCodeMode() uintptr {
	todo := []uintptr{s.window}
	for visited := 0; len(todo) > 0 && visited < 260 && s.ctx.Err() == nil; visited++ {
		el := todo[0]
		todo = todo[1:]
		if s.activeCodeMode(el) {
			return el
		}
		switch s.attr(el, "AXRole") {
		case "AXTextArea", "AXTextField", "AXStaticText":
			continue
		}
		if children, ok := s.array(s.val(el, "AXChildren"), 128); ok {
			todo = append(todo, children...)
		}
	}
	return 0
}
func supportedEditor(id string) bool {
	switch id {
	case "com.openai.codex", "com.openai.chat", "com.microsoft.vscode", "com.microsoft.vscodeinsiders", "com.todesktop.230313mzl4w4u92", "com.google.chrome", "com.microsoft.edgemac", "com.apple.safari", "org.mozilla.firefox", "com.brave.browser", "com.apple.textedit":
		return true
	}
	return false
}
func (s *axSession) inspect(submit bool) (uintptr, result) {
	s.systemElement = s.own(s.system())
	if s.systemElement == 0 {
		return 0, reject(409, "无法读取 Mac 前台窗口。")
	}
	s.timeout(s.systemElement, 1)
	s.editor = s.val(s.systemElement, "AXFocusedUIElement")
	app := s.val(s.systemElement, "AXFocusedApplication")
	s.window = s.val(app, "AXFocusedWindow")
	if s.editor == 0 || s.window == 0 || s.pid(s.editor, &s.pidNumber) != 0 {
		return 0, reject(409, "请在 Mac 上点击 Agent 的可编辑输入框。")
	}
	role := s.attr(s.editor, "AXRole")
	if (role != "AXTextArea" && role != "AXTextField") || !s.yes(s.editor, "AXEnabled") || strings.Contains(s.attr(s.editor, "AXSubrole"), "Secure") {
		return 0, reject(409, "请在 Mac 上点击可编辑的 Agent 输入框。")
	}
	id := s.appID()
	if id == "" || (s.provider == "" && !supportedEditor(id)) {
		return 0, reject(409, "请切换到受支持的 Agent 聊天输入框。")
	}
	editorMeta := s.metadata(s.editor)
	if s.provider != "" && containsAny(editorMeta, "search", "find-widget", "filename", "搜索", "查找") {
		return 0, reject(409, "请在 Mac 上点击所选应用的聊天输入框。")
	}
	if s.provider == "claude" {
		s.codeMode = s.selectedCodeMode()
		if s.codeMode == 0 {
			return 0, reject(409, "请在 Claude 桌面版选中 Code 页面并点击聊天输入框。")
		}
	}
	chat := containsAny(editorMeta, "chat input", "chat-input", "chat message", "message chatgpt", "prompt-textarea", "chatinput", "跟进", "和 codex 一起", "给 chatgpt", "聊天输入")
	if id == "com.openai.codex" {
		chat = chat || containsAny(editorMeta, "pm-editor", "prosemirror")
	}
	if id == "com.apple.textedit" && role != "AXTextArea" {
		return 0, reject(409, "请点击文本编辑文稿的正文区域。")
	}
	var container uintptr
	for el, depth := s.editor, 0; el != 0 && depth < 16; depth++ {
		m := s.metadata(el)
		if containsAny(m, "terminal", "xterm", "终端") {
			return 0, reject(409, "请先离开终端，点击 Agent 聊天框。")
		}
		role := s.attr(el, "AXRole")
		if role == "AXSheet" || role == "AXDialog" {
			return 0, reject(409, "请关闭对话框，点击编辑区。")
		}
		if role == "AXWindow" || role == "AXWebArea" {
			break
		}
		if s.provider != "" && container == 0 && depth > 0 && (desktopComposerGroup(m) ||
			(depth <= 6 && (chat || containsAny(editorMeta, "ask anything", "ask cursor", "aislash-editor-input", "message claude", "ask a follow-up", "输入消息", "输入问题", "描述你的需求")))) {
			if s.findSendButton(el, true) != 0 {
				container = el
			}
		} else if s.provider == "" && el != s.editor && container == 0 && recognizedContainer(m) {
			container = el
		}
		el = s.val(el, "AXParent")
	}
	if !(id == "com.apple.textedit" && !submit) && !chat && container == 0 {
		return 0, reject(409, "未能确认这是 Agent 聊天输入框。")
	}
	if submit && (container == 0 || !(s.provider != "" || id == "com.openai.codex" || id == "com.microsoft.vscode" || id == "com.microsoft.vscodeinsiders")) {
		return 0, reject(409, "此输入框未提供可确认的发送区域，请选择只写入草稿。")
	}
	return container, result{}
}
func (s *axSession) readRange() (axRange, bool) {
	v := s.val(s.editor, "AXSelectedTextRange")
	var r axRange
	ok := v != 0 && s.typeID(v) == s.valueID() && s.rangeValue(v, 4, &r)
	return r, ok
}
func (s *axSession) sendButton(container uintptr) uintptr {
	return s.findSendButton(container, false)
}
func (s *axSession) findSendButton(container uintptr, allowDisabled bool) uintptr {
	todo := []uintptr{container}
	var found uintptr
	var visited int
	for len(todo) > 0 && s.ctx.Err() == nil {
		el := todo[0]
		todo = todo[1:]
		visited++
		if visited > 120 {
			return 0
		}
		role := s.attr(el, "AXRole")
		if role == "AXButton" {
			name := s.attr(el, "AXTitle")
			if name == "" {
				name = s.attr(el, "AXDescription")
			}
			if sendName(name) && (allowDisabled || s.yes(el, "AXEnabled")) && !s.yes(el, "AXHidden") {
				var actions uintptr
				if s.actionNames(el, &actions) == 0 {
					names, _ := s.array(s.own(actions), 32)
					for _, a := range names {
						v, _ := s.text(a)
						if v == "AXPress" {
							if found != 0 {
								return 0
							}
							found = el
						}
					}
				}
			}
			continue
		}
		if role == "AXWindow" || role == "AXWebArea" {
			return 0
		}
		if (role == "AXTextArea" || role == "AXTextField") && !s.equal(el, s.editor) {
			return 0
		}
		if role == "AXTextArea" || role == "AXTextField" {
			continue
		}
		children := s.val(el, "AXChildren")
		if children != 0 {
			nodes, ok := s.array(children, 120)
			if !ok {
				return 0
			}
			todo = append(todo, nodes...)
		}
	}
	return found
}
func sendName(name string) bool {
	name = strings.ToLower(strings.TrimSpace(name))
	if i := strings.IndexAny(name, "([（【"); i >= 0 {
		name = strings.TrimSpace(name[:i])
	}
	switch name {
	case "send", "send message", "send prompt", "submit", "submit prompt", "发送", "发送消息", "发送提示词", "提交", "提交提示词":
		return true
	}
	return false
}
func (a *nativeAX) insert(ctx context.Context, prompt string, submit bool) result {
	return a.insertAgent(ctx, prompt, submit, "")
}

func (a *nativeAX) insertAgent(ctx context.Context, prompt string, submit bool, provider string) result {
	if !a.ready() {
		return reject(409, "请在 Mac 的“隐私与安全性 → 辅助功能”中允许 Vibe 声桥。")
	}
	ctx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	s := &axSession{nativeAX: a, keys: map[string]uintptr{}, ctx: ctx, provider: provider}
	defer s.close()
	container, err := s.inspect(submit)
	if err.status != 0 {
		return err
	}
	before, ok := s.text(s.val(s.editor, "AXValue"))
	if !ok {
		return reject(409, "无法读取当前输入框。")
	}
	if submit && before != "" {
		return reject(409, "Mac 聊天框已有草稿，请先处理后再提交。")
	}
	r, ok := s.readRange()
	old := utf16.Encode([]rune(before))
	if !ok || r.Location < 0 || r.Length < 0 || r.Location > int64(len(old)) || r.Length > int64(len(old))-r.Location {
		return reject(409, "无法确认当前光标位置。")
	}
	start, end := int(r.Location), int(r.Location+r.Length)
	validBoundary := func(i int) bool { return i == 0 || i == len(old) || old[i] < 0xdc00 || old[i] > 0xdfff }
	if !validBoundary(start) || !validBoundary(end) {
		return reject(409, "光标位置无效。")
	}
	expected := string(utf16.Decode(old[:start])) + prompt + string(utf16.Decode(old[end:]))
	key, value := "AXSelectedText", prompt
	if !s.canSet(s.editor, key) {
		if !s.canSet(s.editor, "AXValue") || !s.canSet(s.editor, "AXSelectedTextRange") {
			return reject(409, "此编辑器未开放文本写入，请切换输入框。")
		}
		key, value = "AXValue", expected
	}
	latest, readable := s.text(s.val(s.editor, "AXValue"))
	selection, valid := s.readRange()
	if !readable || latest != before || !valid || selection != r || !s.sameFocus() {
		return reject(409, "焦点或草稿已改变，请重新确认。")
	}
	uncertain := reject(502, "Mac 可能已写入，请先检查聊天框。")
	if s.setAttr(s.editor, s.key(key), s.str(value)) != 0 {
		return uncertain
	}
	contentOK := func() bool { v, ok := s.text(s.val(s.editor, "AXValue")); return ok && v == expected }
	if !contentOK() {
		time.Sleep(70 * time.Millisecond)
		if !contentOK() {
			return uncertain
		}
	}
	if key == "AXValue" && s.sameFocus() {
		caret := axRange{Location: r.Location + int64(len(utf16.Encode([]rune(prompt))))}
		c := s.own(s.newRange(4, &caret))
		if c == 0 || s.setAttr(s.editor, s.key("AXSelectedTextRange"), c) != 0 {
			return uncertain
		}
	}
	if !submit {
		return success()
	}
	for i := 0; i < 5 && s.ctx.Err() == nil; i++ {
		if !s.sameFocus() || !contentOK() {
			return uncertain
		}
		b := s.sendButton(container)
		if b != 0 && s.belongsTo(s.editor, container) && s.belongsTo(b, container) && s.yes(b, "AXEnabled") && !s.yes(b, "AXHidden") && contentOK() && s.sameFocus() {
			if s.press(b, s.key("AXPress")) != 0 {
				return uncertain
			}
			if provider != "" {
				for retry := 0; retry < 18 && s.ctx.Err() == nil; retry++ {
					if value, ok := s.text(s.val(s.editor, "AXValue")); ok && strings.Trim(value, "\r\n") == "" {
						a := success()
						a.body.Submitted = true
						return a
					}
					time.Sleep(70 * time.Millisecond)
				}
				return reject(502, "Mac 已点击发送，未确认草稿清空，请检查原聊天。")
			}
			a := success()
			a.body.Submitted = true
			return a
		}
		time.Sleep(80 * time.Millisecond)
	}
	return reject(502, "文字已写入，未能确认发送按钮，请在 Mac 上检查草稿。")
}
