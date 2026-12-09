package agents

import (
	"os"
	"path/filepath"
)

func newWorkBuddy() *acpProvider {
	return newACPProvider("workbuddy", "WorkBuddy", workBuddyCommand)
}

func workBuddyEntry() string {
	if configured := os.Getenv("VOICEBRIDGE_WORKBUDDY_ENTRY"); configured != "" {
		if info, err := os.Stat(configured); err == nil && !info.IsDir() {
			return configured
		}
		return ""
	}
	home, _ := os.UserHomeDir()
	for _, base := range []string{"/Applications/WorkBuddy.app", filepath.Join(home, "Applications/WorkBuddy.app")} {
		entry := filepath.Join(base, "Contents/Resources/app.asar.unpacked/cli/dist/codebuddy-lite-wb.mjs")
		if info, err := os.Stat(entry); err == nil && !info.IsDir() {
			return entry
		}
	}
	return ""
}

func workBuddyCommand() (string, []string, []string) {
	if os.Getenv("VOICEBRIDGE_WORKBUDDY_CLI") != "" {
		return executable("VOICEBRIDGE_WORKBUDDY_CLI", "codebuddy"), []string{"--acp"}, nil
	}
	if entry := workBuddyEntry(); entry != "" {
		if node := executable("VOICEBRIDGE_WORKBUDDY_NODE", "node", "/opt/homebrew/bin/node", "/usr/local/bin/node"); node != "" {
			return node, []string{entry, "--acp"}, nil
		}
	}
	return executable("VOICEBRIDGE_WORKBUDDY_CLI", "codebuddy", "/opt/homebrew/bin/codebuddy", "/usr/local/bin/codebuddy"), []string{"--acp"}, nil
}
