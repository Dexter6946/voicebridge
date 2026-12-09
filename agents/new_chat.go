package agents

import (
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"strings"
)

type newChatInput struct {
	ID        string `json:"id"`
	Provider  string `json:"provider"`
	ProjectID string `json:"projectId"`
	Text      string `json:"text"`
}

func newChatNotStarted(status int, message string) (int, Response) {
	return status, Response{Error: message, ErrorCode: "new_chat_not_started"}
}

func chatHome() (string, error) {
	if p := os.Getenv("VOICEBRIDGE_CHAT_HOME"); p != "" {
		if !filepath.IsAbs(p) {
			return "", errors.New("chat home must be absolute")
		}
		return filepath.Clean(p), nil
	}
	var base string
	var err error
	if runtime.GOOS == "windows" {
		base, err = os.UserCacheDir()
	} else {
		base, err = os.UserConfigDir()
	}
	if err != nil || !filepath.IsAbs(base) {
		return "", errors.New("no local chat directory")
	}
	return filepath.Join(base, "VoiceBridge", "NewChats"), nil
}

func isChatWorkspace(path string) bool {
	if path == "" {
		return false
	}
	home, err := chatHome()
	if err != nil {
		return false
	}
	parent, leaf := filepath.Split(filepath.Clean(path))
	return requestID.MatchString(leaf) && normalizedRoot(parent) == normalizedRoot(filepath.Join(home, "workspaces"))
}

func newWorkspace(id string) (string, error) {
	home, err := chatHome()
	if err != nil {
		return "", err
	}
	parent := filepath.Join(home, "workspaces")
	if err = os.MkdirAll(parent, 0700); err != nil {
		return "", err
	}
	dir := filepath.Join(parent, id)
	if err = os.Mkdir(dir, 0700); err == nil {
		return dir, nil
	} else if !os.IsExist(err) {
		return "", err
	}
	info, err := os.Lstat(dir)
	if err != nil || !info.IsDir() {
		return "", errors.New("workspace is unavailable")
	}
	f, err := os.Open(dir)
	if err != nil {
		return "", err
	}
	defer f.Close()
	if _, err = f.Readdirnames(1); err != io.EOF {
		return "", errors.New("workspace is not empty")
	}
	return dir, nil
}

func availableDirectory(paths []string) string {
	for _, p := range paths {
		if filepath.IsAbs(p) {
			if info, err := os.Stat(p); err == nil && info.IsDir() {
				return filepath.Clean(p)
			}
		}
	}
	return ""
}

// Only request digests, provider IDs and the acknowledgement are persisted.
// The first message and its derived title never enter the receipt files.
type newChatReceipt struct {
	input     newChatInput
	directory string
	digest    string
	owned     bool
}

func newReceipt(in newChatInput, hash [32]byte) (*newChatReceipt, error) {
	base, err := chatHome()
	if err != nil {
		return nil, err
	}
	return &newChatReceipt{input: in, directory: filepath.Join(base, "receipts", in.ID), digest: hex.EncodeToString(hash[:])}, nil
}

func (j *newChatReceipt) target(id string) Response {
	return Response{TaskID: j.input.Provider + ":" + id, Title: title(j.input.Text, "")}
}

func (j *newChatReceipt) replay() (int, Response, bool) {
	_, err := os.Stat(j.directory)
	if os.IsNotExist(err) {
		return 0, Response{}, false
	}
	digest, err := os.ReadFile(filepath.Join(j.directory, "request"))
	if err != nil {
		return 503, Response{Error: "新聊天正在建立或回执尚未确认，请核对后重试原文。"}, true
	}
	if string(digest) != j.digest {
		return 409, Response{Error: "此发送编号已用于其他聊天或文字。"}, true
	}
	buf, err := os.ReadFile(filepath.Join(j.directory, "result"))
	var saved struct {
		Status int
		Answer Response
	}
	if err == nil && json.Unmarshal(buf, &saved) == nil && saved.Status >= 200 && saved.Status <= 599 {
		if saved.Answer.TaskID != "" {
			saved.Answer.Title = title(j.input.Text, "")
		}
		return saved.Status, saved.Answer, true
	}
	answer := Response{Error: "电脑尚未确认新聊天结果。请刷新聊天列表，核对后再发送。"}
	if id, err := os.ReadFile(filepath.Join(j.directory, "target")); err == nil && safeTaskID.Match(id) {
		answer = j.target(string(id))
		answer.Error = "聊天已建立，首条消息的状态待核对。请在这个聊天中查看。"
	}
	return 503, answer, true
}

// Claim this UUID on disk before the first remote operation. An interrupted
// or ambiguous attempt remains claimed across relay restarts.
func (j *newChatReceipt) claim() (int, Response, bool) {
	if err := os.MkdirAll(filepath.Dir(j.directory), 0700); err != nil {
		return 503, Response{Error: "无法保存新聊天回执。"}, false
	}
	if err := os.Mkdir(j.directory, 0700); err != nil {
		if os.IsExist(err) {
			status, answer, _ := j.replay()
			return status, answer, false
		}
		return 503, Response{Error: "无法保存新聊天回执。"}, false
	}
	if err := writeReceiptFile(filepath.Join(j.directory, "request"), []byte(j.digest)); err != nil {
		return 503, Response{Error: "无法保存新聊天回执。"}, false
	}
	j.owned = true
	return 0, Response{}, true
}

func writeReceiptFile(path string, data []byte) error {
	f, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	if _, err = f.Write(data); err == nil {
		err = f.Sync()
	}
	closeErr := f.Close()
	if err != nil {
		return err
	}
	return closeErr
}

func (j *newChatReceipt) track(id string) error {
	return writeReceiptFile(filepath.Join(j.directory, "target"), []byte(id))
}

func (j *newChatReceipt) finish(status int, answer Response) {
	answer.Title = ""
	buf, err := json.Marshal(struct {
		Status int
		Answer Response
	}{status, answer})
	if err == nil {
		_ = writeReceiptFile(filepath.Join(j.directory, "result"), buf)
	}
}

func (j *newChatReceipt) failure(id, reason string) (int, Response) {
	answer := j.target(id)
	answer.Error = strings.TrimSpace(reason)
	return 502, answer
}
