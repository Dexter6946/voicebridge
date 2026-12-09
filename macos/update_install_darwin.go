package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"syscall"
	"time"

	"golang.org/x/sys/unix"
)

const (
	macInstallMode            = "--install-mac-update"
	macInstallHelperPrefix    = "install-helper-"
	macInstallProblemFile     = "install-error.txt"
	macDeveloperIDRequirement = `anchor apple generic and identifier "` + macUpdateBundleID +
		`" and certificate 1[field.1.2.840.113635.100.6.2.6] exists and certificate leaf[field.1.2.840.113635.100.6.1.13] exists`
)

// Keep this end open until the receiver process exits. The helper cannot install before EOF.
var macInstallParentSignal *os.File

func macBundlePath() (string, error) {
	bin, err := os.Executable()
	if err != nil {
		return "", err
	}
	bundle := filepath.Dir(filepath.Dir(filepath.Dir(bin)))
	if macUpdateBundleExecutable(bundle) != bin {
		return "", errors.New("请从 VibeVoidge.app 启动接收端以使用自动更新。")
	}
	if _, err := regularMacBundle(bundle); err != nil {
		return "", err
	}
	return bundle, nil
}

func macUpdateCacheReady(cache string) error {
	if err := os.MkdirAll(cache, 0700); err != nil {
		return err
	}
	info, err := os.Lstat(cache)
	if err != nil {
		return err
	}
	stat, ok := info.Sys().(*syscall.Stat_t)
	if !ok || !info.IsDir() || info.Mode().Perm()&0077 != 0 || stat.Uid != uint32(os.Geteuid()) {
		return errors.New("接收端更新目录必须是当前用户的私有目录。")
	}
	return nil
}

func openMacUpdateBundleLock(cache string, exclusive bool) (*os.File, error) {
	if err := macUpdateCacheReady(cache); err != nil {
		return nil, err
	}
	path := filepath.Join(cache, "bundle.lock")
	fd, err := unix.Open(path, unix.O_RDWR|unix.O_CREAT|unix.O_NOFOLLOW|unix.O_CLOEXEC, 0600)
	if err != nil {
		return nil, err
	}
	file := os.NewFile(uintptr(fd), path)
	info, err := file.Stat()
	if err != nil {
		file.Close()
		return nil, err
	}
	stat, ok := info.Sys().(*syscall.Stat_t)
	if !ok || !info.Mode().IsRegular() || info.Mode().Perm()&0077 != 0 || stat.Uid != uint32(os.Geteuid()) {
		file.Close()
		return nil, errors.New("无效的接收端更新锁。")
	}
	lock := unix.LOCK_SH
	if exclusive {
		lock = unix.LOCK_EX
	}
	if err := unix.Flock(fd, lock|unix.LOCK_NB); err != nil {
		file.Close()
		return nil, err
	}
	return file, nil
}

func holdMacBundleRunLock(bundle, cache string) (func(), error) {
	lock, err := openMacUpdateBundleLock(cache, false)
	if errors.Is(err, unix.EWOULDBLOCK) {
		return nil, errStaleMacBundle
	}
	if err != nil {
		return nil, err
	}
	actual, err := macUpdateBundleVersion(bundle)
	if err != nil || actual != version {
		lock.Close()
		return nil, errStaleMacBundle
	}
	return func() { _ = lock.Close() }, nil
}

func launchMacUpdate(bundle, cache string) error {
	if macInstallParentSignal != nil {
		return errors.New("接收端更新安装进程已启动。")
	}
	current, err := macBundlePath()
	if err != nil {
		return err
	}
	expectedCache, err := macReceiverUpdateCache(bundle)
	if err != nil || current != bundle || expectedCache != cache {
		return errors.New("更新安装路径与当前接收端不匹配。")
	}
	if err := macUpdateCacheReady(cache); err != nil {
		return err
	}
	helperDir, err := os.MkdirTemp(cache, macInstallHelperPrefix)
	if err != nil {
		return err
	}
	helperBundle := filepath.Join(helperDir, macUpdateAppName)
	helper := macUpdateBundleExecutable(helperBundle)
	launched := false
	defer func() {
		if !launched {
			_ = os.RemoveAll(helperDir)
		}
	}()
	// Preserve the bundle around the helper executable so macOS can validate its sealed resources.
	if err := copyMacUpdateHelperBundle(bundle, helperBundle); err != nil {
		err = fmt.Errorf("无法复制完整的接收端应用以启动更新：%w", err)
		recordMacInstallProblem(cache, err)
		return err
	}
	if err := verifyMacDeveloperID(helperBundle); err != nil {
		recordMacInstallProblem(cache, err)
		return err
	}
	readEnd, writeEnd, err := os.Pipe()
	if err != nil {
		return err
	}
	defer readEnd.Close()
	defer func() {
		if !launched {
			_ = writeEnd.Close()
		}
	}()
	cmd := exec.Command(helper, macInstallMode, bundle, cache, strconv.Itoa(os.Getpid()))
	cmd.Dir = helperDir
	cmd.ExtraFiles = []*os.File{readEnd}
	cmd.SysProcAttr = &syscall.SysProcAttr{Setsid: true}
	if err := cmd.Start(); err != nil {
		return err
	}
	if _, err := writeEnd.Write([]byte{'V'}); err != nil {
		_ = cmd.Process.Kill()
		_ = cmd.Wait()
		return err
	}
	_ = cmd.Process.Release()
	macInstallParentSignal = writeEnd
	launched = true
	return nil
}

func verifyMacDeveloperID(bundle string) error {
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	output, err := exec.CommandContext(ctx, "/usr/bin/codesign", "--verify", "--deep", "--strict",
		"-R="+macDeveloperIDRequirement, bundle).CombinedOutput()
	if err == nil {
		return nil
	}
	detail := strings.TrimSpace(string(output))
	if detail == "" {
		return fmt.Errorf("无法验证接收端的 Developer ID 签名：%w", err)
	}
	return fmt.Errorf("接收端的 Developer ID 签名未通过验证：%s", detail)
}

func handleMacUpdateInstall(args []string) (bool, error) {
	if len(args) == 0 || args[0] != macInstallMode {
		return false, nil
	}
	if len(args) != 4 {
		return true, errors.New("无效的接收端更新参数。")
	}
	bundle, cache := args[1], args[2]
	pid, pidErr := strconv.Atoi(args[3])
	expectedCache, cacheErr := macReceiverUpdateCache(bundle)
	helper, helperErr := os.Executable()
	helperBundle := filepath.Dir(filepath.Dir(filepath.Dir(helper)))
	helperDir := filepath.Dir(helperBundle)
	if pidErr != nil || pid < 2 || cacheErr != nil || expectedCache != cache || helperErr != nil ||
		filepath.Dir(helperDir) != cache || !strings.HasPrefix(filepath.Base(helperDir), macInstallHelperPrefix) ||
		filepath.Base(helperBundle) != macUpdateAppName || helper != macUpdateBundleExecutable(helperBundle) {
		return true, errors.New("无法验证接收端更新进程。")
	}
	if err := macUpdateCacheReady(cache); err != nil {
		return true, err
	}
	defer os.RemoveAll(helperDir)
	if err := waitForMacUpdateParent(pid); err != nil {
		recordMacInstallProblem(cache, err)
		return true, err
	}
	err := installMacUpdate(bundle, cache)
	if err != nil {
		recordMacInstallProblem(cache, err)
	} else {
		_ = os.Remove(filepath.Join(cache, macInstallProblemFile))
	}
	return true, err
}

func waitForMacUpdateParent(pid int) error {
	const signalFD = 3
	if err := unix.SetNonblock(signalFD, true); err != nil {
		return err
	}
	signal := os.NewFile(signalFD, "receiver exit")
	defer signal.Close()
	deadline := time.Now().Add(30 * time.Second)
	if err := signal.SetReadDeadline(deadline); err != nil {
		return err
	}
	marker, err := io.ReadAll(io.LimitReader(signal, 2))
	if err != nil || string(marker) != "V" {
		return errors.New("未能确认接收端已正常退出，已推迟安装。")
	}
	for time.Now().Before(deadline) {
		err := unix.Kill(pid, 0)
		if errors.Is(err, unix.ESRCH) {
			return nil
		}
		if err != nil && !errors.Is(err, unix.EPERM) {
			return err
		}
		time.Sleep(50 * time.Millisecond)
	}
	return errors.New("接收端仍在退出，已推迟安装。")
}

func installMacUpdate(bundle, cache string) error {
	lock, err := openMacUpdateBundleLock(cache, true)
	if errors.Is(err, unix.EWOULDBLOCK) {
		return errors.New("接收端已重新打开，更新将在下次退出时重试。")
	}
	if err != nil {
		return err
	}
	defer lock.Close()
	installed, err := validateMacUpdateBundle(bundle, version, runtime.GOARCH)
	if err != nil {
		return err
	}
	release, err := readMacPending(cache, version, runtime.GOARCH)
	if err != nil {
		return err
	}
	packageFile, err := os.Open(release.packagePath(cache))
	if err != nil {
		return err
	}
	defer packageFile.Close()
	if err := verifyMacPackageFile(release, packageFile); err != nil {
		return err
	}
	stage, err := os.MkdirTemp(filepath.Dir(bundle), ".vibevoidge-update-")
	if err != nil {
		return fmt.Errorf("无法在安装目录写入更新，请检查该目录的权限：%w", err)
	}
	preserveBackup := false
	defer func() {
		if !preserveBackup {
			_ = os.RemoveAll(stage)
		}
	}()
	stagedBundle, err := extractMacUpdateArchive(packageFile, release.Size, stage)
	if err != nil {
		return err
	}
	if _, err := validateMacUpdateBundle(stagedBundle, release.Version, release.Arch); err != nil {
		return err
	}
	if err := verifyMacDeveloperID(stagedBundle); err != nil {
		return err
	}
	if err := atomicSwapMacUpdate(stagedBundle, bundle, installed); err != nil {
		return fmt.Errorf("无法替换接收端应用，旧版本仍可使用：%w", err)
	}
	if _, err := validateMacUpdateBundle(bundle, release.Version, release.Arch); err != nil {
		if rollbackErr := atomicSwapMacUpdate(stagedBundle, bundle, nil); rollbackErr != nil {
			preserveBackup = true
			return fmt.Errorf("无法自动恢复原接收端。原应用保留在 %s：%w", stagedBundle, errors.Join(err, rollbackErr))
		}
		return fmt.Errorf("更新检查失败，已恢复原接收端：%w", err)
	}
	_ = clearMacPending(cache, release)
	return nil
}

func atomicSwapMacUpdate(staged, installed string, expected os.FileInfo) error {
	openParent := func(app string) (*os.File, error) {
		parent := filepath.Dir(app)
		fd, err := unix.Open(parent, unix.O_RDONLY|unix.O_DIRECTORY|unix.O_NOFOLLOW|unix.O_CLOEXEC, 0)
		if err != nil {
			return nil, err
		}
		return os.NewFile(uintptr(fd), parent), nil
	}
	source, err := openParent(staged)
	if err != nil {
		return err
	}
	defer source.Close()
	dest, err := openParent(installed)
	if err != nil {
		return err
	}
	defer dest.Close()
	actual, err := regularMacBundle(installed)
	if err != nil {
		return err
	}
	if expected != nil && !os.SameFile(expected, actual) {
		return errors.New("接收端安装位置在更新过程中发生变化。")
	}
	var destination unix.Stat_t
	if err := unix.Fstatat(int(dest.Fd()), filepath.Base(installed), &destination, unix.AT_SYMLINK_NOFOLLOW); err != nil {
		return err
	}
	actualIdentity, ok := actual.Sys().(*syscall.Stat_t)
	if !ok || destination.Mode&unix.S_IFMT != unix.S_IFDIR ||
		destination.Dev != actualIdentity.Dev || destination.Ino != actualIdentity.Ino {
		return errors.New("接收端安装位置在更新过程中发生变化。")
	}
	return unix.RenameatxNp(int(source.Fd()), filepath.Base(staged), int(dest.Fd()), filepath.Base(installed), unix.RENAME_SWAP)
}

func recordMacInstallProblem(cache string, problem error) {
	file, err := os.CreateTemp(cache, "install-error-")
	if err != nil {
		return
	}
	defer os.Remove(file.Name())
	_, writeErr := io.WriteString(file, problem.Error())
	if closeErr := file.Close(); writeErr == nil && closeErr == nil {
		_ = os.Rename(file.Name(), filepath.Join(cache, macInstallProblemFile))
	}
}

func macUpdateInstallProblem(cache string) string {
	file, err := os.Open(filepath.Join(cache, macInstallProblemFile))
	if err != nil {
		return ""
	}
	defer file.Close()
	data, err := io.ReadAll(io.LimitReader(file, 2048))
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(data))
}
