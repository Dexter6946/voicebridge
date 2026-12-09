package main

import (
	"crypto/sha256"
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"runtime"
)

type macReceiverUpdate struct {
	bundle, cache string
	updater       *macUpdater
	unlock        func()
	notice        string
}

func macReceiverUpdateCache(bundle string) (string, error) {
	cache, err := os.UserCacheDir()
	if err != nil {
		return "", err
	}
	bundleHash := sha256.Sum256([]byte(filepath.Clean(bundle)))
	return filepath.Join(cache, "VibeVoidge", "ReceiverUpdates", runtime.GOARCH, fmt.Sprintf("%x", bundleHash)), nil
}

func prepareMacReceiverUpdate(s *receiver) (*macReceiverUpdate, error) {
	if runtime.GOOS != "darwin" {
		return nil, nil
	}
	update := &macReceiverUpdate{}
	code, pairingErr := saveMacPairing(s.code)
	if pairingErr == nil {
		s.code = code
	} else {
		log.Printf("macOS pairing storage: %v", pairingErr)
		update.notice = "无法保留手机配对，自动更新已暂停。"
	}

	bundle, err := macBundlePath()
	if err != nil {
		if update.notice == "" {
			update.notice = "请从可写的「应用程序」目录打开 VibeVoidge.app，以启用自动更新。"
		}
		return update, nil
	}
	cache, err := macReceiverUpdateCache(bundle)
	if err == nil {
		update.unlock, err = holdMacBundleRunLock(bundle, cache)
	}
	if err != nil {
		if errors.Is(err, errStaleMacBundle) {
			return nil, err
		}
		log.Printf("macOS update storage: %v", err)
		if update.notice == "" {
			update.notice = "更新目录暂时不可用，自动更新已暂停。"
		}
		return update, nil
	}
	if pairingErr == nil {
		update.bundle, update.cache = bundle, cache
		update.notice = macUpdateInstallProblem(cache)
		update.updater = newMacUpdater(version, runtime.GOARCH, cache)
	}
	return update, nil
}

func (u *macReceiverUpdate) status() string {
	if u.notice != "" || u.updater == nil {
		return u.notice
	}
	return u.updater.status()
}

func (u *macReceiverUpdate) install() {
	if u.updater != nil && u.updater.ready() {
		if err := launchMacUpdate(u.bundle, u.cache); err != nil {
			recordMacInstallProblem(u.cache, err)
			log.Printf("macOS update installer launch: %v", err)
		}
	}
}
