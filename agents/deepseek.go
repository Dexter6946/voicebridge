package agents

import (
	"os"
	"path/filepath"
	"runtime"
	"strings"
)

func newDeepSeek() *acpProvider {
	return newACPProvider("deepseek", "DeepSeek Harness", deepSeekCommand)
}

func deepSeekCommand() (string, []string, []string) {
	const override = "VOICEBRIDGE_DEEPSEEK_CLI"
	if os.Getenv(override) != "" {
		return deepSeekCLICommand(executable(override, "dsh"))
	}
	if root := os.Getenv("VOICEBRIDGE_DEEPSEEK_ROOT"); runtime.GOOS == "windows" && root != "" {
		return deepSeekDesktopCommand(root)
	}
	return deepSeekCLICommand(executable(override, "dsh", "/usr/local/bin/dsh", "/opt/homebrew/bin/dsh",
		"/Applications/DeepSeek Harness.app/Contents/Resources/runtime/cli/bin/dsh"))
}

func deepSeekCLICommand(path string) (string, []string, []string) {
	if path == "" {
		return "", nil, nil
	}
	if runtime.GOOS == "windows" && strings.EqualFold(filepath.Ext(path), ".cmd") {
		dir := filepath.Dir(path)
		root := filepath.Clean(filepath.Join(dir, "..", "..", "..", ".."))
		wrapper := filepath.Join(root, "resources", "runtime", "cli", "bin", "dsh.cmd")
		if strings.EqualFold(path, wrapper) {
			return deepSeekDesktopCommand(root)
		}
		// npm's Windows shim has a directly callable JavaScript entry next to it.
		entry := filepath.Join(dir, "node_modules", "@deepseek-ai", "dsh", "lib", "bin.js")
		if info, err := os.Stat(entry); err == nil && info.Mode().IsRegular() {
			if node := executable("VOICEBRIDGE_DEEPSEEK_NODE", "node"); node != "" {
				return node, []string{entry, "--profile", "acp"}, nil
			}
		}
		return "", nil, nil
	}
	return path, []string{"--profile", "acp"}, nil
}

func deepSeekDesktopCommand(root string) (string, []string, []string) {
	if !filepath.IsAbs(root) {
		return "", nil, nil
	}
	program := filepath.Join(root, "DeepSeek Harness.exe")
	archive := filepath.Join(root, "resources", "app.asar")
	for _, path := range []string{program, archive} {
		if info, err := os.Stat(path); err != nil || !info.Mode().IsRegular() {
			return "", nil, nil
		}
	}
	// Run the same entry as Desktop's dsh.cmd without shell parsing. Electron's
	// mode selector is scoped to the ACP subprocess, not the receiver.
	entry := filepath.Join(archive, "dsh", "node_modules", "@deepseek-ai", "dsh-desktop-host", "lib", "cli.js")
	return program, []string{"--expose-internals", entry, "--profile", "acp"}, []string{"ELECTRON_RUN_AS_NODE=1"}
}
