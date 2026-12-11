//go:build android

package main

import "errors"

// startOptions 是 JtsStart 的参数（JSON）。
type startOptions struct {
	StateDir string
	TunName  string
	Port     uint16
	// TunFD 是 VpnService.Builder.establish() 得到的文件描述符。
	TunFD int
}

// Android 由 VpnService 提供 TUN 文件描述符，路由和 DNS 变化要通知 App 重建 VPN（照 tailscale-android 的做法），
// 这部分还没实现。
func newEngine(opts startOptions) (*engine, error) {
	return nil, errors.New("Android 版 Tailscale 还没有实现")
}

func (e *engine) close() {}

func firewallChild(string) int { return 1 }
