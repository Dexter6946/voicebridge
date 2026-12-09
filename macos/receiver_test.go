package main

import (
	"context"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync"
	"testing"
	"time"

	"voicebridge/agents"
)

type testDesktop struct {
	calls             int
	value             string
	uncertain, refuse bool
	agents            []string
}

func (d *testDesktop) ready() bool             { return !d.refuse }
func (d *testDesktop) supportsSubmit() bool    { return true }
func (d *testDesktop) runningAgents() []string { return d.agents }
func (d *testDesktop) insert(_ context.Context, v string, submit bool) result {
	d.calls++
	d.value = v
	if d.uncertain {
		return reject(502, "需核对")
	}
	if d.refuse {
		return reject(409, "未授权")
	}
	a := success()
	a.body.Submitted = submit
	return a
}
func testReceiver(t *testing.T, d *testDesktop) *receiver {
	t.Helper()
	s, err := newReceiver(d)
	if err != nil {
		t.Fatal(err)
	}
	s.code = "000042"
	return s
}
func request(t *testing.T, s http.Handler, method, path, code, data string) *httptest.ResponseRecorder {
	t.Helper()
	r := httptest.NewRequest(method, path, strings.NewReader(data))
	r.Header.Set("Content-Type", "application/json")
	r.Header.Set("Authorization", "Bearer "+code)
	w := httptest.NewRecorder()
	s.ServeHTTP(w, r)
	return w
}

const testID = "9f70f537-dfec-43bb-82c4-f88cd4df0ab4"

func TestTaskRoutesUsePairingAndNeverInsertIntoFocusedApp(t *testing.T) {
	d := &testDesktop{}
	s := testReceiver(t, d)
	s.agents = agents.New()
	t.Cleanup(s.agents.Close)
	if got := request(t, s, "GET", "/v1/tasks?provider=codex", "123456", "").Code; got != 401 {
		t.Fatalf("unauthenticated task list returned %d", got)
	}
	for _, path := range []string{agents.MessagePath, agents.NewChatPath} {
		if got := request(t, s, "POST", path, "123456", body("invalid target")).Code; got != 401 {
			t.Fatalf("unauthenticated task path %q returned %d", path, got)
		}
		if got := request(t, s, "POST", path, s.code, body("invalid target")).Code; got != 400 || d.calls != 0 {
			t.Fatalf("invalid target on %q returned %d, focused app calls = %d", path, got, d.calls)
		}
	}
	w := request(t, s, "GET", "/v1/status", s.code, "")
	if !strings.Contains(w.Body.String(), `"supportsTasks":true`) {
		t.Fatal("missing task capability")
	}
	if got := request(t, s, "GET", "/v1/tasks?provider=unknown", s.code, "").Code; got != 404 {
		t.Fatalf("task list route = %d", got)
	}
}

func TestTaskDirectoryRequiresRunningDesktopAgent(t *testing.T) {
	d := &testDesktop{}
	s := testReceiver(t, d)
	if w := request(t, s, "GET", "/v1/status", s.code, ""); strings.Contains(w.Body.String(), "runningAgents") {
		t.Fatalf("status without tasks exposed desktop presence: %s", w.Body)
	}
	s.agents = agents.NewWithDesktopPresence(s.agentIsRunning)
	t.Cleanup(s.agents.Close)
	if w := request(t, s, "GET", "/v1/status", "123456", ""); w.Code != 401 ||
		strings.Contains(w.Body.String(), "runningAgents") {
		t.Fatalf("unauthenticated status exposed desktop presence: %d %s", w.Code, w.Body)
	}
	if w := request(t, s, "GET", "/v1/status", s.code, ""); !strings.Contains(w.Body.String(), `"runningAgents":[]`) {
		t.Fatalf("status missing empty presence array: %s", w.Body)
	}
	d.agents = []string{"codex", "zcode"}
	if w := request(t, s, "GET", "/v1/status", s.code, ""); !strings.Contains(w.Body.String(), `"runningAgents":["codex","zcode"]`) {
		t.Fatalf("status missing current desktop apps: %s", w.Body)
	}
	w := request(t, s, "GET", "/v1/tasks?provider=workbuddy&project=p&cursor=c&selected=workbuddy%3Aa", s.code, "")
	if w.Code != 200 {
		t.Fatalf("paused directory status = %d", w.Code)
	}
	var paused map[string]any
	if err := json.Unmarshal(w.Body.Bytes(), &paused); err != nil {
		t.Fatal(err)
	}
	for _, name := range []string{"tasks", "projects"} {
		if rows, ok := paused[name].([]any); !ok || len(rows) != 0 {
			t.Fatalf("paused %s were not an empty array: %s", name, w.Body)
		}
	}
	if paused["ok"] != true || paused["agentRunning"] != false || paused["canCreateChat"] != false ||
		paused["unavailableTaskId"] != nil || paused["selectedTaskStatus"] != nil {
		t.Fatalf("paused directory response lost the selected chat distinction: %s", w.Body)
	}
	for path, want := range map[string]int{
		"/v1/tasks?provider=workbuddy&provider=workbuddy": 400,
		"/v1/tasks?provider=workbuddy&selected=codex%3Aa": 400,
		"/v1/tasks?provider=unknown":                      404,
		"/v1/tasks?checkDeleted=a&provider=workbuddy":     400,
	} {
		if w := request(t, s, "GET", path, s.code, ""); w.Code != want {
			t.Errorf("invalid request %q returned %d, want %d", path, w.Code, want)
		}
	}
}

func TestDesktopAgentBundleExcludesCLIAndHelpers(t *testing.T) {
	for executable, want := range map[string]string{
		"/Applications/Codex.app/Contents/MacOS/Codex":                                             "codex",
		"/Applications/DeepSeek Harness.app/Contents/MacOS/electron":                               "deepseek",
		"/Users/me/Applications/WorkBuddy.app/Contents/MacOS/WorkBuddy-app":                        "workbuddy",
		"/private/var/translocated/ZCode.app/Contents/MacOS/ZCode":                                 "zcode",
		"/Applications/WorkBuddy.app/Contents/Resources/bin/workbuddy":                             "",
		"/Applications/Codex.app/Contents/Frameworks/Codex Helper.app/Contents/MacOS/Codex Helper": "",
		"/opt/homebrew/bin/codex":                                                                  "",
		"relative/Codex.app/Contents/MacOS/Codex":                                                  "",
	} {
		if got, _ := desktopAgentBundle(executable); got != want {
			t.Errorf("provider for %q = %q, want %q", executable, got, want)
		}
	}
}

func body(text string) string {
	b, _ := json.Marshal(map[string]string{"id": testID, "text": text})
	return string(b)
}
func TestProtocol(t *testing.T) {
	d := &testDesktop{}
	s := testReceiver(t, d)
	valid := s.code
	w := request(t, s, "GET", "/v1/status", valid, "")
	if w.Code != 200 || !strings.Contains(w.Body.String(), `"supportsTranscription":false`) || !strings.Contains(w.Body.String(), `"supportsSubmit":true`) {
		t.Fatalf("unexpected status %d", w.Code)
	}
	if w = request(t, s, "POST", "/v1/transcribe", valid, "pcm"); w.Code != 422 {
		t.Fatal(w.Code)
	}
	var wg sync.WaitGroup
	for i := 0; i < 4; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			w := request(t, s, "POST", "/v1/dictation/submit", valid, body("第一行\r\n第二行\t😀"))
			if w.Code != 200 || !strings.Contains(w.Body.String(), `"submitted":true`) {
				t.Errorf("submit status %d", w.Code)
			}
		}()
	}
	wg.Wait()
	if d.calls != 1 || d.value != "第一行 第二行 😀" {
		t.Fatal("duplicate or wrong draft")
	}
	if request(t, s, "POST", "/v1/dictation", valid, body(d.value)).Code != 409 {
		t.Fatal("receipt conflict")
	}
	for _, text := range []string{"\r\n\t", "hello\x00", "word\x1b"} {
		if request(t, s, "POST", "/v1/dictation", valid, body(text)).Code != 400 {
			t.Fatal("control accepted")
		}
	}
	if request(t, s, "POST", "/v1/dictation", valid, body(strings.Repeat("😀", 4001))).Code != 413 {
		t.Fatal("UTF16 size limit")
	}
	if validEscapedUnicode([]byte(`"\ud800"`)) || validEscapedUnicode([]byte(`"\udc00"`)) ||
		!validEscapedUnicode([]byte(`"\ud83d\ude00"`)) || !validEscapedUnicode([]byte(`"\\ud800"`)) {
		t.Fatal("escaped Unicode")
	}
	if request(t, s, "GET", "/", valid, "").Code != 404 {
		t.Fatal("control page served on public listener")
	}
}
func TestUncertainAndRetry(t *testing.T) {
	d := &testDesktop{refuse: true}
	s := testReceiver(t, d)
	if request(t, s, "POST", "/v1/dictation", s.code, body("example")).Code != 409 || s.review != "example" {
		t.Fatal("refusal not recoverable")
	}
	d.refuse = false
	d.uncertain = true
	for i := 0; i < 2; i++ {
		if request(t, s, "POST", "/v1/dictation", s.code, body("example")).Code != 502 {
			t.Fatal("lost uncertainty")
		}
	}
	if d.calls != 2 {
		t.Fatal("uncertain replay reattempted")
	}
}
func TestThrottle(t *testing.T) {
	s := testReceiver(t, &testDesktop{})
	s.authenticate("Bearer "+s.code, "paired")
	var wg sync.WaitGroup
	statuses := make(chan int, 20)
	for i := 0; i < 20; i++ {
		wg.Add(1)
		go func(i int) {
			defer wg.Done()
			r, _ := s.authenticate("Bearer 000041", fmt.Sprint(i))
			statuses <- r.status
		}(i)
	}
	wg.Wait()
	close(statuses)
	checks := 0
	for code := range statuses {
		if code == 401 {
			checks++
		} else if code != 429 {
			t.Fatal(code)
		}
	}
	if checks != 5 {
		t.Fatalf("checked %d", checks)
	}
	if r, delay := s.authenticate("Bearer "+s.code, "new"); r.status != 429 || delay < 1 {
		t.Fatal("correct guess bypassed cooldown")
	}
	if r, _ := s.authenticate("Bearer "+s.code, "paired"); r.status != 200 {
		t.Fatal("known source interrupted")
	}
	s.mu.Lock()
	for i := range s.failed {
		s.failed[i] = time.Now().Add(-time.Minute)
	}
	s.mu.Unlock()
	if r, _ := s.authenticate("Bearer "+s.code, "new"); r.status != 200 {
		t.Fatal("cooldown did not expire")
	}
}
func TestPanelBoundaries(t *testing.T) {
	s := testReceiver(t, &testDesktop{refuse: true})
	p := panel{s: s, address: "127.0.0.1:43820", csrf: "local-only", port: 43821, stop: func() {}}
	for _, pair := range [][2]string{{"wrong.test:43820", "127.0.0.1:3456"}, {"127.0.0.1:43820", "192.168.1.4:3456"}} {
		r := httptest.NewRequest("GET", "/", nil)
		r.Host = pair[0]
		r.RemoteAddr = pair[1]
		w := httptest.NewRecorder()
		p.ServeHTTP(w, r)
		if w.Code != 403 || strings.Contains(w.Body.String(), s.code) {
			t.Fatal("control exposed")
		}
	}
	s.review = "<script>private</script>"
	s.reviewAt = time.Now()
	r := httptest.NewRequest("GET", "/", nil)
	r.Host = p.address
	r.RemoteAddr = "127.0.0.1:3456"
	w := httptest.NewRecorder()
	p.ServeHTTP(w, r)
	if w.Code != 200 || !strings.Contains(w.Body.String(), s.code) || strings.Contains(w.Body.String(), s.review) || !strings.Contains(w.Body.String(), "&lt;script&gt;") {
		t.Fatal("local review and escaping")
	}
	platform := "Mac"
	if linuxHost {
		platform = "Linux"
	}
	if version == "" || !strings.Contains(w.Body.String(), platform+" 接收端 · v"+version) {
		t.Fatalf("control panel is missing the %s receiver version %q", platform, version)
	}
	for _, token := range []string{"wrong", p.csrf} {
		r = httptest.NewRequest("POST", "/clear", strings.NewReader(url.Values{"csrf": {token}}.Encode()))
		r.Host = p.address
		r.RemoteAddr = "127.0.0.1:3456"
		r.Header.Set("Content-Type", "application/x-www-form-urlencoded")
		if token == p.csrf {
			r.Header.Set("Origin", "https://foreign.example")
		}
		w = httptest.NewRecorder()
		p.ServeHTTP(w, r)
		if w.Code != 403 || s.review == "" {
			t.Fatal("foreign write")
		}
	}
}

func TestPairedPhonePresence(t *testing.T) {
	s := testReceiver(t, &testDesktop{})
	s.setStatus("已写入草稿")
	local := &net.TCPAddr{IP: net.ParseIP("192.0.2.10"), Port: 43821}
	const phone = "192.0.2.20:1234"
	status := func(remote, path, code, data string) int {
		r := httptest.NewRequest(http.MethodGet, path, strings.NewReader(data))
		r = r.WithContext(context.WithValue(r.Context(), http.LocalAddrContextKey, local))
		r.RemoteAddr = remote
		r.Header.Set("Authorization", "Bearer "+code)
		w := httptest.NewRecorder()
		s.ServeHTTP(w, r)
		return w.Code
	}
	for _, host := range []string{"127.0.0.1:1234", "[::ffff:127.0.0.1]:1234", "192.0.2.10:1234"} {
		if status(host, "/v1/status", s.code, "") != 200 || s.phoneConnected(time.Now()) {
			t.Fatalf("local health check %s marked the phone connected", host)
		}
	}
	if status(phone, "/v1/status", "000041", "") != 401 ||
		status(phone, "/v1/status", s.code, "body") != 400 ||
		status(phone, "/missing", s.code, "") != 404 || s.phoneConnected(time.Now()) {
		t.Fatal("unauthenticated or unsuccessful requests marked the phone connected")
	}
	if status(phone, "/v1/status", s.code, "") != 200 || !s.phoneConnected(time.Now()) || s.lastStatus != "已写入草稿" {
		t.Fatal("paired heartbeat should connect without replacing receiver activity")
	}
	firstSeen := s.phoneSeenAt
	if !s.phoneConnected(firstSeen.Add(phonePresenceTimeout-time.Nanosecond)) ||
		s.phoneConnected(firstSeen.Add(phonePresenceTimeout)) {
		t.Fatal("phone presence does not expire at the heartbeat timeout")
	}
	if status("192.0.2.10:1234", "/v1/status", s.code, "") != 200 ||
		status(phone, "/v1/status", "000041", "") != 401 || s.phoneSeenAt != firstSeen {
		t.Fatal("local or rejected request extended the phone presence")
	}
	s.phoneSeenAt = firstSeen.Add(-phonePresenceTimeout)
	if status(phone, "/v1/status", s.code, "") != 200 || !s.phoneConnected(time.Now()) {
		t.Fatal("successful heartbeat did not restore the connected state")
	}
}

func TestControlPagePhoneState(t *testing.T) {
	s := testReceiver(t, &testDesktop{})
	p := panel{s: s, address: "127.0.0.1:43820", csrf: "local-only", port: 43821}
	serve := func(path, host, remote string) *httptest.ResponseRecorder {
		r := httptest.NewRequest(http.MethodGet, path, nil)
		r.Host, r.RemoteAddr = host, remote
		w := httptest.NewRecorder()
		p.ServeHTTP(w, r)
		return w
	}
	if serve("/connection", p.address, "192.0.2.4:1234").Code != 403 ||
		serve("/connection", "wrong.test:43820", "127.0.0.1:1234").Code != 403 ||
		request(t, s, http.MethodGet, "/connection", s.code, "").Code != 404 {
		t.Fatal("control connection status exposed outside the local control origin")
	}
	if w := serve("/", p.address, "127.0.0.1:1234"); !strings.Contains(w.Body.String(), "手机未连接") ||
		!strings.Contains(w.Header().Get("Content-Security-Policy"), "connect-src 'self'") {
		t.Fatal("control page should start offline and allow same-origin polling")
	}
	s.phoneSeenAt = time.Now()
	if w := serve("/connection", p.address, "127.0.0.1:1234"); w.Code != 200 ||
		w.Body.String() != `{"connected":true}` || w.Header().Get("Cache-Control") != "no-store" {
		t.Fatalf("unexpected local connection status: %d %s", w.Code, w.Body)
	}
	if w := serve("/", p.address, "127.0.0.1:1234"); !strings.Contains(w.Body.String(), `class="phone-connected">手机已连接`) {
		t.Fatal("control page does not render the connected badge")
	}
	s.phoneSeenAt = time.Now().Add(-phonePresenceTimeout)
	if w := serve("/connection", p.address, "127.0.0.1:1234"); w.Body.String() != `{"connected":false}` {
		t.Fatal("control status remained connected after expiration")
	}
}
