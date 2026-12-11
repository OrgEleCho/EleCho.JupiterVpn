# JupiterVPN

一个用 .NET 和 Avalonia 编写的桌面 VPN 客户端，界面采用 Material 3 Expressive 风格。

## 功能

- **SSL VPN**：兼容华为 SSL VPN 协议，支持隧道模式、手动路由、UDP 数据通道
- **WireGuard**：基于 WireGuardNT，支持导入 / 编辑原始配置
- **Tailscale**：内置 Tailscale 引擎，不需要另装官方客户端；登录和连接分开，支持浏览器登录、授权密钥、自建 Headscale、出口节点、子网路由和 MagicDNS
- **DNS 分流**：在 Windows 上按域名把解析交给指定 DNS 服务器（NRPT）
- 多个连接同时在线、托盘常驻、开机自启动、断线重连、配置导入导出

## 平台

| 平台 | SSL VPN | WireGuard | Tailscale |
| --- | --- | --- | --- |
| Windows 10 / 11 | 支持 | 支持 | 支持（需要 Windows 10 2004 及以上） |
| macOS 14+ | 测试中 | 不支持 | 不支持 |

程序需要管理员权限运行（创建虚拟网卡、修改路由和 DNS）。

内置的 Tailscale 和官方 Tailscale 客户端不能同时运行（两者共用网卡和 DNS 设置），连接前请先退出官方客户端。

## 编译

需要 .NET 11 SDK。

Tailscale 引擎（`EleCho.JupiterVpn.Tailscale/native`，Go 代码）会在编译客户端时自动编译成 `jupiter_tailscale.dll`，为此还需要：

- [Go](https://go.dev/dl/) 1.21 以上（所需的 Go 版本会按 `go.mod` 自动下载）
- C 编译器：Windows 上用 MinGW 的 `gcc` 或 [Zig](https://ziglang.org/download/)；也可以用 `-p:TailscaleCC=...` 指定

不需要 Tailscale 时加上 `-p:EnableTailscale=false` 跳过。

```powershell
# 调试运行
dotnet run --project EleCho.JupiterVpn.Client

# Windows x64 NativeAOT 发布
.\Scripts\Publish-Windows.ps1

# macOS 交叉发布（需要 Zig，详见脚本说明）
.\Scripts\Publish-MacOS.ps1
```

## 项目结构

| 目录 | 说明 |
| --- | --- |
| `EleCho.JupiterVpn.Client` | 图形界面客户端 |
| `EleCho.JupiterVpn.SslVpn.Core` | SSL VPN 协议实现与虚拟网卡 |
| `EleCho.JupiterVpn.SslVpn.Cli` | SSL VPN 命令行客户端 |
| `EleCho.JupiterVpn.WireGuard.Core` | WireGuardNT 封装与网络配置 |
| `EleCho.JupiterVpn.Tailscale` | 内置 Tailscale：Go 引擎（`native/`）、编译步骤（`build/`）和 .NET 封装 |
| `Scripts` | 发布脚本、图标生成器 |

## 第三方组件

- [Wintun](https://www.wintun.net/)（`wintun.dll`）
- [WireGuardNT](https://git.zx2c4.com/wireguard-nt/about/)（`wireguard.dll`）
- [Tailscale](https://github.com/tailscale/tailscale)（BSD-3-Clause，编进 `jupiter_tailscale.dll`）
- [Avalonia](https://avaloniaui.net/)、[Material3Expressive.Avalonia](https://github.com/Shirasagi0012/Material3Expressive.Avalonia)

## 许可证

[MIT](LICENSE)
