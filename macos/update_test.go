package main

import (
	"bytes"
	"context"
	"crypto"
	"crypto/rand"
	"crypto/rsa"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"math/big"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestMacUpdateManifestVerification(t *testing.T) {
	if _, err := parseMacUpdateKey(macUpdatePublicKey); err != nil {
		t.Fatalf("embedded update key: %v", err)
	}
	key, public := macUpdateTestKey(t)
	release := macUpdateTestRelease("0.2.13", "arm64", []byte("verified receiver archive"))
	envelope := signMacTestUpdate(t, key, release)
	if got, err := parseMacUpdateManifest(envelope, "arm64", public); err != nil || got != release {
		t.Fatalf("parse signed manifest = %+v, %v", got, err)
	}
	if _, err := parseMacUpdateManifest(envelope, "amd64", public); err == nil {
		t.Fatal("an arm64 update was accepted for amd64")
	}

	var tampered map[string][]byte
	if err := json.Unmarshal(envelope, &tampered); err != nil {
		t.Fatal(err)
	}
	tampered["payload"][5] ^= 1
	if _, err := parseMacUpdateManifest(marshalMacTestJSON(t, tampered), "arm64", public); err == nil {
		t.Fatal("accepted a modified payload with the original signature")
	}
	for _, dest := range []string{
		"http://github.com/Dexter6946/voicebridge/releases/download/test/VoiceBridge-0.2.13-macos-arm64.zip",
		"https://github.com/another/project/releases/download/test/VoiceBridge-0.2.13-macos-arm64.zip",
		"https://github.com/Dexter6946/voicebridge/releases/download/test/VoiceBridge-0.2.14-macos-arm64.zip",
		"https://github.com/Dexter6946/voicebridge/releases/download/test/VoiceBridge-0.2.13-macos-amd64.zip",
		"https://github.com/Dexter6946/voicebridge/releases/download/test/VoiceBridge-0.2.13-macos-arm64.zip?alternate=1",
	} {
		wrong := release
		wrong.URL = dest
		if _, err := parseMacUpdateManifest(signMacTestUpdate(t, key, wrong), "arm64", public); err == nil {
			t.Errorf("accepted unexpected signed asset %q", dest)
		}
	}
}

func TestMacUpdateDownloadAndOfflineRetry(t *testing.T) {
	ctx := context.Background()
	key, public := macUpdateTestKey(t)
	cache := t.TempDir()
	archive := []byte("a complete receiver package")
	release := macUpdateTestRelease("0.2.13", "amd64", archive)
	envelope := signMacTestUpdate(t, key, release)
	installerBytes := bytes.Clone(archive)
	installerBytes[0] ^= 1
	assetDownloads := 0
	updater := newMacUpdater("0.2.12", "amd64", cache)
	updater.key = public
	updater.client.Transport = macUpdateTestTransport(func(request *http.Request) (*http.Response, error) {
		switch request.URL.String() {
		case fmt.Sprintf(macUpdateFeed, "amd64"):
			return mockMacUpdateResponse(envelope), nil
		case release.URL:
			assetDownloads++
			return mockMacUpdateResponse(installerBytes), nil
		default:
			return nil, fmt.Errorf("unexpected request %s", request.URL)
		}
	})

	if err := os.WriteFile(filepath.Join(cache, macUpdatePendingFile), []byte(`{"bad":"cache"}`), 0600); err != nil {
		t.Fatal(err)
	}
	if err := updater.check(ctx); err == nil || updater.ready() {
		t.Fatal("a download with a bad SHA-256 became installable")
	}
	if _, err := os.Stat(release.packagePath(cache)); !errors.Is(err, os.ErrNotExist) {
		t.Fatalf("failed download was retained as an installable package: %v", err)
	}
	installerBytes = archive
	if err := updater.check(ctx); err != nil || !updater.ready() || !strings.Contains(updater.status(), "v0.2.13") {
		t.Fatalf("prepared status = %q, ready = %v, err = %v", updater.status(), updater.ready(), err)
	}
	if err := updater.check(ctx); err != nil || assetDownloads != 2 {
		t.Fatalf("verified cache was downloaded again: count %d, err = %v", assetDownloads, err)
	}

	reopened := newMacUpdater("0.2.12", "amd64", cache)
	reopened.key = public
	reopened.client.Transport = macUpdateTestTransport(func(*http.Request) (*http.Response, error) {
		return nil, errors.New("offline")
	})
	if !reopened.ready() {
		t.Fatal("cached archive was unavailable on immediate exit")
	}
	if err := reopened.check(ctx); err == nil || !reopened.ready() {
		t.Fatalf("verified pending download lost while offline: %v", err)
	}
	if _, err := readMacPendingWithKey(cache, "0.2.13", "amd64", public); err == nil {
		t.Fatal("accepted a pending update equal to the installed version")
	}
	if _, err := readMacPendingWithKey(cache, "0.2.14", "amd64", public); err == nil {
		t.Fatal("accepted a pending update older than the installed version")
	}
}

func TestMacUpdateVersionOrdering(t *testing.T) {
	for _, example := range []struct {
		left, right string
		newer       bool
	}{
		{"0.2.10", "0.2.9", true},
		{"0.3.0", "0.2.30", true},
		{"0.2.8", "0.2.9", false},
		{"0.2.9", "0.2.9", false},
	} {
		if newer, err := macUpdateNewer(example.left, example.right); err != nil || newer != example.newer {
			t.Errorf("compare %q and %q = %v, %v", example.left, example.right, newer, err)
		}
	}
	if _, err := macUpdateNewer("0.2.01", "0.2.2"); err == nil {
		t.Fatal("accepted a noncanonical decimal version")
	}
}

type macUpdateTestTransport func(*http.Request) (*http.Response, error)

func (transport macUpdateTestTransport) RoundTrip(request *http.Request) (*http.Response, error) {
	return transport(request)
}

func mockMacUpdateResponse(data []byte) *http.Response {
	return &http.Response{StatusCode: http.StatusOK, Body: io.NopCloser(bytes.NewReader(data)), ContentLength: int64(len(data))}
}

func macUpdateTestKey(t *testing.T) (*rsa.PrivateKey, []byte) {
	t.Helper()
	key, err := rsa.GenerateKey(rand.Reader, 2048)
	if err != nil {
		t.Fatal(err)
	}
	modulus := base64.StdEncoding.EncodeToString(key.N.Bytes())
	exponent := base64.StdEncoding.EncodeToString(big.NewInt(int64(key.E)).Bytes())
	return key, []byte("<RSAKeyValue><Modulus>" + modulus + "</Modulus><Exponent>" + exponent + "</Exponent></RSAKeyValue>")
}

func macUpdateTestRelease(version, arch string, archive []byte) macUpdateRelease {
	checksum := sha256.Sum256(archive)
	return macUpdateRelease{
		Version: version,
		Arch:    arch,
		URL:     "https://github.com/Dexter6946/voicebridge/releases/download/macos-v" + version + "/VoiceBridge-" + version + "-macos-" + arch + ".zip",
		SHA256:  hex.EncodeToString(checksum[:]),
		Size:    int64(len(archive)),
	}
}

func signMacTestUpdate(t *testing.T, key *rsa.PrivateKey, release macUpdateRelease) []byte {
	t.Helper()
	payload := marshalMacTestJSON(t, release)
	checksum := sha256.Sum256(payload)
	signature, err := rsa.SignPKCS1v15(nil, key, crypto.SHA256, checksum[:])
	if err != nil {
		t.Fatal(err)
	}
	return marshalMacTestJSON(t, map[string][]byte{"payload": payload, "signature": signature})
}

func marshalMacTestJSON(t *testing.T, value any) []byte {
	t.Helper()
	data, err := json.Marshal(value)
	if err != nil {
		t.Fatal(err)
	}
	return data
}
