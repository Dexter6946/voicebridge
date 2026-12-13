//go:build darwin

package main

import (
	"bytes"
	"errors"
	"os"
	"strings"
	"unsafe"

	"github.com/ebitengine/purego"
)

func openDesktop() (target desktop, err error) {
	defer func() {
		if recover() != nil {
			target = nil
			err = errors.New("无法加载 macOS 辅助功能接口。")
		}
	}()
	a := new(nativeAX)
	register := func(path string, symbols map[string]any) error {
		lib, err := purego.Dlopen(path, purego.RTLD_LAZY|purego.RTLD_LOCAL)
		if err != nil {
			return err
		}
		for symbol, fn := range symbols {
			purego.RegisterLibFunc(fn, lib, symbol)
		}
		return nil
	}
	if err = register("/System/Library/Frameworks/ApplicationServices.framework/ApplicationServices", map[string]any{
		"AXIsProcessTrusted": &a.trusted, "AXUIElementCreateSystemWide": &a.system, "AXUIElementCopyAttributeValue": &a.copyAttr,
		"AXUIElementSetAttributeValue": &a.setAttr, "AXUIElementIsAttributeSettable": &a.settable, "AXUIElementCopyActionNames": &a.actionNames,
		"AXUIElementPerformAction": &a.press, "AXUIElementGetPid": &a.pid, "AXUIElementSetMessagingTimeout": &a.timeout,
		"AXValueGetValue": &a.rangeValue, "AXValueCreate": &a.newRange, "AXUIElementGetTypeID": &a.elemID, "AXValueGetTypeID": &a.valueID,
	}); err != nil {
		return nil, err
	}
	if err = register("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation", map[string]any{
		"CFRelease": &a.release, "CFEqual": &a.equal, "CFGetTypeID": &a.typeID, "CFStringGetTypeID": &a.strID,
		"CFBooleanGetTypeID": &a.boolID, "CFArrayGetTypeID": &a.arrayID, "CFStringCreateWithBytes": &a.newString, "CFStringGetLength": &a.stringLen,
		"CFStringGetCString": &a.cString, "CFBooleanGetValue": &a.boolean, "CFArrayGetCount": &a.count, "CFArrayGetValueAtIndex": &a.at,
		"CFURLCreateFromFileSystemRepresentation": &a.fileURL, "CFBundleCreate": &a.bundle, "CFBundleGetIdentifier": &a.bundleID,
		"CFBundleCopyExecutableURL": &a.executableURL, "CFURLGetFileSystemRepresentation": &a.filePath,
	}); err != nil {
		return nil, err
	}
	if err = register("/usr/lib/libproc.dylib", map[string]any{"proc_pidpath": &a.pidPath, "proc_listpids": &a.listPIDs}); err != nil {
		return nil, err
	}
	return a, nil
}

func (a *nativeAX) runningAgents() []string {
	found := a.desktopRoots()
	running := []string{}
	for _, app := range desktopAgentBundles {
		if found[app.provider] != "" {
			running = append(running, app.provider)
			delete(found, app.provider)
		}
	}
	return running
}

func (a *nativeAX) desktopRoots() map[string]string {
	const (
		procUIDOnly = 4 // libproc's PROC_UID_ONLY lists only this user's processes.
		pidBytes    = 4 // Darwin pid_t is int32.
	)
	found := make(map[string]string, len(desktopAgentBundles))
	uid := uint32(os.Geteuid())
	size := a.listPIDs(procUIDOnly, uid, nil, 0)
	if size <= 0 {
		return found
	}
	pids := make([]int32, size/pidBytes+64)
	size = a.listPIDs(procUIDOnly, uid, &pids[0], int32(len(pids))*pidBytes)
	if size <= 0 || size > int32(len(pids))*pidBytes {
		return found
	}
	var buf [4096]byte
	for _, pid := range pids[:size/pidBytes] {
		if pid <= 0 {
			continue
		}
		n := a.pidPath(pid, &buf[0], uint32(len(buf)))
		if n <= 0 || int(n) > len(buf) {
			continue
		}
		executable := strings.TrimRight(string(buf[:n]), "\x00")
		provider, bundle := desktopAgentBundle(executable)
		if provider != "" && a.isMainBundleExecutable(bundle, executable) {
			if prior, exists := found[provider]; exists && prior != bundle {
				found[provider] = ""
			} else {
				found[provider] = bundle
			}
		}
	}
	return found
}

func (a *nativeAX) isMainBundleExecutable(bundle, executable string) bool {
	bundleBytes := []byte(bundle)
	url := a.fileURL(0, unsafe.SliceData(bundleBytes), int64(len(bundleBytes)), true)
	if url == 0 {
		return false
	}
	defer a.release(url)
	ref := a.bundle(0, url)
	if ref == 0 {
		return false
	}
	defer a.release(ref)
	mainURL := a.executableURL(ref)
	if mainURL == 0 {
		return false
	}
	defer a.release(mainURL)
	var buf [4096]byte
	if !a.filePath(mainURL, true, &buf[0], int64(len(buf))) {
		return false
	}
	end := bytes.IndexByte(buf[:], 0)
	return end > 0 && executable == string(buf[:end])
}
