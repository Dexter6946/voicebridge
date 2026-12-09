package main

import (
	"errors"
	"io"
	"os"
	"path/filepath"
	"runtime"
)

func saveMacPairing(initial string) (string, error) {
	config, err := os.UserConfigDir()
	if err != nil {
		return "", err
	}
	return loadOrCreateMacPairing(filepath.Join(config, "VibeVoidge", "Pairing"), initial)
}

func loadOrCreateMacPairing(directory, initial string) (string, error) {
	if !validMacPairingCode(initial) {
		return "", errors.New("invalid pairing code")
	}
	if err := os.MkdirAll(directory, 0700); err != nil {
		return "", err
	}
	info, err := os.Lstat(directory)
	if err != nil {
		return "", err
	}
	if !info.IsDir() || !privateMacPairingMode(info.Mode()) {
		return "", errors.New("pairing directory is not private")
	}

	path := filepath.Join(directory, "code")
	code, err := readMacPairing(path)
	if !errors.Is(err, os.ErrNotExist) {
		return code, err
	}

	temp, err := os.CreateTemp(directory, ".pairing-*")
	if err != nil {
		return "", err
	}
	defer os.Remove(temp.Name())
	_, writeErr := temp.WriteString(initial)
	if writeErr == nil {
		writeErr = temp.Sync()
	}
	closeErr := temp.Close()
	if err := errors.Join(writeErr, closeErr); err != nil {
		return "", err
	}
	// A hard link publishes the private file atomically without overwriting another startup's code.
	switch err := os.Link(temp.Name(), path); {
	case err == nil:
		return initial, nil
	case errors.Is(err, os.ErrExist):
		return readMacPairing(path)
	default:
		return "", err
	}
}

func readMacPairing(path string) (string, error) {
	info, err := os.Lstat(path)
	if err != nil {
		return "", err
	}
	if !info.Mode().IsRegular() || !privateMacPairingMode(info.Mode()) {
		return "", errors.New("pairing file is not private")
	}
	file, err := os.Open(path)
	if err != nil {
		return "", err
	}
	defer file.Close()
	data, err := io.ReadAll(io.LimitReader(file, 7))
	if err != nil {
		return "", err
	}
	code := string(data)
	if !validMacPairingCode(code) {
		return "", errors.New("saved pairing record is invalid")
	}
	return code, nil
}

func validMacPairingCode(code string) bool {
	if len(code) != 6 {
		return false
	}
	for i := 0; i < len(code); i++ {
		if code[i] < '0' || code[i] > '9' {
			return false
		}
	}
	return true
}

func privateMacPairingMode(mode os.FileMode) bool {
	return runtime.GOOS == "windows" || mode.Perm()&0077 == 0
}
