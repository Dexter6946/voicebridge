package main

import (
	"context"
	"strings"
	"testing"
	"unicode/utf16"
	"unsafe"
)

// Darwin AX is reached through the function table. These deterministic objects
// exercise the production focus, selection, ancestry and AXPress decisions.
type axFixture struct {
	api              *nativeAX
	objects          map[uintptr]any
	attrs            map[uintptr]map[string]uintptr
	next             uintptr
	front            uintptr
	writes, presses  int
	switchAfterWrite bool
}

func (f *axFixture) put(v any) uintptr { f.next++; f.objects[f.next] = v; return f.next }
func fixture() *axFixture {
	f := &axFixture{api: &nativeAX{}, objects: map[uintptr]any{}, attrs: map[uintptr]map[string]uintptr{}, next: 50, front: 3}
	a := f.api
	a.trusted = func() bool { return true }
	a.system = func() uintptr { return 1 }
	a.release = func(uintptr) {}
	a.equal = func(x, y uintptr) bool { return x == y }
	a.timeout = func(uintptr, float32) int32 { return 0 }
	a.pid = func(_ uintptr, p *int32) int32 { *p = 77; return 0 }
	a.strID = func() uintptr { return 11 }
	a.boolID = func() uintptr { return 12 }
	a.arrayID = func() uintptr { return 13 }
	a.valueID = func() uintptr { return 14 }
	a.typeID = func(v uintptr) uintptr {
		switch f.objects[v].(type) {
		case string:
			return 11
		case bool:
			return 12
		case []uintptr:
			return 13
		case axRange:
			return 14
		}
		return 0
	}
	a.newString = func(_ uintptr, p *byte, n int64, _ uint32, _ bool) uintptr { return f.put(string(unsafe.Slice(p, n))) }
	a.stringLen = func(v uintptr) int64 { return int64(len(utf16.Encode([]rune(f.objects[v].(string))))) }
	a.cString = func(v uintptr, p *byte, n int64, _ uint32) bool {
		b := unsafe.Slice(p, n)
		ncopy := copy(b, f.objects[v].(string))
		b[ncopy] = 0
		return true
	}
	a.boolean = func(v uintptr) bool { return f.objects[v].(bool) }
	a.count = func(v uintptr) int64 { return int64(len(f.objects[v].([]uintptr))) }
	a.at = func(v uintptr, i int64) uintptr { return f.objects[v].([]uintptr)[i] }
	a.rangeValue = func(v uintptr, _ int32, r *axRange) bool { *r = f.objects[v].(axRange); return true }
	a.newRange = func(_ int32, r *axRange) uintptr { return f.put(*r) }
	a.pidPath = func(_ int32, p *byte, n uint32) int32 {
		return int32(copy(unsafe.Slice(p, n), "/Applications/Codex.app/Contents/MacOS/Codex"))
	}
	a.fileURL = func(uintptr, *byte, int64, bool) uintptr { return 1 }
	a.bundle = func(uintptr, uintptr) uintptr { return 1 }
	a.bundleID = func(uintptr) uintptr { return f.put("com.openai.codex") }
	f.attrs[1] = map[string]uintptr{"AXFocusedApplication": 2}
	f.attrs[2] = map[string]uintptr{"AXFocusedWindow": 6}
	f.attrs[3] = map[string]uintptr{"AXRole": f.put("AXTextArea"), "AXEnabled": f.put(true), "AXValue": f.put(""), "AXSelectedTextRange": f.put(axRange{}), "AXParent": 4}
	f.attrs[4] = map[string]uintptr{"AXRole": f.put("AXGroup"), "AXIdentifier": f.put("chat-composer"), "AXChildren": f.put([]uintptr{3, 5}), "AXParent": 6}
	f.attrs[5] = map[string]uintptr{"AXRole": f.put("AXButton"), "AXTitle": f.put("Send"), "AXEnabled": f.put(true), "AXParent": 4}
	f.attrs[6] = map[string]uintptr{"AXRole": f.put("AXWindow")}
	a.copyAttr = func(e, k uintptr, out *uintptr) int32 {
		name := f.objects[k].(string)
		if e == 1 && name == "AXFocusedUIElement" {
			*out = f.front
			return 0
		}
		*out = f.attrs[e][name]
		if *out == 0 {
			return -1
		}
		return 0
	}
	a.settable = func(_ uintptr, _ uintptr, ok *uint8) int32 { *ok = 1; return 0 }
	a.setAttr = func(e, k, v uintptr) int32 {
		if e != 3 || f.objects[k] != "AXSelectedText" {
			return -1
		}
		f.writes++
		old := utf16.Encode([]rune(f.objects[f.attrs[3]["AXValue"]].(string)))
		r := f.objects[f.attrs[3]["AXSelectedTextRange"]].(axRange)
		text := string(utf16.Decode(old[:r.Location])) + f.objects[v].(string) + string(utf16.Decode(old[r.Location+r.Length:]))
		f.attrs[3]["AXValue"] = f.put(text)
		if f.switchAfterWrite {
			f.front = 9
		}
		return 0
	}
	a.actionNames = func(e uintptr, v *uintptr) int32 { *v = f.put([]uintptr{f.put("AXPress")}); return 0 }
	a.press = func(e, k uintptr) int32 {
		if e != 5 || f.objects[k] != "AXPress" {
			return -1
		}
		f.presses++
		return 0
	}
	return f
}
func TestAXDraftSelectionAndSubmit(t *testing.T) {
	f := fixture()
	f.attrs[3]["AXValue"] = f.put("a😀z")
	f.attrs[3]["AXSelectedTextRange"] = f.put(axRange{1, 2})
	if reply := f.api.insert(context.Background(), "中", false); reply.status != 200 || f.objects[f.attrs[3]["AXValue"]] != "a中z" || f.presses != 0 {
		t.Fatal("plain AX replacement", reply)
	}
	f = fixture()
	r := f.api.insert(context.Background(), "提问", true)
	if r.status != 200 || !r.body.Submitted || f.writes != 1 || f.presses != 1 {
		t.Fatal("positive AX readback with own button", r)
	}
}
func TestAXRefusals(t *testing.T) {
	for _, kind := range []string{"already typed", "terminal", "secure", "other app", "unknown editor", "missing approval", "changed focus", "wrong button", "detached button", "multiple buttons"} {
		t.Run(kind, func(t *testing.T) {
			f := fixture()
			after := false
			switch kind {
			case "already typed":
				f.attrs[3]["AXValue"] = f.put("my unsent text")
			case "terminal":
				f.attrs[4]["AXDescription"] = f.put("xterm")
			case "secure":
				f.attrs[3]["AXSubrole"] = f.put("AXSecureTextField")
			case "other app":
				f.api.bundleID = func(uintptr) uintptr { return f.put("com.apple.Terminal") }
			case "unknown editor":
				delete(f.attrs[4], "AXIdentifier")
			case "missing approval":
				f.api.trusted = func() bool { return false }
			case "changed focus":
				f.switchAfterWrite = true
				after = true
			case "wrong button":
				f.attrs[5]["AXTitle"] = f.put("Send feedback")
				after = true
			case "detached button":
				f.attrs[5]["AXParent"] = 6
				after = true
			case "multiple buttons":
				f.attrs[4]["AXChildren"] = f.put([]uintptr{3, 5, 5})
				after = true
			}
			r := f.api.insert(context.Background(), "hello", true)
			if f.presses != 0 || r.body.Submitted || (!after && (r.status != 409 || f.writes != 0)) || (after && (r.status != 502 || f.writes != 1)) {
				t.Fatal(kind, r, f.writes, f.presses)
			}
		})
	}
	if sendName("Send " + strings.Repeat("other", 2)) {
		t.Fatal("non-exact button accepted")
	}
}
