//go:build darwin

package main

import (
	"errors"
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
	}); err != nil {
		return nil, err
	}
	if err = register("/usr/lib/libproc.dylib", map[string]any{"proc_pidpath": &a.pidPath}); err != nil {
		return nil, err
	}
	return a, nil
}
