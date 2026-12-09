package agents

import (
	"context"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"syscall"
	"unsafe"
)

// Windows ships SQLite as an OS DLL. Open without CREATE or WRITE flags and
// use a single model-specific query, so WAL-backed desktop state stays live.
var systemSQLite = syscall.NewLazyDLL(filepath.Join(os.Getenv("SystemRoot"), "System32", "winsqlite3.dll"))
var copySQLiteBytes = syscall.NewLazyDLL(filepath.Join(os.Getenv("SystemRoot"), "System32", "kernel32.dll")).NewProc("RtlMoveMemory")

func readProjectSettings(ctx context.Context, path, query string) (map[string]json.RawMessage, error) {
	open := systemSQLite.NewProc("sqlite3_open_v2")
	if err := open.Find(); err != nil {
		return nil, err
	}
	filename, err := syscall.BytePtrFromString(path)
	if err != nil {
		return nil, err
	}
	var db, stmt uintptr
	rc, _, _ := open.Call(uintptr(unsafe.Pointer(filename)), uintptr(unsafe.Pointer(&db)), 1, 0)
	if db != 0 {
		defer systemSQLite.NewProc("sqlite3_close").Call(db)
	}
	bad := errors.New("unavailable Codex sidebar database")
	if rc != 0 {
		return nil, bad
	}
	sql, _ := syscall.BytePtrFromString(query)
	rc, _, _ = systemSQLite.NewProc("sqlite3_prepare_v2").Call(db, uintptr(unsafe.Pointer(sql)), uintptr(len(query)), uintptr(unsafe.Pointer(&stmt)), 0)
	if rc != 0 {
		return nil, bad
	}
	defer systemSQLite.NewProc("sqlite3_finalize").Call(stmt)
	step := systemSQLite.NewProc("sqlite3_step")
	column := systemSQLite.NewProc("sqlite3_column_blob")
	length := systemSQLite.NewProc("sqlite3_column_bytes")
	// Convert a borrowed SQLite pointer into owned Go data before stepping.
	read := func(index uintptr) ([]byte, bool) {
		ptr, _, _ := column.Call(stmt, index)
		n, _, _ := length.Call(stmt, index)
		if ptr == 0 || n > 32<<20 {
			return nil, false
		}
		dst := make([]byte, n)
		if n > 0 {
			copySQLiteBytes.Call(uintptr(unsafe.Pointer(&dst[0])), ptr, n)
		}
		return dst, true
	}
	values := map[string]json.RawMessage{}
	for ctx.Err() == nil {
		rc, _, _ = step.Call(stmt)
		switch rc {
		case 101:
			return values, nil // SQLITE_DONE
		case 100: // SQLITE_ROW
			key, ok := read(0)
			if !ok {
				return nil, bad
			}
			val, ok := read(1)
			if !ok {
				return nil, bad
			}
			values[string(key)] = val
		default:
			return nil, bad
		}
	}
	return nil, ctx.Err()
}
