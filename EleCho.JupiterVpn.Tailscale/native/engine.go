//go:build !android

package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
	"runtime"

	_ "tailscale.com/feature/condregister" // osrouter（router.New 依赖它）、portmapper 等

	"tailscale.com/control/controlclient"
	"tailscale.com/envknob"
	"tailscale.com/ipn"
	"tailscale.com/ipn/ipnauth"
	"tailscale.com/ipn/ipnlocal"
	"tailscale.com/ipn/localapi"
	"tailscale.com/ipn/store"
	"tailscale.com/net/dns"
	"tailscale.com/net/dnsfallback"
	"tailscale.com/net/netmon"
	"tailscale.com/net/tsdial"
	"tailscale.com/tsd"
	"tailscale.com/types/logid"
	"tailscale.com/wgengine"
	"tailscale.com/wgengine/netstack"
	"tailscale.com/wgengine/router"
)

// startOptions 是 JtsStart 的参数（JSON）。
type startOptions struct {
	// StateDir 保存登录状态（tailscaled.state）和 DERP 缓存的目录。
	StateDir string
	// TunName 是网卡名。为空时用平台默认值（Windows "Jupiter Tailscale"，Linux "tailscale0"，macOS "utun"）。
	TunName string
	// Port 是 WireGuard 的 UDP 端口，0 表示自动选择。
	Port uint16
}

// handleSubnetsInNetstack 与 tailscaled 一致：Windows 和 macOS 上子网路由的流量交给 netstack 处理。
func handleSubnetsInNetstack() bool {
	return runtime.GOOS == "windows" || runtime.GOOS == "darwin"
}

func newEngine(opts startOptions) (_ *engine, retErr error) {
	if opts.StateDir == "" {
		return nil, errors.New("StateDir 不能为空")
	}
	tunName := opts.TunName
	if tunName == "" {
		tunName = defaultTunName()
	}
	logf := newLogf()

	if err := beforeStart(); err != nil {
		return nil, err
	}

	// 不上传日志（也没有编进 logtail），并在 Hostinfo 里如实告诉控制服务器。
	envknob.SetNoLogsNoSupport()

	sys := tsd.NewSystem()
	bus := sys.Bus.Get()
	ht := sys.HealthTracker.Get()

	e := &engine{sys: sys}
	defer func() {
		if retErr != nil {
			e.close()
		}
	}()

	netMon, err := netmon.New(bus, logf)
	if err != nil {
		return nil, fmt.Errorf("netmon: %w", err)
	}
	e.netMon = netMon
	sys.Set(netMon)

	// 清理上次异常退出留下的路由和 DNS（Windows 上按 GUID 清理，这里传网卡名不起作用，由 NRPT 数据库在启动时清理）。
	dns.CleanUp(logf, netMon, bus, ht, tunName)
	router.CleanUp(logf, netMon, tunName)

	dialer := &tsdial.Dialer{Logf: logf}
	dialer.SetBus(bus)
	sys.Set(dialer)

	dev, devName, err := createTun(logf, tunName)
	if err != nil {
		return nil, err
	}
	afterTunCreated(tunName, devName)

	r, err := router.New(logf, dev, netMon, ht, bus)
	if err != nil {
		dev.Close()
		return nil, fmt.Errorf("router: %w", err)
	}
	osDNS, err := dns.NewOSConfigurator(logf, ht, bus, sys.PolicyClientOrDefault(), sys.ControlKnobs(), devName)
	if err != nil {
		dev.Close()
		r.Close()
		return nil, fmt.Errorf("dns: %w", err)
	}
	sys.Set(r)

	ht.SetMetricsRegistry(sys.UserMetricsRegistry())
	eng, err := wgengine.NewUserspaceEngine(logf, wgengine.Config{
		Tun:           dev,
		Router:        r,
		DNS:           osDNS,
		ListenPort:    opts.Port,
		NetMon:        netMon,
		HealthTracker: ht,
		ExtraRootCAs:  sys.ExtraRootCAs,
		Metrics:       sys.UserMetricsRegistry(),
		Dialer:        dialer,
		SetSubsystem:  sys.Set,
		ControlKnobs:  sys.ControlKnobs(),
		EventBus:      bus,
	})
	if err != nil {
		dev.Close()
		r.Close()
		return nil, fmt.Errorf("wgengine: %w", err)
	}
	sys.Set(eng)
	sys.NetstackRouter.Set(handleSubnetsInNetstack())

	// MagicDNS（100.100.100.100）由 netstack 应答，即使用真实网卡也必须有。
	ns, err := netstack.Create(logf, sys.Tun.Get(), eng, sys.MagicSock.Get(), dialer, sys.DNSManager.Get(), sys.ProxyMapper())
	if err != nil {
		eng.Close()
		return nil, fmt.Errorf("netstack: %w", err)
	}
	ns.SetMetricsRegistry(sys.UserMetricsRegistry())
	sys.Set(ns)
	ns.ProcessLocalIPs = false
	ns.ProcessSubnets = handleSubnetsInNetstack()

	st, err := store.New(logf, filepath.Join(opts.StateDir, "tailscaled.state"))
	if err != nil {
		eng.Close()
		return nil, fmt.Errorf("state store: %w", err)
	}
	sys.Set(st)

	if w, ok := sys.Tun.GetOK(); ok {
		w.Start()
	}

	lb, err := ipnlocal.NewLocalBackend(logf, logid.PublicID{}, sys, controlclient.LocalBackendStartKeyOSNeutral)
	if err != nil {
		eng.Close()
		return nil, fmt.Errorf("backend: %w", err)
	}
	e.lb = lb
	lb.SetVarRoot(opts.StateDir)
	dnsfallback.SetCachePath(filepath.Join(opts.StateDir, "derpmap.cached.json"), logf)
	if err := ns.Start(lb); err != nil {
		return nil, fmt.Errorf("netstack start: %w", err)
	}

	e.lapi = localapi.NewHandler(localapi.HandlerConfig{
		Actor:    ipnauth.Self,
		Backend:  lb,
		Logf:     logf,
		LogID:    logid.PublicID{},
		EventBus: bus,
	})
	e.lapi.PermitRead = true
	e.lapi.PermitWrite = true

	// 先开始转发通知，再恢复上次的登录，免得漏掉最初的状态变化。
	e.startWatch()

	// 之前登录过就自动恢复（和 tailscaled 一样）。
	if lb.Prefs().Valid() {
		if err := lb.Start(ipn.Options{}); err != nil {
			logf("恢复上次的登录失败: %v", err)
		}
	}
	return e, nil
}

// startWatch 把 LocalBackend 的通知以 JSON 转发给调用方。设备列表等完整信息由调用方通过 LocalAPI status 读取。
func (e *engine) startWatch() {
	ctx, cancel := context.WithCancel(context.Background())
	e.cancelWatch = cancel
	e.watchDone = make(chan struct{})
	mask := ipn.NotifyInitialState | ipn.NotifyInitialPrefs | ipn.NotifyInitialHealthState | ipn.NotifyPeerChanges
	go func() {
		defer close(e.watchDone)
		e.lb.WatchNotifications(ctx, mask, nil, func(n *ipn.Notify) bool {
			if b, err := json.Marshal(n); err == nil {
				emit(eventNotify, b)
			}
			return true
		})
	}()
}

func (e *engine) close() {
	if e.cancelWatch != nil {
		e.cancelWatch()
		<-e.watchDone
	}
	if e.lb != nil {
		// Shutdown 会关闭 wgengine，进而关闭路由、DNS 和网卡。
		e.lb.Shutdown()
	}
	if e.netMon != nil {
		e.netMon.Close()
	}
	e.sys.Bus.Get().Close()
}
