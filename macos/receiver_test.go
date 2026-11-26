package main

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync"
	"testing"
	"time"
)

type testDesktop struct {
	calls             int
	value             string
	uncertain, refuse bool
}

func (d *testDesktop) ready() bool { return !d.refuse }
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
