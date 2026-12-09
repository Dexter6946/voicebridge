package main

import (
	"bytes"
	"context"
	"crypto"
	"crypto/rsa"
	"crypto/sha256"
	_ "embed"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"encoding/xml"
	"errors"
	"fmt"
	"io"
	"log"
	"math/big"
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

const (
	macUpdateFeed              = "https://raw.githubusercontent.com/Dexter6946/voicebridge/macos-updates/macos-%s-signed-update.json"
	macUpdateReleasePath       = "/Dexter6946/voicebridge/releases/download/"
	macUpdatePendingFile       = "pending-signed.json"
	macUpdateManifestSizeLimit = 16 << 10
	macUpdatePackageSizeLimit  = 256 << 20
)

//go:embed update-public-key.xml
var macUpdatePublicKey []byte

var (
	macUpdateVersionPattern = regexp.MustCompile(`\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z`)
	macUpdateTagPattern     = regexp.MustCompile(`\A[a-zA-Z0-9][a-zA-Z0-9._-]*\z`)
)

type macUpdateRelease struct {
	Version string `json:"version"`
	Arch    string `json:"arch"`
	URL     string `json:"url"`
	SHA256  string `json:"sha256"`
	Size    int64  `json:"size"`
}

func (release macUpdateRelease) packagePath(cache string) string {
	return filepath.Join(cache, "package-"+release.SHA256+".zip")
}

type macUpdater struct {
	version   string
	arch      string
	cache     string
	key       []byte
	client    *http.Client
	stateMu   sync.RWMutex
	prepared  bool
	statusMsg string
}

func newMacUpdater(version, arch, cache string) *macUpdater {
	return &macUpdater{
		version: version,
		arch:    arch,
		cache:   cache,
		key:     macUpdatePublicKey,
		client: &http.Client{
			Timeout:       20 * time.Minute,
			CheckRedirect: checkMacUpdateRedirect,
		},
	}
}

func (updater *macUpdater) run(ctx context.Context) {
	if updater.cache == "" || (updater.arch != "amd64" && updater.arch != "arm64") {
		return
	}
	for {
		if err := updater.check(ctx); err != nil && ctx.Err() == nil {
			log.Printf("macOS receiver update: %v", err)
		}
		timer := time.NewTimer(4 * time.Hour)
		select {
		case <-ctx.Done():
			timer.Stop()
			return
		case <-timer.C:
		}
	}
}

func (updater *macUpdater) status() string {
	updater.stateMu.RLock()
	defer updater.stateMu.RUnlock()
	return updater.statusMsg
}

func (updater *macUpdater) ready() bool {
	updater.stateMu.RLock()
	prepared := updater.prepared
	updater.stateMu.RUnlock()
	if prepared || updater.cache == "" {
		return prepared
	}
	// Opening and immediately closing the panel can race the background check of a previous download.
	// The installer verifies the archive bytes before it replaces anything.
	release, err := readMacPendingWithKey(updater.cache, updater.version, updater.arch, updater.key)
	if err != nil {
		return false
	}
	stat, err := os.Stat(release.packagePath(updater.cache))
	return err == nil && stat.Mode().IsRegular() && stat.Size() == release.Size
}

func (updater *macUpdater) reportPrepared(release macUpdateRelease) {
	updater.stateMu.Lock()
	defer updater.stateMu.Unlock()
	updater.prepared = true
	updater.statusMsg = "v" + release.Version + " 已下载，退出时自动安装"
}

func (updater *macUpdater) check(ctx context.Context) error {
	if err := ctx.Err(); err != nil {
		return err
	}
	pending, pendingErr := readMacPendingWithKey(updater.cache, updater.version, updater.arch, updater.key)
	pendingReady := pendingErr == nil && verifyMacPackage(pending, pending.packagePath(updater.cache)) == nil
	if pendingReady {
		updater.reportPrepared(pending)
	}

	requestURL := fmt.Sprintf(macUpdateFeed, updater.arch)
	response, err := updater.get(ctx, requestURL)
	if err != nil {
		return err
	}
	envelope, err := readBoundedMacUpdateFile(response.Body, macUpdateManifestSizeLimit)
	response.Body.Close()
	if err != nil {
		return err
	}
	release, err := parseMacUpdateManifest(envelope, updater.arch, updater.key)
	if err != nil {
		return err
	}
	newer, err := macUpdateNewer(release.Version, updater.version)
	if err != nil || !newer {
		return err
	}
	if pendingReady {
		newerThanPending, err := macUpdateNewer(release.Version, pending.Version)
		if err != nil || !newerThanPending {
			return err
		}
	}
	if err := os.MkdirAll(updater.cache, 0700); err != nil {
		return err
	}
	if verifyMacPackage(release, release.packagePath(updater.cache)) != nil {
		if err := updater.download(ctx, release); err != nil {
			return err
		}
	}
	if err := ctx.Err(); err != nil {
		return err
	}
	if err := storeMacUpdateFile(filepath.Join(updater.cache, macUpdatePendingFile), bytes.NewReader(envelope), int64(len(envelope))); err != nil {
		return err
	}
	updater.reportPrepared(release)
	if pendingErr == nil && pending.SHA256 != release.SHA256 {
		if err := os.Remove(pending.packagePath(updater.cache)); err != nil && !errors.Is(err, os.ErrNotExist) {
			log.Printf("macOS receiver update cache: %v", err)
		}
	}
	return nil
}

func (updater *macUpdater) get(ctx context.Context, address string) (*http.Response, error) {
	request, err := http.NewRequestWithContext(ctx, http.MethodGet, address, nil)
	if err != nil {
		return nil, err
	}
	request.Header.Set("User-Agent", "VibeVoidge-macOS/"+updater.version)
	response, err := updater.client.Do(request)
	if err != nil {
		var requestErr *url.Error
		if errors.As(err, &requestErr) {
			return nil, fmt.Errorf("fetch update: %w", requestErr.Err)
		}
		return nil, err
	}
	if response.StatusCode != http.StatusOK {
		response.Body.Close()
		return nil, fmt.Errorf("update server returned HTTP %d", response.StatusCode)
	}
	return response, nil
}

func (updater *macUpdater) download(ctx context.Context, release macUpdateRelease) error {
	response, err := updater.get(ctx, release.URL)
	if err != nil {
		return err
	}
	defer response.Body.Close()
	if response.ContentLength >= 0 && response.ContentLength != release.Size {
		return errors.New("update download length does not match the signed manifest")
	}
	temp, err := os.CreateTemp(updater.cache, ".download-*")
	if err != nil {
		return err
	}
	defer os.Remove(temp.Name())
	defer temp.Close()
	if err := copyMacUpdateFile(temp, response.Body, release.Size); err != nil {
		return err
	}
	if err := verifyMacPackageFile(release, temp); err != nil {
		return err
	}
	if err := temp.Close(); err != nil {
		return err
	}
	return os.Rename(temp.Name(), release.packagePath(updater.cache))
}

func checkMacUpdateRedirect(request *http.Request, via []*http.Request) error {
	if len(via) == 0 || len(via) > 4 || via[0].URL.Host != "github.com" || !isMacUpdateHTTPS(request.URL) {
		return errors.New("unexpected update redirect")
	}
	switch request.URL.Host {
	case "release-assets.githubusercontent.com", "objects.githubusercontent.com":
		return nil
	default:
		return errors.New("unexpected update redirect host")
	}
}

func isMacUpdateHTTPS(address *url.URL) bool {
	return address.Scheme == "https" && address.User == nil && address.Fragment == "" && address.Port() == ""
}

func readMacPending(cache, current, arch string) (macUpdateRelease, error) {
	return readMacPendingWithKey(cache, current, arch, macUpdatePublicKey)
}

func readMacPendingWithKey(cache, current, arch string, key []byte) (macUpdateRelease, error) {
	envelope, err := readMacUpdateManifestFile(cache)
	if err != nil {
		return macUpdateRelease{}, err
	}
	release, err := parseMacUpdateManifest(envelope, arch, key)
	if err != nil {
		return macUpdateRelease{}, err
	}
	newer, err := macUpdateNewer(release.Version, current)
	if err != nil {
		return macUpdateRelease{}, err
	}
	if !newer {
		return macUpdateRelease{}, errors.New("pending update is not newer than the installed receiver")
	}
	return release, nil
}

func clearMacPending(cache string, installed macUpdateRelease) error {
	envelope, err := readMacUpdateManifestFile(cache)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return err
	}
	pending, err := parseMacUpdateManifest(envelope, installed.Arch, macUpdatePublicKey)
	if err != nil || pending != installed {
		return err
	}
	if err := os.Remove(filepath.Join(cache, macUpdatePendingFile)); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	if err := os.Remove(installed.packagePath(cache)); err != nil && !errors.Is(err, os.ErrNotExist) {
		return err
	}
	return nil
}

func readMacUpdateManifestFile(cache string) ([]byte, error) {
	file, err := os.Open(filepath.Join(cache, macUpdatePendingFile))
	if err != nil {
		return nil, err
	}
	defer file.Close()
	return readBoundedMacUpdateFile(file, macUpdateManifestSizeLimit)
}

func parseMacUpdateManifest(envelope []byte, arch string, key []byte) (macUpdateRelease, error) {
	var signed struct {
		Payload   []byte `json:"payload"`
		Signature []byte `json:"signature"`
	}
	if err := parseMacUpdateJSON(envelope, &signed); err != nil {
		return macUpdateRelease{}, fmt.Errorf("decode signed update: %w", err)
	}
	if len(signed.Payload) == 0 || len(signed.Signature) == 0 {
		return macUpdateRelease{}, errors.New("update signature is missing")
	}
	publicKey, err := parseMacUpdateKey(key)
	if err != nil {
		return macUpdateRelease{}, err
	}
	hash := sha256.Sum256(signed.Payload)
	if err := rsa.VerifyPKCS1v15(publicKey, crypto.SHA256, hash[:], signed.Signature); err != nil {
		return macUpdateRelease{}, errors.New("update signature verification failed")
	}
	var release macUpdateRelease
	if err := parseMacUpdateJSON(signed.Payload, &release); err != nil {
		return macUpdateRelease{}, fmt.Errorf("decode signed update payload: %w", err)
	}
	if release.Arch != arch || (arch != "amd64" && arch != "arm64") || !validMacUpdateAsset(release) {
		return macUpdateRelease{}, errors.New("unexpected macOS update asset or architecture")
	}
	checksum, err := hex.DecodeString(release.SHA256)
	if err != nil || len(checksum) != sha256.Size || release.Size <= 0 || release.Size > macUpdatePackageSizeLimit {
		return macUpdateRelease{}, errors.New("invalid macOS update checksum or archive size")
	}
	release.SHA256 = strings.ToLower(release.SHA256)
	return release, nil
}

func parseMacUpdateJSON(data []byte, destination any) error {
	if len(data) > macUpdateManifestSizeLimit {
		return errors.New("update metadata is too large")
	}
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(destination); err != nil {
		return err
	}
	if decoder.Decode(new(any)) != io.EOF {
		return errors.New("unexpected trailing data in update metadata")
	}
	return nil
}

func parseMacUpdateKey(data []byte) (*rsa.PublicKey, error) {
	var key struct {
		XMLName  xml.Name `xml:"RSAKeyValue"`
		Modulus  string   `xml:"Modulus"`
		Exponent string   `xml:"Exponent"`
	}
	if err := xml.Unmarshal(data, &key); err != nil {
		return nil, fmt.Errorf("decode macOS update public key: %w", err)
	}
	// The XML integer fields are base64-encoded unsigned big-endian integers.
	modulus, err := decodeMacUpdateKeyInteger(key.Modulus)
	if err != nil {
		return nil, err
	}
	exponent, err := decodeMacUpdateKeyInteger(key.Exponent)
	if err != nil || modulus.BitLen() < 2048 || !exponent.IsInt64() || exponent.Int64() < 3 || exponent.Int64() > 1<<31-1 {
		return nil, errors.New("invalid macOS update public key")
	}
	return &rsa.PublicKey{N: modulus, E: int(exponent.Int64())}, nil
}

func decodeMacUpdateKeyInteger(data string) (*big.Int, error) {
	decoded, err := base64.StdEncoding.DecodeString(strings.TrimSpace(data))
	if err != nil {
		return nil, errors.New("invalid macOS update key encoding")
	}
	return new(big.Int).SetBytes(decoded), nil
}

func validMacUpdateAsset(release macUpdateRelease) bool {
	if !macUpdateVersionPattern.MatchString(release.Version) {
		return false
	}
	address, err := url.Parse(release.URL)
	if err != nil || !isMacUpdateHTTPS(address) || address.Host != "github.com" || address.RawQuery != "" || address.RawPath != "" || address.ForceQuery {
		return false
	}
	name, matched := strings.CutPrefix(address.Path, macUpdateReleasePath)
	if !matched {
		return false
	}
	tag, file, matched := strings.Cut(name, "/")
	return matched && macUpdateTagPattern.MatchString(tag) &&
		file == "VoiceBridge-"+release.Version+"-macos-"+release.Arch+".zip"
}

func macUpdateNewer(candidate, current string) (bool, error) {
	left, err := parseMacUpdateVersion(candidate)
	if err != nil {
		return false, err
	}
	right, err := parseMacUpdateVersion(current)
	if err != nil {
		return false, err
	}
	for i := range left {
		if left[i] != right[i] {
			return left[i] > right[i], nil
		}
	}
	return false, nil
}

func parseMacUpdateVersion(version string) ([3]uint64, error) {
	var result [3]uint64
	parts := macUpdateVersionPattern.FindStringSubmatch(version)
	if parts == nil {
		return result, fmt.Errorf("invalid macOS receiver version %q", version)
	}
	for i, part := range parts[1:] {
		value, err := strconv.ParseUint(part, 10, 32)
		if err != nil {
			return result, fmt.Errorf("invalid macOS receiver version %q", version)
		}
		result[i] = value
	}
	return result, nil
}

func verifyMacPackage(release macUpdateRelease, path string) error {
	file, err := os.Open(path)
	if err != nil {
		return err
	}
	defer file.Close()
	return verifyMacPackageFile(release, file)
}

func verifyMacPackageFile(release macUpdateRelease, file *os.File) error {
	stat, err := file.Stat()
	if err != nil {
		return err
	}
	if !stat.Mode().IsRegular() || stat.Size() != release.Size || stat.Size() <= 0 || stat.Size() > macUpdatePackageSizeLimit {
		return errors.New("update archive does not match signed size")
	}
	if _, err := file.Seek(0, io.SeekStart); err != nil {
		return err
	}
	hash := sha256.New()
	copied, err := io.Copy(hash, io.LimitReader(file, release.Size+1))
	if err != nil {
		return err
	}
	if copied != release.Size || hex.EncodeToString(hash.Sum(nil)) != release.SHA256 {
		return errors.New("update archive SHA-256 does not match the signed manifest")
	}
	_, err = file.Seek(0, io.SeekStart)
	return err
}

func readBoundedMacUpdateFile(source io.Reader, limit int64) ([]byte, error) {
	data, err := io.ReadAll(io.LimitReader(source, limit+1))
	if err != nil {
		return nil, err
	}
	if int64(len(data)) > limit {
		return nil, errors.New("update metadata is too large")
	}
	return data, nil
}

func storeMacUpdateFile(path string, source io.Reader, size int64) error {
	temp, err := os.CreateTemp(filepath.Dir(path), ".pending-*")
	if err != nil {
		return err
	}
	defer os.Remove(temp.Name())
	defer temp.Close()
	if err := copyMacUpdateFile(temp, source, size); err != nil {
		return err
	}
	if err := temp.Close(); err != nil {
		return err
	}
	return os.Rename(temp.Name(), path)
}

func copyMacUpdateFile(destination *os.File, source io.Reader, size int64) error {
	written, err := io.Copy(destination, io.LimitReader(source, size+1))
	if err != nil {
		return err
	}
	if written != size {
		return errors.New("update download length does not match its expected size")
	}
	return destination.Sync()
}
