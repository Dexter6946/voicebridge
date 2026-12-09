//go:build !windows

package agents

import "os/exec"

func prepareProcess(_ *exec.Cmd) {}
