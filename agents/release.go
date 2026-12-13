package agents

import (
	_ "embed"
	"encoding/json"
	"slices"
)

//go:embed desktop/release.json
var desktopRelease []byte

// RestrictDesktopRelease runs once, after native handlers are attached and
// before the first request. A window-only handler can never be promoted by
// just adding a name to the manifest.
func (m *Manager) RestrictDesktopRelease(platform string) {
	var manifest map[string][]string
	if err := json.Unmarshal(desktopRelease, &manifest); err != nil {
		panic(err)
	}
	for id, p := range m.providers {
		_, partial := p.(*desktopComposer)
		if partial || !slices.Contains(manifest[platform], id) {
			p.close()
			delete(m.providers, id)
			continue
		}
		if d, ok := p.(*desktopSource); ok {
			d.requireSessions = true
		}
	}
}

func (m *Manager) Supports(id string) bool {
	return m.providers[id] != nil
}
