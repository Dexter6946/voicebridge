//go:build darwin

package main

import (
	"context"
	"testing"
)

func TestDarwinFrameworkBindings(t *testing.T) {
	target, err := openDesktop()
	if err != nil {
		t.Fatal(err)
	}
	s := &axSession{nativeAX: target.(*nativeAX), keys: map[string]uintptr{}, ctx: context.Background()}
	defer s.close()
	for _, original := range []string{"", "输入😀"} {
		value, ok := s.text(s.str(original))
		if !ok || value != original {
			t.Fatal("CoreFoundation string roundtrip")
		}
	}
	want := axRange{Location: 2, Length: 3}
	v := s.own(s.newRange(4, &want))
	var got axRange
	if v == 0 || s.typeID(v) != s.valueID() || !s.rangeValue(v, 4, &got) || got != want {
		t.Fatal("ApplicationServices CFRange roundtrip")
	}
}
