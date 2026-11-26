package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/json"
	"fmt"
	"io"
	"math/big"
	"mime"
	"net"
	"net/http"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf16"
	"unicode/utf8"
)

type reply struct {
	OK                    bool   `json:"ok"`
	Error                 string `json:"error,omitempty"`
	SupportsSubmit        *bool  `json:"supportsSubmit,omitempty"`
	SupportsTranscription *bool  `json:"supportsTranscription,omitempty"`
	Submitted             bool   `json:"submitted,omitempty"`
}

type result struct {
	status int
	body   reply
}

func reject(status int, message string) result { return result{status, reply{Error: message}} }
func success() result                          { return result{200, reply{OK: true}} }

type desktop interface {
	ready() bool
	insert(context.Context, string, bool) result
}
type receipt struct {
	hash   [32]byte
	submit bool
	answer result
}
type receiver struct {
	code                string
	target              desktop
	gate                chan struct{}
	receipts            map[string]receipt
	mu                  sync.Mutex
	known               map[string]time.Time
	failed, knownFailed []time.Time
	lastStatus          string
	review              string
	reviewAt            time.Time
	reviewTimer         *time.Timer
}

func newReceiver(target desktop) (*receiver, error) {
	n, err := rand.Int(rand.Reader, big.NewInt(1000000))
	if err != nil {
		return nil, err
	}
	return &receiver{code: fmt.Sprintf("%06d", n), target: target, gate: make(chan struct{}, 1), receipts: make(map[string]receipt), known: make(map[string]time.Time), lastStatus: "等待手机连接"}, nil
}
func (s *receiver) setStatus(value string) { s.mu.Lock(); defer s.mu.Unlock(); s.lastStatus = value }

var bearer = regexp.MustCompile("^Bearer [0-9]{6}$")
var uuid = regexp.MustCompile("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")

func recent(values []time.Time, now time.Time) []time.Time {
	for len(values) > 0 && now.Sub(values[0]) >= time.Minute {
		values = values[1:]
	}
	return values
}
func countFailure(values []time.Time, now time.Time) []time.Time {
	if len(values) >= 5 {
		values = values[1:]
	}
	return append(values, now)
}
func (s *receiver) authenticate(value, ip string) (result, int) {
	wrong := reject(401, "配对码无效，请输入 Mac 当前显示的 6 位数字。")
	if !bearer.MatchString(value) {
		return wrong, 0
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	for key, seen := range s.known {
		if now.Sub(seen) >= 30*time.Minute {
			delete(s.known, key)
		}
	}
	_, known := s.known[ip]
	s.failed = recent(s.failed, now)
	s.knownFailed = recent(s.knownFailed, now)
	budget := s.failed
	if known {
		budget = s.knownFailed
	}
	if len(budget) >= 5 {
		secs := int((time.Minute - now.Sub(budget[0]) + time.Second - 1) / time.Second)
		return reject(429, fmt.Sprintf("配对尝试过于频繁，请在 %d 秒后重试。", secs)), secs
	}
	if subtle.ConstantTimeCompare([]byte(value[7:]), []byte(s.code)) != 1 {
		s.failed = countFailure(s.failed, now)
		if known {
			s.knownFailed = countFailure(s.knownFailed, now)
		}
		return wrong, 0
	}
	if !known && len(s.known) >= 16 {
		var oldest string
		var first time.Time
		for key, when := range s.known {
			if first.IsZero() || when.Before(first) {
				oldest, first = key, when
			}
		}
		delete(s.known, oldest)
	}
	s.known[ip] = now
	return success(), 0
}
func send(w http.ResponseWriter, a result) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("Connection", "close")
	// RFCOMM/older clients also consume the explicit HTTP payload length.
	data, err := json.Marshal(a.body)
	if err != nil {
		http.Error(w, "Internal error", 500)
		return
	}
	w.Header().Set("Content-Length", strconv.Itoa(len(data)))
	w.WriteHeader(a.status)
	_, _ = w.Write(data)
}
func (s *receiver) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	if len(r.Header.Values("Authorization")) > 1 {
		send(w, reject(400, "请求头重复。"))
		return
	}
	ip, _, _ := net.SplitHostPort(r.RemoteAddr)
	a, delay := s.authenticate(r.Header.Get("Authorization"), ip)
	if a.status != 200 {
		if delay > 0 {
			w.Header().Set("Retry-After", strconv.Itoa(delay))
		}
		send(w, a)
		return
	}
	if r.Method == "GET" && r.URL.Path == "/v1/status" {
		if r.ContentLength != 0 || len(r.TransferEncoding) > 0 {
			send(w, reject(400, "状态请求不能包含数据。"))
			return
		}
		s.setStatus("手机已连接")
		a := success()
		yes, no := true, false
		a.body.SupportsSubmit = &yes
		a.body.SupportsTranscription = &no
		send(w, a)
		return
	}
	if r.Method != "POST" {
		send(w, reject(404, "找不到接口。"))
		return
	}
	if r.URL.Path == "/v1/transcribe" {
		send(w, reject(422, "Mac 接收端暂未提供录音转写，请使用手机系统听写。"))
		return
	}
	submit := r.URL.Path == "/v1/dictation/submit"
	if !submit && r.URL.Path != "/v1/dictation" {
		send(w, reject(404, "找不到接口。"))
		return
	}
	if r.ContentLength < 0 || len(r.TransferEncoding) > 0 {
		send(w, reject(411, "请指定请求长度。"))
		return
	}
	if r.ContentLength > 65536 {
		send(w, reject(413, "请求过长。"))
		return
	}
	media, _, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
	if err != nil || media != "application/json" {
		send(w, reject(415, "请发送 JSON 文本。"))
		return
	}
	data, err := io.ReadAll(io.LimitReader(r.Body, 65537))
	if err != nil || int64(len(data)) != r.ContentLength {
		send(w, reject(400, "请求不完整。"))
		return
	}
	var payload struct {
		ID   string `json:"id"`
		Text string `json:"text"`
	}
	if !utf8.Valid(data) || json.Unmarshal(data, &payload) != nil || !validEscapedUnicode(data) || !uuid.MatchString(payload.ID) {
		send(w, reject(400, "请输入有效的请求编号与文字。"))
		return
	}
	clean, problem := cleanText(payload.Text)
	if problem.status != 0 {
		send(w, problem)
		return
	}
	send(w, s.deliver(r.Context(), strings.ToLower(payload.ID), payload.Text, clean, submit))
}

// encoding/json replaces an unpaired escaped surrogate with U+FFFD. Reject it
// before delivering different text from the text the sender requested.
func validEscapedUnicode(data []byte) bool {
	for i := 0; i < len(data); i++ {
		if data[i] != '\\' {
			continue
		}
		i++
		if i >= len(data) {
			return false
		}
		if data[i] != 'u' {
			continue
		}
		if i+4 >= len(data) {
			return false
		}
		u, err := strconv.ParseUint(string(data[i+1:i+5]), 16, 16)
		if err != nil {
			return false
		}
		i += 4
		if u >= 0xdc00 && u <= 0xdfff {
			return false
		}
		if u < 0xd800 || u > 0xdbff {
			continue
		}
		if i+6 >= len(data) || data[i+1] != '\\' || data[i+2] != 'u' {
			return false
		}
		low, err := strconv.ParseUint(string(data[i+3:i+7]), 16, 16)
		if err != nil || low < 0xdc00 || low > 0xdfff {
			return false
		}
		i += 6
	}
	return true
}
func cleanText(text string) (string, result) {
	if strings.TrimSpace(text) == "" {
		return "", reject(400, "提示词不能为空。")
	}
	if len(utf16.Encode([]rune(text))) > 8000 {
		return "", reject(413, "提示词不能超过 8000 个字符。")
	}
	var b bytes.Buffer
	for _, ch := range strings.ReplaceAll(text, "\r\n", "\n") {
		switch ch {
		case '\r', '\n', '\t', '\u2028', '\u2029':
			b.WriteByte(' ')
		default:
			if unicode.IsControl(ch) {
				return "", reject(400, "提示词含有不支持的控制字符。")
			}
			b.WriteRune(ch)
		}
	}
	return b.String(), result{}
}
func (s *receiver) deliver(ctx context.Context, id, original, clean string, submit bool) result {
	timer := time.NewTimer(300 * time.Millisecond)
	defer timer.Stop()
	select {
	case s.gate <- struct{}{}:
		defer func() { <-s.gate }()
	case <-timer.C:
		return reject(503, "Mac 正在处理上一段，请先核对聊天框。")
	case <-ctx.Done():
		return reject(503, "连接已中断。")
	}
	hash := sha256.Sum256([]byte(original))
	if old, ok := s.receipts[id]; ok {
		if old.hash == hash && old.submit == submit {
			return old.answer
		}
		return reject(409, "此编号已用于另一段文字或操作。")
	}
	if len(s.receipts) >= 16384 {
		return reject(503, "本次运行的投递记录已满，请核对草稿后重新打开接收端。")
	}
	if ctx.Err() != nil {
		return reject(503, "连接已中断。")
	}
	answer := s.target.insert(ctx, clean, submit)
	if answer.status == 200 || answer.status >= 500 {
		s.receipts[id] = receipt{hash, submit, answer}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	if answer.status == 200 {
		if submit {
			s.lastStatus = "已点击发送 · " + time.Now().Format("15:04:05")
		} else {
			s.lastStatus = "已写入草稿 · " + time.Now().Format("15:04:05")
		}
		if s.review == clean {
			s.review = ""
		}
	} else {
		s.lastStatus = answer.body.Error
		if answer.status == 409 {
			s.review = clean
			s.reviewAt = time.Now()
			if s.reviewTimer != nil {
				s.reviewTimer.Stop()
			}
			s.reviewTimer = time.AfterFunc(5*time.Minute, func() {
				s.mu.Lock()
				defer s.mu.Unlock()
				if time.Since(s.reviewAt) >= 5*time.Minute {
					s.review = ""
				}
			})
		}
	}
	return answer
}
