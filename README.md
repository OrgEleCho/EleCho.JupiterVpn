<p align="center">
  <img src="Scripts/icon/logo-1024.png" width="112" alt="JupiterVPN">
</p>

<h1 align="center">JupiterVPN</h1>

<p align="center">
  把 SSL VPN、WireGuard 和 Tailscale 放进同一个客户端的 Windows 桌面 VPN 工具
</p>

<p align="center">
  <a href="https://github.com/OrgEleCho/EleCho.JupiterVpn/releases/latest"><img src="https://img.shields.io/github/v/release/OrgEleCho/EleCho.JupiterVpn?label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC" alt="最新版本"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/OrgEleCho/EleCho.JupiterVpn?label=%E8%AE%B8%E5%8F%AF%E8%AF%81" alt="许可证"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D6?logo=windows" alt="Windows 10 / 11">
  <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet" alt=".NET 11">
</p>

## 预览

![JupiterVPN 的 Tailscale 配置：登录后、连接前就能看到账号和 tailnet 信息](docs/screenshot.png)

## 功能

- **SSL VPN**：兼容华为 SSL VPN（UniVPN）协议，支持隧道模式、手动路由和 UDP 数据通道
- **WireGuard**：基于 WireGuardNT 内核驱动，可以导入 `.conf` 文件，也可以直接编辑原始配置
- **Tailscale**：内置 Tailscale 引擎，不用另装官方客户端
  - 登录和连接分开：登录后就能看到账号和 tailnet 信息，需要时再连接
  - 支持浏览器登录、授权密钥（`tskey-auth-...`）和自建 [Headscale](https://github.com/juanfont/headscale)
  - 连接后显示设备列表（在线状态、直连还是中继），可以选择出口节点、接受子网路由，支持 MagicDNS
- **DNS 分流**：按域名把解析交给指定的 DNS 服务器（Windows NRPT）
- 多个连接同时在线、托盘常驻、开机自启动、断线自动重连、配置导入导出
- Material 3 Expressive 界面，可以换主题色，支持浅色 / 深色
- NativeAOT 编译，不需要安装 .NET 运行时

## 下载

到 [Releases](https://github.com/OrgEleCho/EleCho.JupiterVpn/releases) 下载 `JupiterVpn-<版本>-win-x64.zip`，解压到任意目录，运行 `JupiterVpn.exe`。

- 系统要求：Windows 10 / 11 x64；使用 Tailscale 需要 Windows 10 2004 及以上
- 程序需要**管理员权限**（创建虚拟网卡、修改路由和 DNS），启动时会弹出 UAC 确认

## 使用

### 添加配置

点配置列表右上角的 **+**，选择协议并填写服务器信息。WireGuard 也可以直接导入 `.conf` 文件。选中配置后点 **连接**。

### Tailscale

1. 新建 Tailscale 配置。使用官方服务器时控制服务器留空；自建 Headscale 时填它的地址。
2. 在状态页点 **登录**，在打开的浏览器页面里完成授权（填了授权密钥则不需要浏览器）。
3. 登录后状态页会显示账号、tailnet、MagicDNS 后缀等信息，此时还没有接管网络。
4. 点 **连接** 接入 tailnet，之后可以在状态页查看设备、选择出口节点。

每个 Tailscale 配置单独保存登录状态，可以分别登录不同的 tailnet 或 Headscale。同一时间只能连接一个 Tailscale 配置，但可以和 SSL VPN、WireGuard 同时在线。

### DNS 分流

在 **DNS** 页添加规则，把某些域名（例如 `.corp.example.com`）的解析交给指定的 DNS 服务器。规则写在系统的 NRPT 里，对所有程序生效。Tailscale 的 MagicDNS 规则也会显示在这里，由 Tailscale 自己管理，只读。

## 常见问题

**为什么需要管理员权限？**
创建虚拟网卡、添加路由、修改 DNS 设置都需要管理员权限。

**能和官方 Tailscale 客户端一起用吗？**
不能同时运行。两者共用同一块网卡和同一套 DNS 设置，连接前请先在官方客户端里断开并退出（或停止 `Tailscale` 服务）。

**首次运行时 Windows 提示"已保护你的电脑"？**
程序没有代码签名，SmartScreen 会拦一下。点 **更多信息 → 仍要运行** 即可。

**配置和日志保存在哪里？**
`%LocalAppData%\EleCho.JupiterVpn`：`profiles.json` 是配置，`logs` 是日志，`tailscale` 是各 Tailscale 配置的登录状态。

## 平台支持

| 平台 | SSL VPN | WireGuard | Tailscale |
| --- | :---: | :---: | :---: |
| Windows 10 / 11 x64 | ✅ | ✅ | ✅ |
| macOS 14+ | 测试中 | — | — |

## 从源码编译

需要：

- [.NET 11 SDK](https://dotnet.microsoft.com/download)
- [Go](https://go.dev/dl/) 1.21 以上：编译内置的 Tailscale 引擎，所需的 Go 版本会按 `go.mod` 自动下载
- C 编译器：MinGW 的 `gcc` 或 [Zig](https://ziglang.org/download/)，任选一个

```powershell
# 调试运行
dotnet run --project EleCho.JupiterVpn.Client

# 发布 Windows x64 版（NativeAOT）
.\Scripts\Publish-Windows.ps1

# 不需要 Tailscale 时可以跳过它（就不需要 Go 和 C 编译器了）
dotnet build EleCho.JupiterVpn.Client -p:EnableTailscale=false
```

Tailscale 引擎（`EleCho.JupiterVpn.Tailscale/native`，Go 代码）会在编译客户端时自动编译成 `jupiter_tailscale.dll`，用 `-p:TailscaleCC=...` 可以指定 C 编译器。

## 项目结构

| 目录 | 说明 |
| --- | --- |
| `EleCho.JupiterVpn.Client` | 图形界面客户端（Avalonia） |
| `EleCho.JupiterVpn.SslVpn.Core` | SSL VPN 协议实现与虚拟网卡 |
| `EleCho.JupiterVpn.SslVpn.Cli` | SSL VPN 命令行客户端 |
| `EleCho.JupiterVpn.WireGuard.Core` | WireGuardNT 封装与网络配置 |
| `EleCho.JupiterVpn.Tailscale` | 内置 Tailscale：Go 引擎（`native/`）、编译步骤（`build/`）和 .NET 封装 |
| `Scripts` | 发布脚本、图标生成器 |

## 第三方组件

- [Tailscale](https://github.com/tailscale/tailscale)（BSD-3-Clause，编进 `jupiter_tailscale.dll`）
- [WireGuardNT](https://git.zx2c4.com/wireguard-nt/about/)（`wireguard.dll`）
- [Wintun](https://www.wintun.net/)（`wintun.dll`）
- [Avalonia](https://avaloniaui.net/)、[Material3Expressive.Avalonia](https://github.com/Shirasagi0012/Material3Expressive.Avalonia)

## 许可证

[MIT](LICENSE)
