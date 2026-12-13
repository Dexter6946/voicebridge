//go:build !windows

package agents

import "net"

// No desktop instance verification is installed on other platforms.
func kimiConnectionOwner(net.Conn, int) bool { return false }
