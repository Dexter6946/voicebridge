//go:build !windows

package agents

import (
	"bytes"
	"context"
	"encoding/json"
	"os/exec"
	"runtime"
)

func readProjectSettings(ctx context.Context, path, query string) (map[string]json.RawMessage, error) {
	tool := "sqlite3"
	if runtime.GOOS == "darwin" {
		tool = "/usr/bin/sqlite3"
	}
	data, err := exec.CommandContext(ctx, tool, "-batch", "-readonly", "-json", path, query).Output()
	if err != nil {
		return nil, err
	}
	var pairs []struct {
		Key   string
		Value string
	}
	if len(bytes.TrimSpace(data)) > 0 {
		if err := json.Unmarshal(data, &pairs); err != nil {
			return nil, err
		}
	}
	result := map[string]json.RawMessage{}
	for _, p := range pairs {
		result[p.Key] = json.RawMessage(p.Value)
	}
	return result, nil
}
