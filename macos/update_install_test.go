package main

import (
	"archive/zip"
	"bytes"
	"debug/macho"
	"encoding/binary"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func testMacUpdateZIP(t *testing.T, include func(*zip.FileHeader) bool) []byte {
	t.Helper()
	out := new(bytes.Buffer)
	archive := zip.NewWriter(out)
	for path, mode := range macUpdateBundleFiles {
		header := &zip.FileHeader{Name: macUpdateAppName + "/" + path}
		header.SetMode(mode)
		if include != nil && !include(header) {
			continue
		}
		writer, err := archive.CreateHeader(header)
		if err != nil {
			t.Fatal(err)
		}
		var contents []byte
		switch path {
		case "Contents/Info.plist":
			contents = []byte(fmt.Sprintf(`<plist><dict>
				<key>CFBundleIdentifier</key><string>%s</string>
				<key>CFBundleExecutable</key><string>%s</string>
				<key>CFBundlePackageType</key><string>APPL</string>
				<key>CFBundleShortVersionString</key><string>0.2.13</string>
			</dict></plist>`, macUpdateBundleID, macUpdateExecutable))
		case "Contents/MacOS/VoiceBridge":
			for _, field := range []uint32{macho.Magic64, uint32(macho.CpuArm64), 0, uint32(macho.TypeExec), 0, 0, 0, 0} {
				contents = binary.LittleEndian.AppendUint32(contents, field)
			}
		default:
			contents = []byte(path)
		}
		if _, err := writer.Write(contents); err != nil {
			t.Fatal(err)
		}
	}
	if err := archive.Close(); err != nil {
		t.Fatal(err)
	}
	return out.Bytes()
}

func realMacUpdateTestDir(t *testing.T) string {
	t.Helper()
	root, err := filepath.EvalSymlinks(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	return root
}

func TestExtractMacUpdateBundle(t *testing.T) {
	data := testMacUpdateZIP(t, nil)
	bundle, err := extractMacUpdateArchive(bytes.NewReader(data), int64(len(data)), realMacUpdateTestDir(t))
	if err != nil {
		t.Fatal(err)
	}
	if _, err := validateMacUpdateBundle(bundle, "0.2.13", "arm64"); err != nil {
		t.Fatal(err)
	}
	if _, err := validateMacUpdateBundle(bundle, "0.2.13", "amd64"); err == nil {
		t.Fatal("accepted a package for a different architecture")
	}
	if _, err := validateMacUpdateBundle(bundle, "0.2.14", "arm64"); err == nil {
		t.Fatal("accepted a package with a mismatched version")
	}
	helper := filepath.Join(realMacUpdateTestDir(t), macUpdateAppName)
	if err := copyMacUpdateHelperBundle(bundle, helper); err != nil {
		t.Fatal(err)
	}
	for _, location := range []string{bundle, helper} {
		for _, name := range []string{macUpdateResourceSeal, macUpdateNotaryTicket} {
			got, err := os.ReadFile(filepath.Join(location, filepath.FromSlash(name)))
			if err != nil || string(got) != name {
				t.Fatalf("missing or changed signing data %q in %s: %q, %v", name, location, got, err)
			}
		}
	}
}

func TestRejectUnsafeMacUpdateArchives(t *testing.T) {
	for _, tc := range []struct {
		name   string
		change func(*zip.FileHeader) bool
	}{
		{"traversal", func(h *zip.FileHeader) bool { h.Name = macUpdateAppName + "/../outside"; return true }},
		{"symlink", func(h *zip.FileHeader) bool { h.SetMode(fs.ModeSymlink | 0777); return true }},
		{"duplicate entry", func(h *zip.FileHeader) bool { h.Name = macUpdateAppName + "/Contents/Info.plist"; return true }},
		{"missing notarization ticket", func(h *zip.FileHeader) bool { return h.Name != macUpdateAppName+"/"+macUpdateNotaryTicket }},
		{"legacy six-file ZIP", func(h *zip.FileHeader) bool { return !strings.HasSuffix(h.Name, "/CodeResources") }},
		{"extra AppleDouble metadata", func(h *zip.FileHeader) bool {
			if h.Name == macUpdateAppName+"/"+macUpdateNotaryTicket {
				h.Name = "__MACOSX/" + macUpdateAppName + "/Contents/._CodeResources"
			}
			return true
		}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			data := testMacUpdateZIP(t, tc.change)
			stage := realMacUpdateTestDir(t)
			if _, err := extractMacUpdateArchive(bytes.NewReader(data), int64(len(data)), stage); err == nil {
				t.Fatal("accepted an unsafe archive")
			}
			if _, err := os.Stat(filepath.Join(stage, "outside")); !os.IsNotExist(err) {
				t.Fatalf("unexpected file outside application bundle: %v", err)
			}
		})
	}
}
