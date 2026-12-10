using System.Net;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.SslVpn;
using SslVpnState = EleCho.JupiterVpn.SslVpn.VpnConnectionState;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// SSLVPN 连接
/// </summary>
public sealed class SslVpnConnection : VpnConnection
{
    private readonly SslVpnClient _client;
    private readonly SslVpnProfile _profile;
    private bool _hasConnectedOnce;

    public override bool IsConnected => _client.State == SslVpnState.Connected;
    public override string? VirtualIp => _client.ConnectionInfo?.VirtualIp;
    public override string? Gateway => _client.ConnectionInfo?.Gateway;
    public override int RouteCount => _client.ConnectionInfo?.Routes.Count ?? 0;
    public override IReadOnlyList<string> Routes => _client.ConnectionInfo?.Routes.Select(r => $"{r.Network}/{r.Mask}").ToList() ?? [];
    public override long UploadBytes => _client.TunReadBytes;
    public override long DownloadBytes => _client.TunWriteBytes;

    // SSLVPN 扩展状态
    public override string? SubnetMask => _client.ConnectionInfo?.SubnetMask;
    public override string? Dns => _client.ConnectionInfo?.DnsServer is { Length: > 0 } dns ? dns : null;
    
    // SSLVPN 适配器 MTU（实际下发值，已钳制）
    public int Mtu { get; }

    // UDP 队列统计
    public (long enqueued, long dequeued, long depth, long maxDepth) UdpSendQueueStats => _client.UdpSendQueueStats;

    public int UdpLocalPort => _client.UdpLocalPort;

    public (long lastSendTick, long lastReceiveTick, long sendFailures, long receiveFailures, long lastSendErrorTick, long lastReceiveErrorTick) UdpHealthStats => _client.UdpHealthStats;

    public long LastDownlinkActivityTick => _client.LastDownlinkActivityTick;

    public DateTimeOffset? LastHeartbeatAt => _client.LastHeartbeatAt;
    public long LastHeartbeatUtcMs => _client.LastHeartbeatUtcMs;
    public long LastControlReceiveTick => _client.LastControlReceiveTick;
    public bool IsControlChannelConnected => _client.IsControlChannelConnected;
    public bool IsControlTcpConnected => _client.IsControlTcpConnected;
    public bool IsControlSocketClosed => _client.IsControlSocketClosed;

    public VpnConnectionInfo? ConnectionInfo => _client.ConnectionInfo;

    // 服务器地址
    public string ServerAddress => $"{_profile.Server}:{_profile.Port}";

    public SslVpnConnection(SslVpnProfile profile) : base(profile)
    {
        _profile = profile;
        
        // 如果适配器名称为空，则使用配置名称
        var adapterName = AdapterNameHelper.GetAdapterName(profile.AdapterName, profile.Name);

        // profiles.json 可被手工编辑，界面控件的范围限制不能作为唯一校验。
        var adapterMtu = Math.Clamp(profile.AdapterMtu, 576, 1500);
        // MSS 超过 MTU-40 等于没有钳制；0 表示关闭。
        var tcpMssClamp = profile.TcpMssClamp <= 0 ? 0 : Math.Clamp(profile.TcpMssClamp, 536, adapterMtu - 40);

        var config = new VpnConfig
        {
            Server = profile.Server,
            Port = profile.Port,
            Username = profile.Username,
            Password = profile.Password,
            ValidateServerCertificate = profile.ValidateServerCertificate,
            EnableVirtualAdapter = true,
            AdapterName = adapterName,
            ProfileId = profile.Id,
            AdapterMtu = adapterMtu,
            UseDefaultGateway = profile.UseDefaultGateway,
            ManualRoutes = profile.UseManualRoutes
                ? (profile.ManualRoutes ?? string.Empty).Split(
                    new[] { '\r', '\n', ',', ';' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null,
            UsePrivateNetworkProfile = profile.UsePrivateNetworkProfile,
            ConnectTimeout = profile.ConnectTimeout,
            HeartbeatInterval = profile.HeartbeatInterval,
            TcpMssClamp = tcpMssClamp,
            UdpSendWorkers = profile.UdpSendWorkers,
            DisableAdapterOffloads = profile.DisableAdapterOffloads,

            TunnelMode = profile.TunnelMode,
            RouteCoverType = profile.RouteCoverType,
            GmAlgorithmSel = profile.GmAlgorithmSel,

            EnableActiveHealthProbe = profile.EnableActiveHealthProbe,
            ActiveHealthProbeMode = profile.ActiveHealthProbeMode,
            ActiveHealthProbeTargetIp = profile.ActiveHealthProbeTargetIp,
            ActiveHealthProbeTimeoutMs = profile.ActiveHealthProbeTimeoutMs,
            ActiveHealthProbeFailThreshold = profile.ActiveHealthProbeFailThreshold,

            EnableTcpKeepAlive = profile.EnableTcpKeepAlive,
            TcpKeepAliveTimeMs = profile.TcpKeepAliveTimeMs,
            TcpKeepAliveIntervalMs = profile.TcpKeepAliveIntervalMs,
            TcpKeepAliveRetryCount = profile.TcpKeepAliveRetryCount
        };
        Mtu = adapterMtu;
        _client = new SslVpnClient(config);
        _client.Log += (_, msg) => OnLog(msg);
        _client.StateChanged += (_, state) =>
        {
            OnStateChanged();
            if (state == SslVpnState.Connected)
            {
                _hasConnectedOnce = true;
            }

            if (_hasConnectedOnce && (state == SslVpnState.Disconnected || state == SslVpnState.Error))
            {
                OnDisconnected();
            }
        };
    }

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        await _client.ConnectAsync(ct);
    }

    public override async Task DisconnectAsync()
    {
        await _client.DisconnectAsync();
    }

    public override async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
    }
}
