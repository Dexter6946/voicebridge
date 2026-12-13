package agents

import (
	"encoding/binary"
	"net"
	"syscall"
	"unsafe"
)

var getKimiTCPTable = syscall.NewLazyDLL("iphlpapi.dll").NewProc("GetExtendedTcpTable")

// Validate the server side of this exact local TCP connection, not merely a
// listener from an earlier snapshot. No bytes have been written to it yet.
func kimiConnectionOwner(conn net.Conn, pid int) bool {
	local, lok := conn.LocalAddr().(*net.TCPAddr)
	remote, rok := conn.RemoteAddr().(*net.TCPAddr)
	if !lok || !rok || !local.IP.IsLoopback() || !remote.IP.IsLoopback() || pid <= 0 {
		return false
	}
	var size uint32 = 32768
	const ownerPIDAll = 5
	for i := 0; i < 3 && size <= 16<<20 && size >= 4; i++ {
		table := make([]byte, size)
		status, _, _ := getKimiTCPTable.Call(uintptr(unsafe.Pointer(&table[0])), uintptr(unsafe.Pointer(&size)), 0, syscall.AF_INET, ownerPIDAll, 0)
		if status == uintptr(syscall.ERROR_INSUFFICIENT_BUFFER) {
			continue
		}
		if status != 0 {
			return false
		}
		count := int(binary.LittleEndian.Uint32(table))
		const row = 24
		if count > (len(table)-4)/row {
			return false
		}
		for j := 0; j < count; j++ {
			p := table[4+j*row:]
			if binary.LittleEndian.Uint32(p) == 5 && int(binary.LittleEndian.Uint32(p[20:])) == pid &&
				int(binary.BigEndian.Uint16(p[8:])) == remote.Port && int(binary.BigEndian.Uint16(p[16:])) == local.Port &&
				net.IP(p[4:8]).Equal(remote.IP) && net.IP(p[12:16]).Equal(local.IP) {
				return true
			}
		}
		return false
	}
	return false
}
