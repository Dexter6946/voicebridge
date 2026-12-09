//go:build !darwin

package main

import "errors"

var errMacBundleUpdatesUnsupported = errors.New("Mac 应用更新仅支持 macOS。")

func macBundlePath() (string, error) { return "", errMacBundleUpdatesUnsupported }

func holdMacBundleRunLock(string, string) (func(), error) { return nil, errMacBundleUpdatesUnsupported }

func launchMacUpdate(string, string) error { return errMacBundleUpdatesUnsupported }

func handleMacUpdateInstall([]string) (bool, error) { return false, nil }

func macUpdateInstallProblem(string) string { return "" }

func recordMacInstallProblem(string, error) {}
