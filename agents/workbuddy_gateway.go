package agents

import (
	"context"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

type workBuddyGateway struct {
	address  string
	password string
	startup  <-chan string
	projects string
}

var workBuddyHTTP = &http.Client{
	Transport: &http.Transport{
		DisableKeepAlives:      true,
		MaxResponseHeaderBytes: 16 * 1024,
	},
	Timeout: 4 * time.Second,
	CheckRedirect: func(_ *http.Request, _ []*http.Request) error {
		return http.ErrUseLastResponse
	},
}

func startWorkBuddyGateway(program string, args []string, options rpcOptions) (*rpcClient, *workBuddyGateway, error) {
	profile := os.Getenv("CODEBUDDY_CONFIG_DIR")
	if profile == "" {
		home, err := os.UserHomeDir()
		if err != nil {
			return nil, nil, err
		}
		profile = filepath.Join(home, ".workbuddy")
	}
	info, err := os.Stat(profile)
	if err != nil || !info.IsDir() {
		return nil, nil, errors.New("WorkBuddy profile unavailable")
	}

	bind, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		return nil, nil, err
	}
	port := strconv.Itoa(bind.Addr().(*net.TCPAddr).Port)
	bind.Close()

	announced := make(chan string, 1)
	var ready sync.Once
	link := regexp.MustCompile(`http://(?:127\.0\.0\.1|localhost):` + port + `/?\?password=([A-Za-z0-9._~%+/=\-]{8,512})`)
	bearer := regexp.MustCompile(`^[A-Za-z0-9._~+/=\-]{8,256}$`)
	options.onLog = func(line []byte) {
		match := link.FindSubmatch(line)
		if len(match) == 0 {
			return
		}
		token, err := url.QueryUnescape(string(match[1]))
		if err == nil && bearer.MatchString(token) {
			ready.Do(func() { announced <- token })
		}
	}
	options.env = append(options.env, "CODEBUDDY_CONFIG_DIR="+profile,
		"CODEBUDDY_GATEWAY_AUTH=password", "CODEBUDDY_SESSION_HISTORY_CLEANUP=0", "DISABLE_AUTOUPDATER=1")
	args = append(args, "--serve", "--host", "127.0.0.1", "--port", port, "--auth", "password", "--acp-transport", "stdio")
	rpc, err := startRPC(program, args, options)
	if err != nil {
		return nil, nil, err
	}
	return rpc, &workBuddyGateway{address: "http://127.0.0.1:" + port, startup: announced,
		projects: filepath.Join(profile, "projects")}, nil
}

// The desktop list omits some existing sessions. Check filenames only and
// use absence only after this gateway has previously observed the exact file.
func (g *workBuddyGateway) historyFiles(ctx context.Context, ids map[string]bool) (map[string]bool, bool) {
	const maxProjects, maxEntries = 512, 32768
	root, err := os.Lstat(g.projects)
	if err != nil || !root.IsDir() || ctx.Err() != nil {
		return nil, false
	}
	f, err := os.Open(g.projects)
	if err != nil {
		return nil, false
	}
	directories, err := f.ReadDir(maxProjects + 1)
	f.Close()
	if (err != nil && err != io.EOF) || len(directories) > maxProjects {
		return nil, false
	}
	found := make(map[string]bool)
	remaining := maxEntries
	for _, directory := range directories {
		if directory.Type()&os.ModeSymlink != 0 || ctx.Err() != nil {
			return nil, false
		}
		if !directory.IsDir() {
			continue
		}
		project, err := os.Open(filepath.Join(g.projects, directory.Name()))
		if err != nil {
			return nil, false
		}
		entries, err := project.ReadDir(remaining + 1)
		project.Close()
		if (err != nil && err != io.EOF) || len(entries) > remaining {
			return nil, false
		}
		remaining -= len(entries)
		for _, entry := range entries {
			id, history := strings.CutSuffix(entry.Name(), ".jsonl")
			if history && ids[id] {
				if !entry.Type().IsRegular() {
					return nil, false
				}
				found[id] = true
			}
		}
	}
	return found, ctx.Err() == nil
}

func (g *workBuddyGateway) wait(ctx context.Context, rpc *rpcClient) bool {
	select {
	case g.password = <-g.startup:
		return rpc.running()
	case <-ctx.Done():
	case <-rpc.done:
	}
	return false
}

func (g *workBuddyGateway) sessions(ctx context.Context) ([]acpSession, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, g.address+"/api/v1/sessions?cwd=*", nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Authorization", "Bearer "+g.password)
	req.Header.Set("X-CodeBuddy-Request", "1")
	resp, err := workBuddyHTTP.Do(req)
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return nil, errors.New("WorkBuddy gateway did not provide sessions")
	}
	const maxResponse = 8 * 1024 * 1024
	body, err := io.ReadAll(io.LimitReader(resp.Body, maxResponse+1))
	if err != nil || len(body) > maxResponse {
		return nil, errors.New("WorkBuddy session response is too large or incomplete")
	}
	var page struct {
		Data struct {
			Sessions []struct {
				ID        string  `json:"id"`
				Name      string  `json:"name"`
				Cwd       string  `json:"cwd"`
				UpdatedAt float64 `json:"updatedAt"`
				Status    string  `json:"status"`
			} `json:"sessions"`
		} `json:"data"`
	}
	if json.Unmarshal(body, &page) != nil || page.Data.Sessions == nil {
		return nil, errors.New("WorkBuddy session response is invalid")
	}
	rows := make([]acpSession, 0, len(page.Data.Sessions))
	for _, item := range page.Data.Sessions {
		if !safeTaskID.MatchString(item.ID) {
			continue
		}
		var updated string
		// The gateway can return fractional milliseconds from the filesystem.
		if item.UpdatedAt > 0 && item.UpdatedAt < 253402300800000 {
			updated = time.UnixMilli(int64(item.UpdatedAt)).UTC().Format(time.RFC3339Nano)
		}
		status := item.Status
		if status == "pending" {
			// The cross-project endpoint uses pending for every saved session,
			// independently of live activity. ACP still checks when loading it.
			status = ""
		}
		rows = append(rows, acpSession{ID: item.ID, Title: item.Name, Cwd: item.Cwd,
			UpdatedAt: updated, Status: status})
	}
	return rows, nil
}
