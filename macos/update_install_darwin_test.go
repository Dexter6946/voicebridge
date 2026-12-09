package main

import (
	"bytes"
	"errors"
	"os"
	"os/exec"
	"path/filepath"
	"testing"

	"golang.org/x/sys/unix"
)

func TestMacUpdateRejectsAdHocSigning(t *testing.T) {
	archive := testMacUpdateZIP(t, nil)
	bundle, err := extractMacUpdateArchive(bytes.NewReader(archive), int64(len(archive)), realMacUpdateTestDir(t))
	if err != nil {
		t.Fatal(err)
	}
	for _, path := range []string{macUpdateResourceSeal, macUpdateNotaryTicket} {
		if err := os.Remove(filepath.Join(bundle, filepath.FromSlash(path))); err != nil {
			t.Fatal(err)
		}
	}
	self, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	program, err := os.ReadFile(self)
	if err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(macUpdateBundleExecutable(bundle), program, 0755); err != nil {
		t.Fatal(err)
	}
	if output, err := exec.Command("/usr/bin/codesign", "--force", "--sign", "-", bundle).CombinedOutput(); err != nil {
		t.Fatalf("sign test bundle ad hoc: %v %s", err, output)
	}
	if output, err := exec.Command("/usr/bin/codesign", "--verify", "--deep", "--strict", bundle).CombinedOutput(); err != nil {
		t.Fatalf("test bundle does not have a valid ad hoc signature: %v %s", err, output)
	}
	if err := verifyMacDeveloperID(bundle); err == nil {
		t.Fatal("accepted a valid ad hoc signature as Developer ID")
	}
}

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
