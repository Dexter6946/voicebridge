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
	"runtime"
	"sort"
	"strings"
	"sync/atomic"
	"syscall"
	"time"

	"voicebridge/agents"
	"voicebridge/mac/internal/appbundle"
)

//go:embed control.html
var htmlSource string
var panelTemplate = template.Must(template.New("panel").Parse(htmlSource))

//go:embed Info.plist
var bundleInfo []byte

//go:embed linux-version.txt
var linuxVersion string

const linuxHost = runtime.GOOS == "linux"

var version = func() string {
	if linuxHost {
		return strings.TrimSpace(linuxVersion)
	}
	value, _ := appbundle.Version(bundleInfo)
	return value
}()

type panel struct {
	s             *receiver
	address, csrf string
	port          int
	stop          func()
	updateStatus  func() string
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
	w.Header().Set("Content-Security-Policy", "default-src 'none'; style-src 'unsafe-inline'; script-src 'self'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'")
	if r.Method == "GET" && r.URL.Path == "/connection" {
		update := ""
		if p.updateStatus != nil {
			update = p.updateStatus()
		}
		sendJSON(w, http.StatusOK, struct {
			Connected bool   `json:"connected"`
			Update    string `json:"update,omitempty"`
		}{Connected: p.s.phoneConnected(time.Now()), Update: update})
		return
	}
	if r.Method == "GET" && r.URL.Path == "/app.js" {
		w.Header().Set("Content-Type", "text/javascript; charset=utf-8")
		io.WriteString(w, `document.querySelectorAll('[data-copy]').forEach(b=>b.addEventListener('click',async()=>{const t=document.getElementById(b.dataset.copy);try{await navigator.clipboard.writeText(t.textContent);b.textContent='已复制';}catch{const r=document.createRange();r.selectNodeContents(t);const s=getSelection();s.removeAllRanges();s.addRange(r);const key=navigator.platform.includes('Mac')?'⌘C':'Ctrl+C';b.textContent='已选中，按 '+key+' 复制';}}));

const phone = document.getElementById('phone-connection');
const update = document.getElementById('receiver-update');
async function updateConnection() {
  const controller = new AbortController();
  const timeout = setTimeout(() => controller.abort(), 3000);
  let connected = false;
  try {
    const response = await fetch('/connection', {cache: 'no-store', signal: controller.signal});
    if (response.ok) {
      const state = await response.json();
      connected = state.connected === true;
      if (update) {
        const message = state.update || '';
        if (update.textContent !== message) update.textContent = message;
        update.hidden = !message;
      }
    }
  } catch (_) {
    // A control page left open after the receiver stops should show offline.
  } finally {
    clearTimeout(timeout);
  }
  const label = connected ? '手机已连接' : '手机未连接';
  if (phone.textContent !== label) phone.textContent = label;
  phone.classList.toggle('phone-connected', connected);
  setTimeout(updateConnection, 1500);
}
if (phone) updateConnection();`)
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
			if linuxHost {
				http.NotFound(w, r)
				return
			}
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
			io.WriteString(w, "Vibe 声桥接收端已退出。")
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
	update := ""
	if p.updateStatus != nil {
		update = p.updateStatus()
	}
	platform := "Mac"
	if linuxHost {
		platform = "Linux"
	}
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	_ = panelTemplate.Execute(w, struct {
		Code, Status, CSRF, Review, Version, Platform, Update string
		Addresses                                             []string
		Trusted, Linux, PhoneConnected, UpdateEnabled         bool
	}{
		Code: p.s.code, Status: status, CSRF: p.csrf, Review: review,
		Version: version, Platform: platform, Addresses: lanAddresses(p.port), Update: update, UpdateEnabled: p.updateStatus != nil,
		Trusted: p.s.target.ready(), Linux: linuxHost, PhoneConnected: p.s.phoneConnected(time.Now()),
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
	if closer, ok := desktop.(io.Closer); ok {
		defer closer.Close()
	}
	s, err := newReceiver(desktop)
	if err != nil {
		return err
	}
	update, err := prepareMacReceiverUpdate(s)
	if err != nil {
		return err
	}
	if update != nil && update.unlock != nil {
		defer update.unlock()
	}
	if !linuxHost {
		s.agents = agents.NewWithDesktopPresence(s.agentIsRunning)
		defer s.agents.Close()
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
	var quitFromPanel atomic.Bool
	panel := panel{
		s: s, address: admin.Addr().String(), csrf: hex.EncodeToString(token[:]), port: lan.Addr().(*net.TCPAddr).Port,
		stop: func() {
			quitFromPanel.Store(true)
			cancel()
		},
	}
	var updateDone chan struct{}
	if update != nil {
		panel.updateStatus = update.status
		if update.updater != nil {
			updateDone = make(chan struct{})
			go func() {
				defer close(updateDone)
				update.updater.run(ctx)
			}()
		}
	}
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
		browser := "/usr/bin/open"
		if linuxHost {
			browser = "xdg-open"
		}
		cmd := exec.Command(browser, controlURL.String())
		if err := cmd.Start(); err == nil {
			go cmd.Wait()
		}
	}
	fmt.Println("Vibe 声桥控制页", controlURL.String())
	select {
	case <-ctx.Done():
	case err = <-errs:
	}
	cancel()
	closing, done := context.WithTimeout(context.Background(), 2*time.Second)
	defer done()
	localDone := local.Shutdown(closing)
	publicDone := public.Shutdown(closing)
	if updateDone != nil {
		select {
		case <-updateDone:
		case <-closing.Done():
		}
	}
	if err != nil && err != http.ErrServerClosed {
		return err
	}
	if quitFromPanel.Load() && update != nil && localDone == nil && publicDone == nil {
		update.install()
	}
	return nil
}

func main() {
	if handled, err := handleMacUpdateInstall(os.Args[1:]); handled {
		if err != nil {
			log.Print(err)
			os.Exit(1)
		}
		return
	}
	openBrowser := true
	for _, arg := range os.Args[1:] {
		switch arg {
		case "-no-open":
			openBrowser = false
		case "-version", "--version":
			fmt.Println("Vibe 声桥", version)
			return
		}
	}
	if err := serve(openBrowser); err != nil {
		fmt.Fprintln(os.Stderr, strings.TrimSpace(err.Error()))
		os.Exit(1)
	}
}
