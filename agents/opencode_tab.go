package agents

import (
	"context"
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"strings"
)

// OpenCode Desktop 2 persists which tab was selected separately from the
// service's "active" (currently generating) sessions. Require both the live
// desktop title from the receiver and the tab's exact local service route.
type openCodeTab struct {
	ID, Title, Directory string
}

func (m *Manager) EnableOpenCodeTabs(windowTitle func() string) {
	if d, ok := m.providers["opencode"].(*desktopSource); ok && windowTitle != nil {
		d.openTab = func(ctx context.Context) openCodeTab {
			base, err := os.UserConfigDir()
			if err != nil || !localDirectory(base) {
				return openCodeTab{}
			}
			return readOpenCodeTab(ctx, filepath.Join(base, "ai.opencode.desktop"), windowTitle())
		}
	}
}

func readOpenCodeTab(ctx context.Context, dir, title string) openCodeTab {
	if !strings.HasSuffix(title, " · OpenCode") {
		return openCodeTab{}
	}
	f, err := os.Open(filepath.Join(dir, "opencode.settings"))
	if err != nil {
		return openCodeTab{}
	}
	defer f.Close()
	raw, err := io.ReadAll(io.LimitReader(f, 65537))
	var settings struct {
		WindowIDs []string `json:"windowIds"`
	}
	if err != nil || len(raw) > 65536 || json.Unmarshal(raw, &settings) != nil || len(settings.WindowIDs) != 1 ||
		!requestID.MatchString(settings.WindowIDs[0]) {
		return openCodeTab{}
	}
	// Only the three layout keys of the single open window. No draft text,
	// account data, or service credentials are needed here. The window UUID
	// above has a strict, fixed-width hexadecimal format.
	query := "SELECT key,value FROM state WHERE name='opencode.window." + settings.WindowIDs[0] +
		".dat' AND key IN ('tabs','tabs.recent','tabs.info') AND length(value)<=2097152"
	state, err := readProjectSettings(ctx, filepath.Join(dir, "drafts.sqlite"), query)
	if err != nil {
		return openCodeTab{}
	}
	return parseOpenCodeTab(state, title)
}

func parseOpenCodeTab(state map[string]json.RawMessage, title string) openCodeTab {
	const prefix = "sidecar\n/server/c2lkZWNhcg/session/"
	var recent struct{ Key string }
	var tabs []struct{ Type, Server, SessionID, RouteSessionID, RouteParentID string }
	var info map[string]struct{ Title, Directory string }
	if json.Unmarshal(state["tabs.recent"], &recent) != nil ||
		json.Unmarshal(state["tabs"], &tabs) != nil || json.Unmarshal(state["tabs.info"], &info) != nil {
		return openCodeTab{}
	}
	id, ok := strings.CutPrefix(recent.Key, prefix)
	meta, present := info[recent.Key]
	if !ok || !strings.HasPrefix(id, "ses_") || !safeTaskID.MatchString(id) || !present ||
		strings.TrimSpace(meta.Title) == "" || title != meta.Title+" · OpenCode" || !localDirectory(meta.Directory) {
		return openCodeTab{}
	}
	found := false
	for _, tab := range tabs {
		if tab.Type == "draft" {
			continue
		}
		if tab.Type != "session" || tab.Server != "sidecar" || tab.SessionID == "" {
			return openCodeTab{}
		}
		if tab.SessionID == id {
			if found || tab.RouteSessionID != "" || tab.RouteParentID != "" {
				return openCodeTab{}
			}
			found = true
		} else if other := info[prefix+tab.SessionID]; other.Title == "" || other.Title == meta.Title {
			return openCodeTab{}
		}
	}
	if !found {
		return openCodeTab{}
	}
	return openCodeTab{ID: id, Title: meta.Title, Directory: meta.Directory}
}
