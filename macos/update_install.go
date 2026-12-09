package main

import (
	"archive/zip"
	"debug/macho"
	"encoding/xml"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"os"
	"path/filepath"
	"strings"
)

const (
	macUpdateAppName       = "VibeVoidge.app"
	macUpdateBundleID      = "com.yuyin.voicebridge.mac"
	macUpdateExecutable    = "VoiceBridge"
	macUpdateResourceSeal  = "Contents/_CodeSignature/CodeResources"
	macUpdateNotaryTicket  = "Contents/CodeResources"
	maxMacUpdatePlistBytes = 64 << 10
	maxMacExpandedBytes    = 256 << 20
)

var errStaleMacBundle = errors.New("接收端正在切换版本，请重新打开 Vibe 声桥。")

var macUpdateBundleFiles = map[string]fs.FileMode{
	"Contents/Info.plist":                        0644,
	"Contents/MacOS/VoiceBridge":                 0755,
	"Contents/Resources/VoiceBridge.icns":        0644,
	"Contents/Resources/LICENSE.txt":             0644,
	"Contents/Resources/THIRD_PARTY_NOTICES.txt": 0644,
	"Contents/Resources/LICENSE-Go.txt":          0644,
	macUpdateResourceSeal:                        0644,
	macUpdateNotaryTicket:                        0644,
}

func macUpdateBundleExecutable(bundle string) string {
	return filepath.Join(bundle, "Contents", "MacOS", macUpdateExecutable)
}

func regularMacBundle(path string) (fs.FileInfo, error) {
	if !filepath.IsAbs(path) || !strings.EqualFold(filepath.Ext(path), ".app") ||
		strings.Contains(filepath.ToSlash(path), "/AppTranslocation/") {
		return nil, errors.New("请把 VibeVoidge.app 安装到可写的「应用程序」目录后再更新。")
	}
	canonical, err := filepath.EvalSymlinks(path)
	if err != nil {
		return nil, err
	}
	if canonical != path {
		return nil, errors.New("应用位置包含符号链接，请从接收端实际安装目录打开。")
	}
	info, err := os.Lstat(path)
	if err != nil {
		return nil, err
	}
	if !info.IsDir() {
		return nil, errors.New("接收端安装位置不是应用目录。")
	}
	return info, nil
}

func macUpdateBundleVersion(bundle string) (string, error) {
	infoPath := filepath.Join(bundle, "Contents", "Info.plist")
	resolved, err := filepath.EvalSymlinks(infoPath)
	if err != nil {
		return "", err
	}
	if resolved != infoPath {
		return "", errors.New("应用描述文件不能使用符号链接。")
	}
	file, err := os.Open(infoPath)
	if err != nil {
		return "", err
	}
	defer file.Close()
	info, err := file.Stat()
	if err != nil || !info.Mode().IsRegular() || info.Size() > maxMacUpdatePlistBytes {
		return "", errors.New("无效的 macOS 应用描述文件。")
	}
	var plist struct {
		XMLName xml.Name `xml:"plist"`
		Dict    struct {
			Fields []struct {
				XMLName xml.Name
				Text    string `xml:",chardata"`
			} `xml:",any"`
		} `xml:"dict"`
	}
	if err := xml.NewDecoder(io.LimitReader(file, maxMacUpdatePlistBytes+1)).Decode(&plist); err != nil {
		return "", err
	}
	fields := plist.Dict.Fields
	values := map[string]string{}
	for i := 0; i < len(fields); i += 2 {
		if i+1 >= len(fields) || fields[i].XMLName.Local != "key" {
			return "", errors.New("无效的 macOS 应用描述文件。")
		}
		key := fields[i].Text
		switch key {
		case "CFBundleIdentifier", "CFBundleExecutable", "CFBundlePackageType", "CFBundleShortVersionString":
			if _, exists := values[key]; exists || fields[i+1].XMLName.Local != "string" {
				return "", errors.New("应用描述文件包含重复或无效的标识。")
			}
			values[key] = strings.TrimSpace(fields[i+1].Text)
		}
	}
	if values["CFBundleIdentifier"] != macUpdateBundleID || values["CFBundleExecutable"] != macUpdateExecutable ||
		values["CFBundlePackageType"] != "APPL" || values["CFBundleShortVersionString"] == "" {
		return "", errors.New("应用包与 Vibe 声桥接收端不匹配。")
	}
	return values["CFBundleShortVersionString"], nil
}

func validateMacUpdateBundle(bundle, expectedVersion, arch string) (fs.FileInfo, error) {
	info, err := regularMacBundle(bundle)
	if err != nil {
		return nil, err
	}
	actual, err := macUpdateBundleVersion(bundle)
	if err != nil {
		return nil, err
	}
	if actual != expectedVersion {
		return nil, fmt.Errorf("应用包版本与预期版本 %s 不一致。", expectedVersion)
	}
	bin := macUpdateBundleExecutable(bundle)
	path, err := filepath.EvalSymlinks(bin)
	if err != nil {
		return nil, err
	}
	if path != bin {
		return nil, errors.New("接收端程序不能使用符号链接。")
	}
	program, err := os.Stat(bin)
	if err != nil || !program.Mode().IsRegular() {
		return nil, errors.New("应用包缺少接收端程序。")
	}
	file, err := macho.Open(bin)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	var cpu macho.Cpu
	switch arch {
	case "amd64":
		cpu = macho.CpuAmd64
	case "arm64":
		cpu = macho.CpuArm64
	default:
		return nil, errors.New("当前 Mac 芯片架构不受支持。")
	}
	if file.Magic != macho.Magic64 || file.Cpu != cpu || file.Type != macho.TypeExec {
		return nil, errors.New("更新包程序的 Mac 芯片架构不匹配。")
	}
	return info, nil
}

func extractMacUpdateArchive(input io.ReaderAt, size int64, stage string) (string, error) {
	archive, err := zip.NewReader(input, size)
	if err != nil {
		return "", err
	}
	if len(archive.File) != len(macUpdateBundleFiles) {
		return "", errors.New("更新包未包含完整的接收端应用。")
	}
	bundle := filepath.Join(stage, macUpdateAppName)
	seen := map[string]bool{}
	var total uint64
	for _, entry := range archive.File {
		path, ok := strings.CutPrefix(entry.Name, macUpdateAppName+"/")
		mode, allowed := macUpdateBundleFiles[path]
		if !ok || !allowed || seen[path] || !entry.Mode().IsRegular() || entry.UncompressedSize64 == 0 ||
			entry.UncompressedSize64 > maxMacExpandedBytes-total ||
			(path == "Contents/Info.plist" && entry.UncompressedSize64 > maxMacUpdatePlistBytes) {
			return "", errors.New("更新包内含有无效文件或解压大小超出限制。")
		}
		seen[path] = true
		total += entry.UncompressedSize64
		if err := writeMacUpdateEntry(entry, filepath.Join(bundle, filepath.FromSlash(path)), mode); err != nil {
			return "", err
		}
	}
	return bundle, nil
}

func writeMacUpdateEntry(entry *zip.File, path string, mode fs.FileMode) error {
	src, err := entry.Open()
	if err != nil {
		return err
	}
	defer src.Close()
	return writeMacBundleFile(path, src, int64(entry.UncompressedSize64), mode)
}

func copyMacUpdateHelperBundle(source, destination string) error {
	remaining := int64(maxMacExpandedBytes)
	for name, mode := range macUpdateBundleFiles {
		relative := filepath.FromSlash(name)
		file := filepath.Join(source, relative)
		actual, err := filepath.EvalSymlinks(file)
		if err != nil {
			return err
		}
		if actual != file {
			return errors.New("接收端应用文件不能使用符号链接。")
		}
		size, err := copyMacUpdateBundleFile(file, filepath.Join(destination, relative), mode, remaining)
		if err != nil {
			return err
		}
		remaining -= size
	}
	return nil
}

func copyMacUpdateBundleFile(source, destination string, mode fs.FileMode, limit int64) (int64, error) {
	info, err := os.Lstat(source)
	if err != nil {
		return 0, err
	}
	if !info.Mode().IsRegular() || info.Size() <= 0 || info.Size() > limit {
		return 0, errors.New("接收端应用文件无效或大小超出限制。")
	}
	file, err := os.Open(source)
	if err != nil {
		return 0, err
	}
	defer file.Close()
	opened, err := file.Stat()
	if err != nil {
		return 0, err
	}
	if !os.SameFile(info, opened) {
		return 0, errors.New("接收端应用文件在读取时发生变化。")
	}
	return info.Size(), writeMacBundleFile(destination, file, info.Size(), mode)
}

func writeMacBundleFile(path string, source io.Reader, size int64, mode fs.FileMode) error {
	if err := os.MkdirAll(filepath.Dir(path), 0755); err != nil {
		return err
	}
	dst, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, mode)
	if err != nil {
		return err
	}
	defer dst.Close()
	written, err := io.Copy(dst, io.LimitReader(source, size+1))
	if err != nil {
		return err
	}
	if written != size {
		return errors.New("更新包文件解压长度不符。")
	}
	if err := dst.Chmod(mode); err != nil {
		return err
	}
	return dst.Sync()
}
