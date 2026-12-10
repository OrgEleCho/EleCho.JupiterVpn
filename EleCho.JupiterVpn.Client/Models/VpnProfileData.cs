// EleCho.JupiterVpn.Client - VPN 配置模型

using System;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.SslVpn;

namespace EleCho.JupiterVpn.Client.Models;

/// <summary>
/// VPN 协议类型
/// </summary>
public enum VpnProtocolType
{
    SSLVPN,
    WireGuard
}

/// <summary>
/// VPN 连接状态
/// </summary>
public enum VpnConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Disconnecting,
    Error
}

/// <summary>
/// VPN 配置基类（用于序列化）
/// </summary>
[JsonDerivedType(typeof(SslVpnProfileData), "sslvpn")]
[JsonDerivedType(typeof(WireGuardProfileData), "wireguard")]
public abstract class VpnProfileData
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public abstract VpnProtocolType Protocol { get; }
    public string AdapterName { get; set; } = "";
    public bool AutoConnectOnStartup { get; set; }
    public bool InfiniteReconnect { get; set; }
}

/// <summary>
/// SSLVPN 配置数据
/// </summary>
public sealed class SslVpnProfileData : VpnProfileData
{
    public override VpnProtocolType Protocol => VpnProtocolType.SSLVPN;
    public string Server { get; set; } = "";
    public int Port { get; set; } = 10443;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public int AdapterMtu { get; set; } = 1400;
    public bool UseDefaultGateway { get; set; }
    /// <summary>是否只使用下面的手动路由，而忽略服务端下发路由。</summary>
    public bool UseManualRoutes { get; set; }
    /// <summary>手动 IPv4 CIDR 路由，每行一条。</summary>
    public string ManualRoutes { get; set; } = "";
    public bool UsePrivateNetworkProfile { get; set; } = true;
    public bool ValidateServerCertificate { get; set; }

    // Core VpnConfig knobs (advanced)
    public int ConnectTimeout { get; set; } = 30000;
    public int HeartbeatInterval { get; set; } = 15000;
    public int TcpMssClamp { get; set; } = 1200;
    public int UdpSendWorkers { get; set; } = 1;
    public bool DisableAdapterOffloads { get; set; } = false;

    public int TunnelMode { get; set; } = 0;
    public int RouteCoverType { get; set; } = 0;
    public int GmAlgorithmSel { get; set; } = 0;

    public bool EnableActiveHealthProbe { get; set; } = true;
    public ActiveHealthProbeMode ActiveHealthProbeMode { get; set; } = ActiveHealthProbeMode.IcmpPing;
    public string? ActiveHealthProbeTargetIp { get; set; }
    public int ActiveHealthProbeTimeoutMs { get; set; } = 1500;
    public int ActiveHealthProbeFailThreshold { get; set; } = 3;

    public bool EnableTcpKeepAlive { get; set; } = true;
    public int TcpKeepAliveTimeMs { get; set; } = 30000;
    public int TcpKeepAliveIntervalMs { get; set; } = 10000;
    public int TcpKeepAliveRetryCount { get; set; } = 3;
}

/// <summary>
/// WireGuard 配置数据
/// </summary>
public sealed class WireGuardProfileData : VpnProfileData
{
    public override VpnProtocolType Protocol => VpnProtocolType.WireGuard;
    public string PrivateKey { get; set; } = "";
    public string ServerPublicKey { get; set; } = "";
    public string? PresharedKey { get; set; }
    public string ServerEndpoint { get; set; } = "";
    public int ServerPort { get; set; } = 51820;
    public string Address { get; set; } = "";
    public string Dns { get; set; } = "";
    public string AllowedIPs { get; set; } = "0.0.0.0/0";
    public int PersistentKeepalive { get; set; } = 25;
    public int Mtu { get; set; } = 0;
    public bool UsePrivateNetworkProfile { get; set; } = true;
}
