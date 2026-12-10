// EleCho.JupiterVpn.Client - VPN 配置 ViewModel

using System;
using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.SslVpn;

namespace EleCho.JupiterVpn.Client.Models;

/// <summary>
/// VPN 配置 ViewModel 基类
/// </summary>
public abstract partial class VpnProfile : ObservableObject
{
    [ObservableProperty] public partial Guid Id { get; set; } = Guid.NewGuid();
    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string AdapterName { get; set; } = "JupiterVPN";
    [ObservableProperty] public partial string LastError { get; set; } = "";
    [ObservableProperty] public partial string StatusMessage { get; set; } = "";
    [ObservableProperty] public partial bool AutoConnectOnStartup { get; set; }
    [ObservableProperty] public partial bool InfiniteReconnect { get; set; }

    /// <summary>
    /// 连接状态 — 唯一权威来源。
    /// UI 绑定此属性直接读取颜色/文字。
    /// IsConnected / IsConnecting / HasError 为只读便利属性。
    /// </summary>
    [ObservableProperty] public partial VpnConnectionState ConnectionState { get; set; } = VpnConnectionState.Disconnected;

    // 便利只读属性：保持编译兼容性以及 CanExecute / HasActiveConnections 等处可读
    public bool IsConnected => ConnectionState == VpnConnectionState.Connected;
    public bool IsConnecting => ConnectionState == VpnConnectionState.Connecting;
    public bool HasError => ConnectionState == VpnConnectionState.Error;

    /// <summary>正在连接或断开</summary>
    public bool IsTransitioning => ConnectionState is VpnConnectionState.Connecting or VpnConnectionState.Disconnecting;

    /// <summary>未连接 (列表里不显示状态标签)</summary>
    public bool IsIdle => ConnectionState == VpnConnectionState.Disconnected;

    partial void OnConnectionStateChanged(VpnConnectionState value)
    {
        // 一次性通知所有派生属性，确保 UI 原子刷新
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsTransitioning));
        OnPropertyChanged(nameof(IsIdle));
    }

    public abstract VpnProtocolType ProtocolType { get; }
    public string Protocol => ProtocolType.ToString();
    public abstract string DisplayServer { get; }
    public abstract VpnProfileData ToData();
}

/// <summary>
/// SSLVPN 配置
/// </summary>
public partial class SslVpnProfile : VpnProfile
{
    public override VpnProtocolType ProtocolType => VpnProtocolType.SSLVPN;

    [ObservableProperty] public partial string Server { get; set; } = "";
    [ObservableProperty] public partial int Port { get; set; } = 10443;
    [ObservableProperty] public partial string Username { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial int AdapterMtu { get; set; } = 1400;
    [ObservableProperty] public partial bool UseDefaultGateway { get; set; }
    [ObservableProperty] public partial bool UseManualRoutes { get; set; }
    [ObservableProperty] public partial string ManualRoutes { get; set; } = "";
    [ObservableProperty] public partial bool UsePrivateNetworkProfile { get; set; } = true;
    [ObservableProperty] public partial bool ValidateServerCertificate { get; set; }

    // Advanced (maps to EleCho.JupiterVpn.SslVpn.VpnConfig)
    [ObservableProperty] public partial int ConnectTimeout { get; set; } = 30000;
    [ObservableProperty] public partial int HeartbeatInterval { get; set; } = 15000;
    [ObservableProperty] public partial int TcpMssClamp { get; set; } = 1200;
    [ObservableProperty] public partial int UdpSendWorkers { get; set; } = 1;
    [ObservableProperty] public partial bool DisableAdapterOffloads { get; set; } = false;

    [ObservableProperty] public partial int TunnelMode { get; set; } = 0;
    [ObservableProperty] public partial int RouteCoverType { get; set; } = 0;
    [ObservableProperty] public partial int GmAlgorithmSel { get; set; } = 0;

    [ObservableProperty] public partial bool EnableActiveHealthProbe { get; set; } = true;
    [ObservableProperty] public partial ActiveHealthProbeMode ActiveHealthProbeMode { get; set; } = ActiveHealthProbeMode.IcmpPing;
    [ObservableProperty] public partial string? ActiveHealthProbeTargetIp { get; set; }
    [ObservableProperty] public partial int ActiveHealthProbeTimeoutMs { get; set; } = 1500;
    [ObservableProperty] public partial int ActiveHealthProbeFailThreshold { get; set; } = 3;

    [ObservableProperty] public partial bool EnableTcpKeepAlive { get; set; } = true;
    [ObservableProperty] public partial int TcpKeepAliveTimeMs { get; set; } = 30000;
    [ObservableProperty] public partial int TcpKeepAliveIntervalMs { get; set; } = 10000;
    [ObservableProperty] public partial int TcpKeepAliveRetryCount { get; set; } = 3;

    public override string DisplayServer => $"{Server}:{Port}";

    partial void OnServerChanged(string value) => OnPropertyChanged(nameof(DisplayServer));
    partial void OnPortChanged(int value) => OnPropertyChanged(nameof(DisplayServer));

    public void CopyFrom(SslVpnProfile source)
    {
        Name = source.Name;
        AdapterName = source.AdapterName;
        AutoConnectOnStartup = source.AutoConnectOnStartup;
        InfiniteReconnect = source.InfiniteReconnect;
        Server = source.Server;
        Port = source.Port;
        Username = source.Username;
        Password = source.Password;
        AdapterMtu = source.AdapterMtu;
        UseDefaultGateway = source.UseDefaultGateway;
        UseManualRoutes = source.UseManualRoutes;
        ManualRoutes = source.ManualRoutes;
        UsePrivateNetworkProfile = source.UsePrivateNetworkProfile;
        ValidateServerCertificate = source.ValidateServerCertificate;
        ConnectTimeout = source.ConnectTimeout;
        HeartbeatInterval = source.HeartbeatInterval;
        TcpMssClamp = source.TcpMssClamp;
        UdpSendWorkers = source.UdpSendWorkers;
        DisableAdapterOffloads = source.DisableAdapterOffloads;
        TunnelMode = source.TunnelMode;
        RouteCoverType = source.RouteCoverType;
        GmAlgorithmSel = source.GmAlgorithmSel;
        EnableActiveHealthProbe = source.EnableActiveHealthProbe;
        ActiveHealthProbeMode = source.ActiveHealthProbeMode;
        ActiveHealthProbeTargetIp = source.ActiveHealthProbeTargetIp;
        ActiveHealthProbeTimeoutMs = source.ActiveHealthProbeTimeoutMs;
        ActiveHealthProbeFailThreshold = source.ActiveHealthProbeFailThreshold;
        EnableTcpKeepAlive = source.EnableTcpKeepAlive;
        TcpKeepAliveTimeMs = source.TcpKeepAliveTimeMs;
        TcpKeepAliveIntervalMs = source.TcpKeepAliveIntervalMs;
        TcpKeepAliveRetryCount = source.TcpKeepAliveRetryCount;
    }

    public override VpnProfileData ToData() => new SslVpnProfileData
    {
        Id = Id,
        Name = Name,
        AdapterName = AdapterName,
        AutoConnectOnStartup = AutoConnectOnStartup,
        InfiniteReconnect = InfiniteReconnect,
        Server = Server,
        Port = Port,
        Username = Username,
        Password = Password,
        AdapterMtu = AdapterMtu,
        UseDefaultGateway = UseDefaultGateway,
        UseManualRoutes = UseManualRoutes,
        ManualRoutes = ManualRoutes,
        UsePrivateNetworkProfile = UsePrivateNetworkProfile,
        ValidateServerCertificate = ValidateServerCertificate,

        ConnectTimeout = ConnectTimeout,
        HeartbeatInterval = HeartbeatInterval,
        TcpMssClamp = TcpMssClamp,
        UdpSendWorkers = UdpSendWorkers,
        DisableAdapterOffloads = DisableAdapterOffloads,

        TunnelMode = TunnelMode,
        RouteCoverType = RouteCoverType,
        GmAlgorithmSel = GmAlgorithmSel,

        EnableActiveHealthProbe = EnableActiveHealthProbe,
        ActiveHealthProbeMode = ActiveHealthProbeMode,
        ActiveHealthProbeTargetIp = ActiveHealthProbeTargetIp,
        ActiveHealthProbeTimeoutMs = ActiveHealthProbeTimeoutMs,
        ActiveHealthProbeFailThreshold = ActiveHealthProbeFailThreshold,

        EnableTcpKeepAlive = EnableTcpKeepAlive,
        TcpKeepAliveTimeMs = TcpKeepAliveTimeMs,
        TcpKeepAliveIntervalMs = TcpKeepAliveIntervalMs,
        TcpKeepAliveRetryCount = TcpKeepAliveRetryCount
    };

    public static SslVpnProfile FromData(SslVpnProfileData data) => new()
    {
        Id = data.Id,
        Name = data.Name,
        AdapterName = data.AdapterName,
        AutoConnectOnStartup = data.AutoConnectOnStartup,
        InfiniteReconnect = data.InfiniteReconnect,
        Server = data.Server,
        Port = data.Port,
        Username = data.Username,
        Password = data.Password,
        AdapterMtu = data.AdapterMtu,
        UseDefaultGateway = data.UseDefaultGateway,
        UseManualRoutes = data.UseManualRoutes,
        ManualRoutes = data.ManualRoutes,
        UsePrivateNetworkProfile = data.UsePrivateNetworkProfile,
        ValidateServerCertificate = data.ValidateServerCertificate,

        ConnectTimeout = data.ConnectTimeout,
        HeartbeatInterval = data.HeartbeatInterval,
        TcpMssClamp = data.TcpMssClamp,
        UdpSendWorkers = data.UdpSendWorkers,
        DisableAdapterOffloads = data.DisableAdapterOffloads,

        TunnelMode = data.TunnelMode,
        RouteCoverType = data.RouteCoverType,
        GmAlgorithmSel = data.GmAlgorithmSel,

        EnableActiveHealthProbe = data.EnableActiveHealthProbe,
        ActiveHealthProbeMode = data.ActiveHealthProbeMode,
        ActiveHealthProbeTargetIp = data.ActiveHealthProbeTargetIp,
        ActiveHealthProbeTimeoutMs = data.ActiveHealthProbeTimeoutMs,
        ActiveHealthProbeFailThreshold = data.ActiveHealthProbeFailThreshold,

        EnableTcpKeepAlive = data.EnableTcpKeepAlive,
        TcpKeepAliveTimeMs = data.TcpKeepAliveTimeMs,
        TcpKeepAliveIntervalMs = data.TcpKeepAliveIntervalMs,
        TcpKeepAliveRetryCount = data.TcpKeepAliveRetryCount
    };
}

/// <summary>
/// WireGuard 配置
/// </summary>
public partial class WireGuardProfile : VpnProfile
{
    public override VpnProtocolType ProtocolType => VpnProtocolType.WireGuard;

    [ObservableProperty] public partial string PrivateKey { get; set; } = "";
    [ObservableProperty] public partial string ServerPublicKey { get; set; } = "";
    [ObservableProperty] public partial string PresharedKey { get; set; } = "";
    [ObservableProperty] public partial string ServerEndpoint { get; set; } = "";
    [ObservableProperty] public partial int ServerPort { get; set; } = 51820;
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string Dns { get; set; } = "";
    [ObservableProperty] public partial string AllowedIPsText { get; set; } = "0.0.0.0/0";
    [ObservableProperty] public partial int PersistentKeepalive { get; set; } = 25;
    [ObservableProperty] public partial int Mtu { get; set; } = 0; // 0 = 自动
    [ObservableProperty] public partial bool UsePrivateNetworkProfile { get; set; } = true;

    public override string DisplayServer => $"{ServerEndpoint}:{ServerPort}";

    partial void OnServerEndpointChanged(string value) => OnPropertyChanged(nameof(DisplayServer));
    partial void OnServerPortChanged(int value) => OnPropertyChanged(nameof(DisplayServer));

    public void CopyFrom(WireGuardProfile source)
    {
        Name = source.Name;
        AdapterName = source.AdapterName;
        AutoConnectOnStartup = source.AutoConnectOnStartup;
        InfiniteReconnect = source.InfiniteReconnect;
        PrivateKey = source.PrivateKey;
        ServerPublicKey = source.ServerPublicKey;
        PresharedKey = source.PresharedKey;
        ServerEndpoint = source.ServerEndpoint;
        ServerPort = source.ServerPort;
        Address = source.Address;
        Dns = source.Dns;
        AllowedIPsText = source.AllowedIPsText;
        PersistentKeepalive = source.PersistentKeepalive;
        Mtu = source.Mtu;
        UsePrivateNetworkProfile = source.UsePrivateNetworkProfile;
    }

    public string[]? AllowedIPs => string.IsNullOrWhiteSpace(AllowedIPsText) ? null : AllowedIPsText.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public string[]? DnsServers => string.IsNullOrWhiteSpace(Dns) ? null : Dns.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public override VpnProfileData ToData() => new WireGuardProfileData
    {
        Id = Id,
        Name = Name,
        AdapterName = AdapterName,
        AutoConnectOnStartup = AutoConnectOnStartup,
        InfiniteReconnect = InfiniteReconnect,
        PrivateKey = PrivateKey,
        ServerPublicKey = ServerPublicKey,
        PresharedKey = PresharedKey,
        ServerEndpoint = ServerEndpoint,
        ServerPort = ServerPort,
        Address = Address,
        Dns = Dns,
        AllowedIPs = AllowedIPsText,
        PersistentKeepalive = PersistentKeepalive,
        Mtu = Mtu,
        UsePrivateNetworkProfile = UsePrivateNetworkProfile
    };

    public static WireGuardProfile FromData(WireGuardProfileData data) => new()
    {
        Id = data.Id,
        Name = data.Name,
        AdapterName = data.AdapterName,
        AutoConnectOnStartup = data.AutoConnectOnStartup,
        InfiniteReconnect = data.InfiniteReconnect,
        PrivateKey = data.PrivateKey,
        ServerPublicKey = data.ServerPublicKey,
        PresharedKey = data.PresharedKey ?? "",
        ServerEndpoint = data.ServerEndpoint,
        ServerPort = data.ServerPort,
        Address = data.Address,
        Dns = data.Dns,
        AllowedIPsText = data.AllowedIPs,
        PersistentKeepalive = data.PersistentKeepalive,
        Mtu = data.Mtu,
        UsePrivateNetworkProfile = data.UsePrivateNetworkProfile
    };
}
