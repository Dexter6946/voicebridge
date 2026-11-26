//go:build !darwin

package main

import "errors"

func openDesktop() (desktop, error) { return nil, errors.New("此接收端需要 macOS。") }
