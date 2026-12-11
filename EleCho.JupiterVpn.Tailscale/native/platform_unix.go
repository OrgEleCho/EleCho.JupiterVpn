//go:build !windows && !android

package main

import (
	"fmt"
	"runtime"

	"github.com/tailscale/wireguard-go/tun"

	"tailscale.com/net/netmon"
	"tailscale.com/net/tstun"
	"tailscale.com/types/logger"
)

func defaultTunName() string {
	if runtime.GOOS == "darwin" {
		return "utun" // 由系统分配一个空闲的 utunN
	}
	return "tailscale0"
}

func beforeStart() error { return nil }

func createTun(logf logger.Logf, tunName string) (tun.Device, string, error) {
	dev, devName, err := tstun.New(logf, tunName)
	if err != nil {
		tstun.Diagnose(logf, tunName, err)
		return nil, "", fmt.Errorf("创建网卡 %q 失败（需要 root 权限）: %w", tunName, err)
	}
	return dev, devName, nil
}

func afterTunCreated(tunName, devName string) {
	if runtime.GOOS == "linux" {
		netmon.SetTailscaleInterfaceProps(devName, 0)
	}
}

func firewallChild(string) int {
	return 1 // 只有 Windows 会这样启动子进程
}
