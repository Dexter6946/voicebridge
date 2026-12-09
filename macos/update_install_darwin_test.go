package main

import (
	"errors"
	"os"
	"path/filepath"
	"testing"

	"golang.org/x/sys/unix"
)

func TestMacUpdateBundleLock(t *testing.T) {
	cache := filepath.Join(realMacUpdateTestDir(t), "cache")
	shared, err := openMacUpdateBundleLock(cache, false)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = shared.Close() })
	if exclusive, err := openMacUpdateBundleLock(cache, true); !errors.Is(err, unix.EWOULDBLOCK) {
		if exclusive != nil {
			exclusive.Close()
		}
		t.Fatalf("installer did not respect a running receiver: %v", err)
	}
	if err := shared.Close(); err != nil {
		t.Fatal(err)
	}
	exclusive, err := openMacUpdateBundleLock(cache, true)
	if err != nil {
		t.Fatal(err)
	}
	defer exclusive.Close()
	if release, err := holdMacBundleRunLock("", cache); !errors.Is(err, errStaleMacBundle) {
		if release != nil {
			release()
		}
		t.Fatalf("receiver reopening was not deferred during installation: %v", err)
	}
}

func TestMacUpdateAtomicBundleSwap(t *testing.T) {
	root := realMacUpdateTestDir(t)
	installed := filepath.Join(root, macUpdateAppName)
	staged := filepath.Join(root, "stage", macUpdateAppName)
	for bundle, content := range map[string]string{installed: "old", staged: "new"} {
		if err := os.MkdirAll(bundle, 0700); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(bundle, "marker"), []byte(content), 0600); err != nil {
			t.Fatal(err)
		}
	}
	old, err := os.Stat(installed)
	if err != nil {
		t.Fatal(err)
	}
	if err := atomicSwapMacUpdate(staged, installed, old); err != nil {
		t.Fatal(err)
	}
	for bundle, want := range map[string]string{installed: "new", staged: "old"} {
		content, err := os.ReadFile(filepath.Join(bundle, "marker"))
		if err != nil || string(content) != want {
			t.Fatalf("bundle swap did not preserve both versions at %s: %q, %v", bundle, content, err)
		}
	}
	if err := atomicSwapMacUpdate(staged, installed, old); err == nil {
		t.Fatal("swapped a bundle that no longer matched the expected original")
	}
	if err := atomicSwapMacUpdate(staged, installed, nil); err != nil {
		t.Fatal(err)
	}
	if restored, err := os.Stat(installed); err != nil || !os.SameFile(restored, old) {
		t.Fatalf("rollback did not restore the original bundle identity: %v", err)
	}
}
