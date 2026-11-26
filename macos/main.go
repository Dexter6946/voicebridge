package main

import (
	"context"
	"crypto/rand"
	_ "embed"
	"encoding/hex"
	"fmt"
	"html/template"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"os/signal"
	"sort"
	"strings"
	"syscall"
	"time"
)

//go:embed control.html
var htmlSource string
var panelTemplate = template.Must(template.New("panel").Parse(htmlSource))

type panel struct {
	s             *receiver
	address, csrf string
	port          int
	stop          func()
}

func lanAddresses(port int) []string {
	var urls []string
	interfaces, _ := net.Interfaces()
	for _, nic := range interfaces {
		if nic.Flags&net.FlagUp == 0 || nic.Flags&net.FlagLoopback != 0 {
			continue
		}
		addrs, _ := nic.Addrs()
		for _, address := range addrs {
			ip, _, err := net.ParseCIDR(address.String())
			if err != nil || ip.To4() == nil || ip.IsLinkLocalUnicast() {
				continue
			}
			urls = append(urls, fmt.Sprintf("http://%s:%d", ip, port))
		}
	}
	sort.Strings(urls)
	return urls
}
func (p panel) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	host, _, err := net.SplitHostPort(r.RemoteAddr)
	ip := net.ParseIP(host)
	if err != nil || ip == nil || !ip.IsLoopback() || r.Host != p.address {
		http.Error(w, "Forbidden", 403)
		return
	}
	w.Header().Set("Cache-Control", "no-store")
	w.Header().Set("X-Frame-Options", "DENY")
	w.Header().Set("Referrer-Policy", "no-referrer")
	w.Header().Set("Content-Security-Policy", "default-src 'none'; style-src 'unsafe-inline'; script-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'")
	if r.Method == "GET" && r.URL.Path == "/app.js" {
		w.Header().Set("Content-Type", "text/javascript; charset=utf-8")
		io.WriteString(w, `document.querySelectorAll('[data-copy]').forEach(b=>b.addEventListener('click',async()=>{const t=document.getElementById(b.dataset.copy);try{await navigator.clipboard.writeText(t.textContent);b.textContent='已复制';}catch{const r=document.createRange();r.selectNodeContents(t);const s=getSelection();s.removeAllRanges();s.addRange(r);b.textContent='已选中，按 ⌘C 复制';}}));`)
		return
	}
	if r.Method == "POST" {
		origin := r.Header.Get("Origin")
		if origin != "" && origin != "http://"+p.address {
			http.Error(w, "Forbidden", 403)
			return
		}
		r.Body = http.MaxBytesReader(w, r.Body, 2048)
		if r.ParseForm() != nil || r.PostForm.Get("csrf") != p.csrf {
			http.Error(w, "Forbidden", 403)
			return
		}
		switch r.URL.Path {
		case "/access":
			err = exec.Command("/usr/bin/open", "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility").Run()
			if err != nil {
				p.s.setStatus("请手动打开系统设置 → 隐私与安全性 → 辅助功能。")
			}
		case "/clear":
			p.s.mu.Lock()
			p.s.review = ""
			p.s.mu.Unlock()
		case "/quit":
			w.Header().Set("Content-Type", "text/plain; charset=utf-8")
			io.WriteString(w, "语音投递接收端已退出。")
			go p.stop()
			return
		default:
			http.NotFound(w, r)
			return
		}
		http.Redirect(w, r, "/", http.StatusSeeOther)
		return
	}
	if r.Method != "GET" || r.URL.Path != "/" {
		http.NotFound(w, r)
		return
	}
	p.s.mu.Lock()
	if time.Since(p.s.reviewAt) >= 5*time.Minute {
		p.s.review = ""
	}
	review, status := p.s.review, p.s.lastStatus
	p.s.mu.Unlock()
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	_ = panelTemplate.Execute(w, struct {
		Code, Status, CSRF, Review string
		Addresses                  []string
		Trusted                    bool
	}{
		p.s.code, status, p.csrf, review, lanAddresses(p.port), p.s.target.ready(),
	})
}
func listen(address string, port int) (net.Listener, error) {
	l, err := net.Listen("tcp4", fmt.Sprintf("%s:%d", address, port))
	if err != nil {
		l, err = net.Listen("tcp4", address+":0")
	}
	return l, err
}
func serve(openBrowser bool) error {
	desktop, err := openDesktop()
	if err != nil {
		return err
	}
	s, err := newReceiver(desktop)
	if err != nil {
		return err
	}
	admin, err := listen("127.0.0.1", 43820)
	if err != nil {
		return err
	}
	defer admin.Close()
	lan, err := listen("0.0.0.0", 43821)
	if err != nil {
		return err
	}
	defer lan.Close()
	var token [24]byte
	if _, err = rand.Read(token[:]); err != nil {
		return err
	}
	ctx, cancel := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer cancel()
	panel := panel{s: s, address: admin.Addr().String(), csrf: hex.EncodeToString(token[:]), port: lan.Addr().(*net.TCPAddr).Port, stop: cancel}
	newHTTP := func(handler http.Handler) *http.Server {
		return &http.Server{Handler: handler, ReadHeaderTimeout: 5 * time.Second, ReadTimeout: 12 * time.Second, WriteTimeout: 20 * time.Second, IdleTimeout: 5 * time.Second, MaxHeaderBytes: 8192,
			ErrorLog: log.New(io.Discard, "", 0)}
	}
	public, local := newHTTP(s), newHTTP(panel)
	errs := make(chan error, 2)
	go func() { errs <- public.Serve(lan) }()
	go func() { errs <- local.Serve(admin) }()
	controlURL := url.URL{Scheme: "http", Host: panel.address, Path: "/"}
	if openBrowser {
		cmd := exec.Command("/usr/bin/open", controlURL.String())
		if err := cmd.Start(); err == nil {
			go cmd.Wait()
		}
	}
	fmt.Println("语音投递控制页", controlURL.String())
	select {
	case <-ctx.Done():
	case err = <-errs:
	}
	closing, done := context.WithTimeout(context.Background(), 2*time.Second)
	defer done()
	_ = local.Shutdown(closing)
	_ = public.Shutdown(closing)
	if err != nil && err != http.ErrServerClosed {
		return err
	}
	return nil
}
func main() {
	openBrowser := true
	for _, arg := range os.Args[1:] {
		if arg == "-no-open" {
			openBrowser = false
		}
	}
	if err := serve(openBrowser); err != nil {
		fmt.Fprintln(os.Stderr, strings.TrimSpace(err.Error()))
		os.Exit(1)
	}
}
