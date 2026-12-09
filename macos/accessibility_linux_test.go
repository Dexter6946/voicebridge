package main

import (
	"encoding/json"
	"net/http"
	"testing"
)

func TestLinuxReceiverKeepsUnwrittenDraftInHeadlessSession(t *testing.T) {
	t.Setenv("DBUS_SESSION_BUS_ADDRESS", "")
	t.Setenv("XDG_RUNTIME_DIR", t.TempDir())
	target := &linuxDesktop{}
	t.Cleanup(func() { _ = target.Close() })
	server, err := newReceiver(target)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() {
		if server.reviewTimer != nil {
			server.reviewTimer.Stop()
		}
	})

	response := request(t, server, http.MethodGet, "/v1/status", server.code, "")
	var capabilities reply
	if response.Code != http.StatusOK || json.Unmarshal(response.Body.Bytes(), &capabilities) != nil ||
		capabilities.SupportsSubmit == nil || *capabilities.SupportsSubmit ||
		capabilities.SupportsTranscription == nil || *capabilities.SupportsTranscription ||
		capabilities.SupportsTasks {
		t.Fatalf("unexpected Linux capabilities: %s", response.Body.String())
	}

	for _, path := range []string{"/v1/dictation", "/v1/dictation/submit"} {
		response = request(t, server, http.MethodPost, path, server.code, body("桌面草稿😀"))
		if response.Code != http.StatusConflict || server.review != "桌面草稿😀" {
			t.Fatalf("%s: response %d %s, review %q", path, response.Code, response.Body, server.review)
		}
	}
}
