//go:build !darwin && !linux

package main

import "errors"

func openDesktop() (desktop, error) { return nil, errors.New("此接收端需要 macOS 或 Linux。") }
