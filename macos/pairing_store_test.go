package main

import (
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"sync"
	"testing"
)

func TestMacSavedPairingAuthenticatesAfterRestart(t *testing.T) {
	profile := filepath.Join(t.TempDir(), "Pairing")
	first, err := loadOrCreateMacPairing(profile, "018927")
	if err != nil || first != "018927" {
		t.Fatalf("initial pairing not created: %v", err)
	}
	reused, err := loadOrCreateMacPairing(profile, "358912")
	if err != nil || reused != first {
		t.Fatalf("saved pairing not reused: %v", err)
	}

	receiver := testReceiver(t, &testDesktop{})
	receiver.code = reused
	request := httptest.NewRequest(http.MethodGet, "/v1/status", nil)
	request.Header.Set("Authorization", "Bearer "+first)
	result := httptest.NewRecorder()
	receiver.ServeHTTP(result, request)
	if result.Code != http.StatusOK {
		t.Fatalf("restarted receiver refused the phone's saved pairing: HTTP %d", result.Code)
	}
}

func TestConcurrentMacPairingCreation(t *testing.T) {
	profile := filepath.Join(t.TempDir(), "Pairing")
	const count = 8
	results := make(chan string, count)
	errs := make(chan error, count)
	var pending sync.WaitGroup
	for i := range count {
		pending.Go(func() {
			code, err := loadOrCreateMacPairing(profile, fmt.Sprintf("%06d", i+1))
			results <- code
			errs <- err
		})
	}
	pending.Wait()
	first := <-results
	for i := range count {
		if err := <-errs; err != nil {
			t.Fatal(err)
		}
		if i < count-1 && <-results != first {
			t.Fatal("concurrent starts chose different pairing codes")
		}
	}
}

func TestLocalPanelReportsMacUpdate(t *testing.T) {
	s := testReceiver(t, &testDesktop{})
	const message = "已下载 v0.2.13，退出接收端以安装。"
	p := panel{s: s, address: "127.0.0.1:43820", updateStatus: func() string { return message }}
	for _, target := range []string{"/", "/connection"} {
		request := httptest.NewRequest(http.MethodGet, target, nil)
		request.Host = p.address
		request.RemoteAddr = "127.0.0.1:3456"
		result := httptest.NewRecorder()
		p.ServeHTTP(result, request)
		if result.Code != http.StatusOK {
			t.Fatalf("%s: HTTP %d", target, result.Code)
		}
		if target == "/" {
			if !strings.Contains(result.Body.String(), message) {
				t.Fatal("update status missing from receiver control page")
			}
			continue
		}
		var state struct {
			Update string `json:"update"`
		}
		if err := json.Unmarshal(result.Body.Bytes(), &state); err != nil || state.Update != message {
			t.Fatal("update status missing from receiver status response")
		}
	}
}
