// Command package builds and bundles the macOS app from macos/ on any Go host.
package main

import (
	"archive/zip"
	"bytes"
	"debug/macho"
	"encoding/binary"
	"errors"
	"flag"
	"fmt"
	"image/png"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"slices"
	"strings"
)

func main() {
	output := flag.String("out", "../dist", "directory for the two macOS ZIPs")
	flag.Parse()
	if err := run(*output); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func run(output string) error {
	if err := os.MkdirAll(output, 0755); err != nil {
		return err
	}
	plist, err := os.ReadFile("Info.plist")
	if err != nil {
		return err
	}
	icon, err := appIcon("../harmony/AppScope/resources/base/media/app_icon.png")
	if err != nil {
		return err
	}
	license, err := os.ReadFile("../LICENSE")
	if err != nil {
		return err
	}
	notices, err := os.ReadFile("THIRD_PARTY_NOTICES.txt")
	if err != nil {
		return err
	}
	runtimeLicense, err := os.ReadFile(filepath.Join(runtime.GOROOT(), "LICENSE"))
	if err != nil {
		return err
	}
	tmp, err := os.MkdirTemp("", "voicebridge-macos-")
	if err != nil {
		return err
	}
	defer os.RemoveAll(tmp)
	for _, arch := range []string{"arm64", "amd64"} {
		binaryPath := filepath.Join(tmp, "VoiceBridge-"+arch)
		if err := compile(arch, binaryPath); err != nil {
			return err
		}
		path := filepath.Join(output, "VoiceBridge-0.2.1-macos-"+arch+".zip")
		if err := appZip(path, binaryPath, plist, icon, license, notices, runtimeLicense); err != nil {
			return err
		}
		fmt.Println(path)
	}
	return nil
}

func compile(arch, path string) error {
	goName := "go"
	if runtime.GOOS == "windows" {
		goName += ".exe"
	}
	cmd := exec.Command(filepath.Join(runtime.GOROOT(), "bin", goName), "build", "-trimpath", "-ldflags=-s -w", "-o", path, ".")
	env := slices.DeleteFunc(os.Environ(), func(value string) bool {
		key, _, _ := strings.Cut(strings.ToUpper(value), "=")
		return key == "GOOS" || key == "GOARCH" || key == "CGO_ENABLED"
	})
	cmd.Env = append(env, "GOOS=darwin", "GOARCH="+arch, "CGO_ENABLED=0")
	cmd.Stdout, cmd.Stderr = os.Stdout, os.Stderr
	if err := cmd.Run(); err != nil {
		return fmt.Errorf("build macOS %s: %w", arch, err)
	}
	file, err := macho.Open(path)
	if err != nil {
		return err
	}
	defer file.Close()
	want := macho.CpuArm64
	if arch == "amd64" {
		want = macho.CpuAmd64
	}
	if file.Cpu != want || file.Type != macho.TypeExec {
		return fmt.Errorf("unexpected binary type or CPU in %s", path)
	}
	return nil
}

func appIcon(path string) ([]byte, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	config, err := png.DecodeConfig(bytes.NewReader(data))
	if err != nil || config.Width != 512 || config.Height != 512 {
		return nil, errors.New("expected a 512 × 512 shared app icon")
	}
	buf := bytes.NewBuffer(make([]byte, 0, 16+len(data)))
	buf.WriteString("icns")
	buf.Write(binary.BigEndian.AppendUint32(nil, uint32(16+len(data))))
	buf.WriteString("ic09")
	buf.Write(binary.BigEndian.AppendUint32(nil, uint32(8+len(data))))
	buf.Write(data)
	return buf.Bytes(), nil
}

func appZip(path, binaryPath string, plist, icon, license, notices, runtimeLicense []byte) error {
	file, err := os.CreateTemp(filepath.Dir(path), ".voicebridge-*.zip")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	defer file.Close()
	archive := zip.NewWriter(file)
	const app = "VoiceBridge.app/Contents/"
	entries := []struct {
		name string
		data []byte
	}{
		{app + "Info.plist", plist},
		{app + "Resources/VoiceBridge.icns", icon},
		{app + "Resources/LICENSE.txt", license},
		{app + "Resources/THIRD_PARTY_NOTICES.txt", notices},
		{app + "Resources/LICENSE-Go.txt", runtimeLicense},
	}
	for _, entry := range entries {
		if err := writeZipEntry(archive, entry.name, 0644, bytes.NewReader(entry.data)); err != nil {
			return err
		}
	}
	binary, err := os.Open(binaryPath)
	if err != nil {
		return err
	}
	defer binary.Close()
	if err := writeZipEntry(archive, app+"MacOS/VoiceBridge", 0755, binary); err != nil {
		return err
	}
	if err := archive.Close(); err != nil {
		return err
	}
	if err := file.Close(); err != nil {
		return err
	}
	return os.Rename(file.Name(), path)
}

func writeZipEntry(archive *zip.Writer, name string, mode os.FileMode, data io.Reader) error {
	header := zip.FileHeader{Name: name, Method: zip.Deflate}
	header.SetMode(mode)
	entry, err := archive.CreateHeader(&header)
	if err != nil {
		return err
	}
	_, err = io.Copy(entry, data)
	return err
}
