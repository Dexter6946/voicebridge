package agents

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestExistingWriterConflictPreservesScopeAndDoesNotSend(t *testing.T) {
	for _, kind := range []string{"project", "unassigned", "unknown", "remote", "offline"} {
		t.Run(kind, func(t *testing.T) {
			m, trace, _ := prepareNewFixture(t)
			t.Setenv("VOICEBRIDGE_TEST_WRITER_CONFLICT", "1")
			path := filepath.Join(codexHome(), ".codex-global-state.json")
			raw, err := os.ReadFile(path)
			if err != nil {
				t.Fatal(err)
			}
			var state map[string]any
			if err = json.Unmarshal(raw, &state); err != nil {
				t.Fatal(err)
			}
			switch kind {
			case "project":
				state["thread-project-assignments"] = map[string]any{"first": map[string]string{"projectKind": "local", "projectId": "visible"}}
			case "unassigned":
				state["projectless-thread-ids"] = []string{"first"}
			case "remote":
				state["thread-project-membership-host-ids"] = map[string]string{"first": "durable"}
			case "offline":
				state["thread-project-assignments"] = map[string]any{"first": map[string]string{"projectKind": "local", "projectId": "offline"}}
			}
			raw, _ = json.Marshal(state)
			if err = os.WriteFile(path, raw, 0600); err != nil {
				t.Fatal(err)
			}
			reply := post(t, m, messageOne, "codex:first", 409)
			if reply.ErrorCode != codexWriterConflict || reply.TaskID != "codex:first" || reply.Accepted || strings.Contains(reply.Error, "App Server") {
				t.Fatal("incorrect conflict", reply)
			}
			if reply.ProjectScopeKnown != (kind == "project" || kind == "unassigned") || (reply.ProjectID == "visible") != (kind == "project") || (reply.ProjectTitle == "测试项目") != (kind == "project") {
				t.Fatal("incorrect scope", reply)
			}
			if len(newTrace(t, trace)) != 0 {
				t.Fatal("conflict created a chat or submitted a prompt")
			}
			if _, err = os.Stat(filepath.Join(os.Getenv("VOICEBRIDGE_CHAT_HOME"), "receipts")); !os.IsNotExist(err) {
				t.Fatal("existing-chat conflict entered the creation path")
			}
		})
	}
}

func TestUnloadedRunningChatIsReportedBeforeSubmission(t *testing.T) {
	m, trace, _ := prepareNewFixture(t)
	reply := post(t, m, messageOne, "codex:busy", 409)
	if reply.ErrorCode != codexWriterConflict || reply.TaskID != "codex:busy" || !strings.Contains(reply.Error, "进行中") || len(newTrace(t, trace)) != 0 {
		t.Fatal("persisted running turn was not handled as a pre-send conflict", reply)
	}
}

func TestOnlyDefiniteWriterErrorsAdvertiseRecovery(t *testing.T) {
	for _, err := range []error{errors.New("already has an active writer"), &rpcError{Code: -32602, Message: "invalid input"}} {
		_, reply := codexSendError(err)
		if reply.ErrorCode != "" {
			t.Fatal("generic error offered writer conflict recovery")
		}
	}
}
