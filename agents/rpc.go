package agents

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"io"
	"os"
	"os/exec"
	"strconv"
	"sync"
	"time"
)

type rpcError struct {
	Code    int             `json:"code"`
	Message string          `json:"message"`
	Data    json.RawMessage `json:"data,omitempty"`
}

func (e *rpcError) Error() string { return e.Message }

type rpcReply struct {
	Result json.RawMessage
	Err    error
}

type rpcIncoming struct {
	ID     json.RawMessage `json:"id"`
	Method string          `json:"method"`
	Params json.RawMessage `json:"params"`
	Result json.RawMessage `json:"result"`
	Error  *rpcError       `json:"error"`
}

type rpcOptions struct {
	version   string
	directory string
	env       []string
	onCall    func(string) any
	onEvent   func(*rpcClient, string, json.RawMessage)
	onLog     func([]byte)
}

type rpcClient struct {
	process *exec.Cmd
	input   io.WriteCloser
	version string
	onCall  func(string) any
	onEvent func(*rpcClient, string, json.RawMessage)
	onLog   func([]byte)
	done    chan struct{}
	finish  sync.Once
	write   chan struct{}
	mu      sync.Mutex
	lastID  uint64
	waiting map[uint64]chan rpcReply
}

func startRPC(program string, args []string, options rpcOptions) (*rpcClient, error) {
	cmd := exec.Command(program, args...)
	cmd.Dir = options.directory
	prepareProcess(cmd)
	if len(options.env) != 0 {
		cmd.Env = append(os.Environ(), options.env...)
	}
	input, err := cmd.StdinPipe()
	if err != nil {
		return nil, err
	}
	output, err := cmd.StdoutPipe()
	if err != nil {
		input.Close()
		return nil, err
	}
	var logs io.ReadCloser
	if options.onLog == nil {
		cmd.Stderr = io.Discard
	} else {
		logs, err = cmd.StderrPipe()
		if err != nil {
			input.Close()
			output.Close()
			return nil, err
		}
	}
	if err = cmd.Start(); err != nil {
		input.Close()
		output.Close()
		if logs != nil {
			logs.Close()
		}
		return nil, err
	}
	r := &rpcClient{process: cmd, input: input, version: options.version, onCall: options.onCall,
		onEvent: options.onEvent, onLog: options.onLog,
		done: make(chan struct{}), write: make(chan struct{}, 1), waiting: make(map[uint64]chan rpcReply)}
	if logs != nil {
		go func() {
			scanner := bufio.NewScanner(logs)
			for scanner.Scan() {
				options.onLog(scanner.Bytes())
			}
			_, _ = io.Copy(io.Discard, logs)
		}()
	}
	go r.read(output)
	return r, nil
}

func (r *rpcClient) read(output io.Reader) {
	defer func() {
		r.close()
		_ = r.process.Wait()
	}()
	scanner := bufio.NewScanner(output)
	scanner.Buffer(make([]byte, 16*1024), 16*1024*1024)
	for scanner.Scan() {
		var message rpcIncoming
		if json.Unmarshal(scanner.Bytes(), &message) != nil {
			if r.onLog != nil {
				r.onLog(scanner.Bytes())
			}
			continue
		}
		if message.Method != "" {
			if len(message.ID) == 0 || string(message.ID) == "null" {
				if r.onEvent != nil {
					r.onEvent(r, message.Method, message.Params)
				}
			} else if r.onCall != nil {
				result := r.onCall(message.Method)
				response := map[string]any{"id": message.ID}
				if result == nil {
					response["error"] = rpcError{Code: -32601, Message: "This client does not provide that interaction"}
				} else {
					response["result"] = result
				}
				ctx, cancel := context.WithTimeout(context.Background(), time.Second)
				err := r.send(ctx, response)
				cancel()
				if err != nil {
					return
				}
			}
			continue
		}
		id, err := strconv.ParseUint(string(message.ID), 10, 64)
		if err != nil {
			continue
		}
		r.mu.Lock()
		call := r.waiting[id]
		delete(r.waiting, id)
		r.mu.Unlock()
		if call != nil {
			reply := rpcReply{Result: message.Result}
			if message.Error != nil {
				reply.Err = message.Error
			}
			call <- reply
		}
	}
}

func (r *rpcClient) send(ctx context.Context, message map[string]any) error {
	if r.version != "" {
		message["jsonrpc"] = r.version
	}
	select {
	case r.write <- struct{}{}:
	case <-r.done:
		return io.ErrClosedPipe
	case <-ctx.Done():
		return ctx.Err()
	}
	if ctx.Err() != nil {
		<-r.write
		return ctx.Err()
	}
	written := make(chan error, 1)
	go func() {
		defer func() { <-r.write }()
		written <- json.NewEncoder(r.input).Encode(message)
	}()
	select {
	case err := <-written:
		return err
	case <-r.done:
		return io.ErrClosedPipe
	case <-ctx.Done():
		// A partially written line cannot be retried on this stream.
		r.close()
		return ctx.Err()
	}
}

func (r *rpcClient) close() {
	r.finish.Do(func() {
		close(r.done)
		_ = r.process.Process.Kill()
		_ = r.input.Close()
	})
}

func (r *rpcClient) running() bool {
	if r == nil {
		return false
	}
	select {
	case <-r.done:
		return false
	default:
		return true
	}
}

func (r *rpcClient) begin(ctx context.Context, method string, params any) (<-chan rpcReply, func(), error) {
	if !r.running() {
		return nil, nil, io.ErrClosedPipe
	}
	r.mu.Lock()
	if len(r.waiting) >= 64 {
		r.mu.Unlock()
		return nil, nil, errors.New("too many pending requests")
	}
	r.lastID++
	id := r.lastID
	answer := make(chan rpcReply, 1)
	r.waiting[id] = answer
	r.mu.Unlock()
	remove := func() {
		r.mu.Lock()
		delete(r.waiting, id)
		r.mu.Unlock()
	}
	if err := r.send(ctx, map[string]any{"id": id, "method": method, "params": params}); err != nil {
		remove()
		return nil, nil, err
	}
	return answer, remove, nil
}

func (r *rpcClient) await(ctx context.Context, answer <-chan rpcReply) rpcReply {
	select {
	case reply := <-answer:
		return reply
	case <-r.done:
		// The final answer may have arrived immediately before EOF.
		select {
		case reply := <-answer:
			return reply
		default:
			return rpcReply{Err: io.ErrUnexpectedEOF}
		}
	case <-ctx.Done():
		return rpcReply{Err: ctx.Err()}
	}
}

func (r *rpcClient) call(ctx context.Context, method string, params any, target any) error {
	if ctx.Err() != nil {
		return ctx.Err()
	}
	answer, remove, err := r.begin(ctx, method, params)
	if err != nil {
		return err
	}
	defer remove()
	reply := r.await(ctx, answer)
	if reply.Err != nil || target == nil {
		return reply.Err
	}
	return json.Unmarshal(reply.Result, target)
}
