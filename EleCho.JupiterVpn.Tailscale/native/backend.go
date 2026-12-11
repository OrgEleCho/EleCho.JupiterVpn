package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"time"

	"tailscale.com/ipn"
	"tailscale.com/ipn/ipnlocal"
	"tailscale.com/ipn/localapi"
	"tailscale.com/net/netmon"
	"tailscale.com/tailcfg"
	"tailscale.com/tsd"
	"tailscale.com/types/logger"
)

// engine 是一个运行中的 Tailscale 实例：网卡、路由、DNS、WireGuard 和 LocalBackend。
type engine struct {
	sys    *tsd.System
	netMon *netmon.Monitor
	lb     *ipnlocal.LocalBackend
	lapi   *localapi.Handler

	cancelWatch context.CancelFunc
	watchDone   chan struct{}
}

var (
	engineMu sync.Mutex
	current  *engine
)

func startEngine(opts startOptions) error {
	engineMu.Lock()
	defer engineMu.Unlock()
	if current != nil {
		return errors.New("Tailscale 已经在运行")
	}
	e, err := newEngine(opts)
	if err != nil {
		return err
	}
	current = e
	return nil
}

func stopEngine() error {
	engineMu.Lock()
	defer engineMu.Unlock()
	if current == nil {
		return nil
	}
	current.close()
	current = nil
	return nil
}

func runningEngine() (*engine, error) {
	engineMu.Lock()
	defer engineMu.Unlock()
	if current == nil || current.lb == nil {
		return nil, errors.New("Tailscale 没有运行")
	}
	return current, nil
}

// upOptions 是 JtsUp 的参数（JSON）。
type upOptions struct {
	// ControlURL 是控制服务器地址，为空时使用官方服务器；填 Headscale 的地址即可接入自建服务器。
	ControlURL string
	// AuthKey 是预授权密钥，填了就不需要浏览器登录。
	AuthKey string
	// Hostname 是在 tailnet 里显示的设备名，为空时使用系统主机名。
	Hostname string
	// AcceptRoutes 接受其它设备通告的子网路由。
	AcceptRoutes bool
	// AcceptDNS 使用 tailnet 下发的 DNS 设置（MagicDNS 等）。
	AcceptDNS bool
	// ExitNodeID 是要使用的出口节点（StableNodeID），为空表示不用。
	ExitNodeID string
	// ExitNodeAllowLANAccess 使用出口节点时仍然可以直接访问本地局域网。
	ExitNodeAllowLANAccess bool
	// WantRunning 为 false 时只登录不连接：登录完成后停在 Stopped 状态，不接管路由和 DNS。
	WantRunning bool
	// Login 为 true 且没有 AuthKey、还没登录时，发起浏览器登录（链接通过 Notify.BrowseToURL 送出）。
	Login bool
}

// up 与 tailscale up 的做法一致：从默认设置出发，用 Start 替换保存的设置（登录凭据保留），需要时发起浏览器登录。
// 连接时（Login=false）如果登录已失效，状态会变成 NeedsLogin，由调用方提示用户重新登录。
func up(opts upOptions) error {
	e, err := runningEngine()
	if err != nil {
		return err
	}
	p := ipn.NewPrefs()
	if opts.ControlURL != "" {
		p.ControlURL = opts.ControlURL
	}
	p.Hostname = opts.Hostname
	p.RouteAll = opts.AcceptRoutes
	p.CorpDNS = opts.AcceptDNS
	p.ExitNodeID = tailcfg.StableNodeID(opts.ExitNodeID)
	p.ExitNodeAllowLANAccess = opts.ExitNodeAllowLANAccess
	p.WantRunning = opts.WantRunning
	if err := e.lb.Start(ipn.Options{UpdatePrefs: p, AuthKey: opts.AuthKey}); err != nil {
		return err
	}
	// 已经登录过（有节点密钥）时状态是 Stopped / Starting / Running，不要重新授权。
	if st := e.lb.State(); opts.Login && opts.AuthKey == "" && (st == ipn.NeedsLogin || st == ipn.NoState) {
		return e.lb.StartLoginInteractive(context.Background())
	}
	return nil
}

// localAPITimeout 防止调用方误用流式接口（例如 watch-ipn-bus）时一直阻塞。
const localAPITimeout = 2 * time.Minute

func localAPI(method, path string, body []byte) (int, []byte) {
	e, err := runningEngine()
	if err != nil {
		return 0, []byte(err.Error())
	}

	path = strings.TrimPrefix(path, "/")
	path = strings.TrimPrefix(path, "localapi/v0/")
	// Host 必须是 local-tailscaled.sock（或为空），否则 LocalAPI 返回 403。
	req, err := http.NewRequest(method, "http://local-tailscaled.sock/localapi/v0/"+path, bytes.NewReader(body))
	if err != nil {
		return 0, []byte(err.Error())
	}
	if len(body) > 0 {
		req.Header.Set("Content-Type", "application/json")
	}
	ctx, cancel := context.WithTimeout(context.Background(), localAPITimeout)
	defer cancel()
	req = req.WithContext(ctx)

	rec := httptest.NewRecorder()
	e.lapi.ServeHTTP(rec, req)
	resp, _ := io.ReadAll(rec.Result().Body)
	return rec.Code, resp
}

// newLogf 把 Tailscale 的日志（包括直接写全局 log 包的那部分）转给调用方。
func newLogf() logger.Logf {
	w := logWriter{}
	log.SetFlags(0)
	log.SetOutput(w)
	return func(format string, args ...any) {
		emit(eventLog, []byte(strings.TrimRight(fmt.Sprintf(format, args...), "\n")))
	}
}

type logWriter struct{}

func (logWriter) Write(p []byte) (int, error) {
	emit(eventLog, bytes.TrimRight(p, "\n"))
	return len(p), nil
}
