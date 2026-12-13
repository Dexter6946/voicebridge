package agents

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// KimiEndpoint is supplied by the receiver, never by a mobile request. KAP
// sessions of the desktop are separate from the sessions of the ACP host.
type KimiEndpoint struct {
	PID     int
	Port    int
	Started int64
}

func (e KimiEndpoint) valid() bool {
	return e.PID > 0 && e.Port > 0 && e.Port <= 65535 && e.Started > 0
}

func (m *Manager) EnableKimiDesktop(endpoint func() KimiEndpoint, selection func() string) {
	if d, ok := m.providers["kimi"].(*desktopSource); ok {
		d.kimiEndpoint = endpoint
		d.kimiSelection = selection
	}
}

var errKimi = errors.New("unverified Kimi desktop response")

type kimiDesktop struct {
	client    *http.Client
	address   string
	selection func() string
	selected  map[string]kimiTarget
	projects  map[string]kimiProject
}

func newKimiDesktop(e KimiEndpoint, owner func(net.Conn, int) bool, selection func() string) *kimiDesktop {
	addr := "127.0.0.1:" + strconv.Itoa(e.Port)
	// Do not inherit proxy settings, accept redirects or send a bearer to
	// another process that obtained a port after the desktop was closed.
	transport := &http.Transport{
		DialContext: func(ctx context.Context, network, target string) (net.Conn, error) {
			if !e.valid() || target != addr || owner == nil {
				return nil, errKimi
			}
			conn, err := (&net.Dialer{Timeout: 2 * time.Second}).DialContext(ctx, "tcp4", addr)
			if err != nil {
				return nil, err
			}
			if !owner(conn, e.PID) {
				conn.Close()
				return nil, errKimi
			}
			return conn, nil
		},
		IdleConnTimeout: 15 * time.Second, MaxIdleConnsPerHost: 1, MaxResponseHeaderBytes: 32768,
	}
	return &kimiDesktop{
		client:  &http.Client{Transport: transport, Timeout: 5 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }},
		address: "http://" + addr + "/api/v1", selection: selection, selected: make(map[string]kimiTarget), projects: make(map[string]kimiProject),
	}
}

func (k *kimiDesktop) close() { k.client.CloseIdleConnections() }

func kimiHome() string {
	dir := os.Getenv("KIMI_CODE_HOME")
	if dir == "" {
		home, err := os.UserHomeDir()
		if err != nil {
			return ""
		}
		dir = filepath.Join(home, ".kimi-code")
	}
	if !localDirectory(dir) {
		return ""
	}
	return dir
}

func kimiSecret() string {
	dir := kimiHome()
	if dir == "" {
		return ""
	}
	path := filepath.Join(dir, "server.token")
	info, err := os.Lstat(path)
	if err != nil || !info.Mode().IsRegular() || info.Size() > 2048 {
		return ""
	}
	raw, err := os.ReadFile(path)
	token := strings.TrimSpace(string(raw))
	if err != nil || len(token) < 1 || len(token) > 2048 || strings.ContainsAny(token, " \r\n\t") {
		return ""
	}
	return token
}

// KAP v1 envelopes and HTTP status must agree. Response text, credentials
// and model output stay on the desktop, including on failures.
func (k *kimiDesktop) call(ctx context.Context, path string, input, out any) (int, error) {
	method := "GET"
	var body io.Reader
	if input != nil {
		b, err := json.Marshal(input)
		if err != nil {
			return 0, err
		}
		body = bytes.NewReader(b)
		method = "POST"
	}
	token := kimiSecret()
	if token == "" {
		return 0, errKimi
	}
	req, err := http.NewRequestWithContext(ctx, method, k.address+path, body)
	if err != nil {
		return 0, err
	}
	req.Header.Set("Authorization", "Bearer "+token)
	if input != nil {
		req.Header.Set("Content-Type", "application/json")
	}
	resp, err := k.client.Do(req)
	if err != nil {
		return 0, errKimi
	}
	defer resp.Body.Close()
	var envelope struct {
		Code *int            `json:"code"`
		Data json.RawMessage `json:"data"`
	}
	const limit = 8 << 20
	raw, err := io.ReadAll(io.LimitReader(resp.Body, limit+1))
	if err != nil || len(raw) > limit || resp.StatusCode < 200 || resp.StatusCode >= 300 || json.Unmarshal(raw, &envelope) != nil ||
		envelope.Code == nil || *envelope.Code != 0 || len(envelope.Data) == 0 || envelope.Data[0] != '{' || json.Unmarshal(envelope.Data, out) != nil {
		return resp.StatusCode, errKimi
	}
	return resp.StatusCode, nil
}
