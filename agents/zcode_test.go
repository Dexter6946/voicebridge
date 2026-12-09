package agents

import (
	"context"
	"encoding/json"
	"path/filepath"
	"testing"
)

type zCodeTestWriter func(method string, parameters json.RawMessage) rpcReply

func (f zCodeTestWriter) client() *rpcClient {
	client := &rpcClient{done: make(chan struct{}), write: make(chan struct{}, 1), waiting: map[uint64]chan rpcReply{}}
	client.input = zCodeWireStub{handle: f, client: client}
	return client
}

type zCodeWireStub struct {
	handle zCodeTestWriter
	client *rpcClient
}

func (s zCodeWireStub) Close() error { return nil }

func (s zCodeWireStub) Write(frame []byte) (int, error) {
	var request struct {
		ID     uint64          `json:"id"`
		Method string          `json:"method"`
		Params json.RawMessage `json:"params"`
	}
	if err := json.Unmarshal(frame, &request); err != nil {
		return 0, err
	}
	reply := s.handle(request.Method, request.Params)
	s.client.mu.Lock()
	pending := s.client.waiting[request.ID]
	delete(s.client.waiting, request.ID)
	s.client.mu.Unlock()
	pending <- reply
	return len(frame), nil
}

func TestZCodeRejectsUnmatchedCommandAck(t *testing.T) {
	rpc := zCodeTestWriter(func(_ string, _ json.RawMessage) rpcReply {
		return rpcReply{Result: json.RawMessage(`{"commandId":"other","status":"accepted"}`)}
	}).client()
	_, err := zCodeCommand(context.Background(), rpc, "our-command", "sendText", zCodeWorkspace{}, nil, struct{}{})
	if err == nil {
		t.Fatal("an accepted receipt from another command was treated as this delivery")
	}
}

func TestZCodePreservesAbsentSelectedChat(t *testing.T) {
	directory, err := filepath.Abs(t.TempDir())
	if err != nil {
		t.Fatal(err)
	}
	for _, test := range []struct {
		name        string
		exact       string
		unavailable string
	}{
		{"missing is ambiguous", `[]`, ""},
		{"different chat", `[{"sessionId":"other","status":"deleted"}]`, ""},
		{"explicit retirement", `[{"sessionId":"wanted","status":"archived"}]`, "zcode:wanted"},
	} {
		t.Run(test.name, func(t *testing.T) {
			client := zCodeTestWriter(func(_ string, raw json.RawMessage) rpcReply {
				var args struct {
					IDs []string `json:"sessionIds"`
				}
				if err := json.Unmarshal(raw, &args); err != nil {
					return rpcReply{Err: err}
				}
				rows := []byte(test.exact)
				if len(args.IDs) == 0 {
					rows, _ = json.Marshal([]zCodeSession{{ID: "present", Status: "idle",
						Workspace: zCodeWorkspace{Path: directory, Key: directory}}})
				}
				return rpcReply{Result: json.RawMessage(`{"sessions":` + string(rows) + `}`)}
			}).client()
			backend := &zCodeBackend{rpc: client}
			code, response := backend.list(context.Background(), "", "", "wanted")
			if code != 200 || response.UnavailableTaskID != test.unavailable || len(response.Tasks) != 1 {
				t.Fatalf("unexpected response: %d %+v", code, response)
			}
		})
	}
}
