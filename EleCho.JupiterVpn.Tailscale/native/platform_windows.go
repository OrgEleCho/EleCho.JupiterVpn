package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"net/netip"
	"os"
	"sync"
	"time"
	"unsafe"

	"github.com/tailscale/wireguard-go/tun"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
	"golang.zx2c4.com/wireguard/windows/tunnel/winipcfg"

	"tailscale.com/net/netmon"
	"tailscale.com/net/tstun"
	"tailscale.com/types/logger"
	"tailscale.com/wf"
)

func defaultTunName() string { return "Jupiter Tailscale" }

var mtaOnce sync.Once

func beforeStart() error {
	// Tailscale 的部分代码（例如设置网络类别）假设进程里已经有 MTA。
	// 不能像 tailscaled 那样调用 com.StartRuntime，它会改整个进程的 COM 安全设置，影响宿主程序。
	mtaOnce.Do(func() {
		var cookie uintptr
		proc := windows.NewLazySystemDLL("ole32.dll").NewProc("CoIncrementMTAUsage")
		if proc.Find() == nil {
			proc.Call(uintptr(unsafe.Pointer(&cookie)))
		}
	})
	return checkOfficialTailscale()
}

// checkOfficialTailscale：内置的 Tailscale 和官方客户端共用网卡 GUID、注册表键和 DNS 规则，不能同时运行。
func checkOfficialTailscale() error {
	m, err := mgr.Connect()
	if err != nil {
		return nil // 查不了服务状态时不拦着
	}
	defer m.Disconnect()
	s, err := m.OpenService("Tailscale")
	if err != nil {
		return nil // 没装官方客户端
	}
	defer s.Close()
	st, err := s.Query()
	if err != nil || st.State == svc.Stopped {
		return nil
	}
	return errors.New("官方 Tailscale 客户端正在运行，两者不能同时使用。请先在官方客户端里断开并退出，或者停止 \"Tailscale\" 服务")
}

// createTun 和 tailscaled 一样，在 Windows 上重试几次：刚开机或网卡安装服务繁忙时，wintun 偶尔会创建失败。
func createTun(logf logger.Logf, tunName string) (tun.Device, string, error) {
	deadline := time.Now().Add(30 * time.Second)
	for {
		dev, devName, err := tstun.New(logf, tunName)
		if err == nil {
			return dev, devName, nil
		}
		if errors.Is(err, windows.ERROR_MOD_NOT_FOUND) {
			return nil, "", fmt.Errorf("创建网卡 %q 需要 wintun.dll（放在程序目录或 System32 里）: %w", tunName, err)
		}
		if time.Now().After(deadline) {
			tstun.Diagnose(logf, tunName, err)
			return nil, "", fmt.Errorf("创建网卡 %q 失败: %w", tunName, err)
		}
		logf("创建网卡 %q 失败，稍后重试: %v", tunName, err)
		time.Sleep(2 * time.Second)
	}
}

func afterTunCreated(tunName, devName string) {
	// Tailscale 默认按名字 "Tailscale" 识别自己的网卡，这里告诉它真正的名字。
	netmon.SetTailscaleInterfaceProps(tunName, 0)
}

// firewallChild 与 tailscaled 的 beFirewallKillswitch 相同：启用 WFP 防火墙，
// 然后从标准输入读取允许的路由（每行一个 JSON 数组），直到父进程关闭标准输入。
func firewallChild(guidStr string) int {
	log.SetFlags(0)
	guid, err := windows.GUIDFromString(guidStr)
	if err != nil {
		log.Printf("invalid GUID %q: %v", guidStr, err)
		return 1
	}
	luid, err := winipcfg.LUIDFromGUID(&guid)
	if err != nil {
		log.Printf("no interface with GUID %q: %v", guidStr, err)
		return 1
	}
	fw, err := wf.New(uint64(luid))
	if err != nil {
		log.Printf("failed to enable firewall: %v", err)
		return 1
	}
	dec := json.NewDecoder(os.Stdin)
	for {
		var routes []netip.Prefix
		if err := dec.Decode(&routes); err != nil {
			return 0 // 父进程退出或要求结束
		}
		if err := fw.UpdatePermittedRoutes(routes); err != nil {
			log.Printf("failed to update routes: %v", err)
			return 1
		}
	}
}
