package main

import (
	"bufio"
	"context"
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"

	"voicebridge/agents"
)

var codexThreadID = regexp.MustCompile(`^[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$`)

func openCodexChat(id string) {
	root := os.Getenv("SystemRoot")
	if runtime.GOOS != "windows" || !filepath.IsAbs(root) || !codexThreadID.MatchString(id) {
		return
	}
	launcher := filepath.Join(root, "System32", "rundll32.exe")
	_ = exec.Command(launcher, "url.dll,FileProtocolHandler", "codex://threads/"+id).Run()
}

func main() {
	var endpoint *agents.Manager
	var roots map[string]string
	var openCodeTitle string
	var kimi agents.KimiEndpoint
	var activeID int
	input := bufio.NewScanner(os.Stdin)
	input.Buffer(make([]byte, 8192), 512*1024)
	output := json.NewEncoder(os.Stdout)
	if runtime.GOOS == "windows" {
		endpoint = agents.NewForWindowsDesktop(openCodexChat)
		endpoint.EnableDesktopSessions(func(name string) string { return roots[name] })
		endpoint.EnableSessionWindows(nil)
		endpoint.EnableOpenCodeTabs(func() string { return openCodeTitle })
		// Query the receiver twice for a current-chat delivery: before
		// resolving the ID and immediately before submitting to that ID.
		endpoint.EnableKimiDesktop(func() agents.KimiEndpoint { return kimi }, func() string {
			var result struct {
				ID        int
				Selection string
			}
			if output.Encode(map[string]any{"id": activeID, "probe": "kimiSelection"}) != nil ||
				!input.Scan() || json.Unmarshal(input.Bytes(), &result) != nil || result.ID != activeID {
				return ""
			}
			return result.Selection
		})
		endpoint.RestrictDesktopRelease("windows")
	} else {
		endpoint = agents.NewWithCodexDesktopOpener(openCodexChat)
	}
	defer endpoint.Close()
	for input.Scan() {
		var request struct {
			ID            int                 `json:"id"`
			Method        string              `json:"method"`
			Path          string              `json:"path"`
			Body          string              `json:"body"`
			DesktopRoots  map[string]string   `json:"desktopRoots"`
			OpenCodeTitle string              `json:"openCodeTitle"`
			Kimi          agents.KimiEndpoint `json:"kimi"`
		}
		if json.Unmarshal(input.Bytes(), &request) != nil {
			return
		}
		roots = request.DesktopRoots
		activeID, kimi = request.ID, request.Kimi
		openCodeTitle = request.OpenCodeTitle
		status, response := endpoint.Handle(context.Background(), request.Method, request.Path, []byte(request.Body))
		if output.Encode(struct {
			ID     int             `json:"id"`
			Status int             `json:"status"`
			Body   agents.Response `json:"body"`
		}{request.ID, status, response}) != nil {
			return
		}
	}
}
