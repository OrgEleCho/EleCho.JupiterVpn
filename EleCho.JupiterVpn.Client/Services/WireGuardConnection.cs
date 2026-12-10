using System.Net;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.WireGuard;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// WireGuard 连接
/// </summary>
public sealed class WireGuardConnection : VpnConnection
{
    private readonly WireGuardProfile _profile;
    private WireGuardClient? _client;
    private CancellationTokenSource? _watchdogCts;
    private Task? _watchdogTask;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private volatile bool _connected;
    public override bool IsConnected => _connected;
    public override string? VirtualIp => _profile.Address?.Split(',', StringSplitOptions.TrimEntries).FirstOrDefault();
    public override string? Gateway => $"{_profile.ServerEndpoint}:{_profile.ServerPort}";
    public override int RouteCount => _profile.AllowedIPs?.Length ?? 0;
    public override IReadOnlyList<string> Routes => _profile.AllowedIPs?.ToList() ?? [];

    public override long UploadBytes
    {
        get
        {
            try { return _client is not null ? (long)_client.GetStats().TxBytes : 0; }
            catch { return 0; }
        }
    }

    public override long DownloadBytes
    {
        get
        {
            try { return _client is not null ? (long)_client.GetStats().RxBytes : 0; }
            catch { return 0; }
        }
    }

    // WireGuard 扩展状态
    public override string? Dns => _profile.Dns;
    public override DateTimeOffset? LastHandshake
    {
        get
        {
            try
            {
                var stats = _client?.GetStats();
                return stats?.LastHandshake > DateTimeOffset.MinValue ? stats?.LastHandshake : null;
            }
            catch { return null; }
        }
    }

    public WireGuardConnection(WireGuardProfile profile) : base(profile)
    {
        _profile = profile;
    }

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        // WireGuard.Core 基于 wireguard.dll（WireGuardNT），仅支持 Windows。
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("当前平台暂不支持 WireGuard，仅支持 SSLVPN");

        await _lifecycleLock.WaitAsync(ct);
        try
        {
        OnLog("初始化 WireGuard 适配器...");

        // 如果适配器名称为空，则使用配置名称
        var adapterName = AdapterNameHelper.GetAdapterName(_profile.AdapterName, _profile.Name);

        _client = new WireGuardClient(adapterName, _profile.Id, (level, timestamp, msg) => OnLog($"[WG] {msg}"));

        await _client.CreateAdapterAsync();
        OnLog("适配器已创建");

        // 解析地址列表（支持多个地址，用逗号分隔）
        var addresses = _profile.Address?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) 
            ?? ["10.0.0.2/24"];

        // Mtu=0 时使用官方默认值，而不是依赖驱动默认（WireGuardNT 不会自动按物理链路推算）
        var effectiveWgMtu = _profile.Mtu > 0 ? Math.Clamp(_profile.Mtu, MinWgMtu, MaxWgMtu) : DefaultDirectWgMtu;

        // IPv6 字面量需加方括号
        var host = _profile.ServerEndpoint.Trim();
        if (host.Contains(':') && !host.StartsWith('['))
            host = $"[{host}]";
        var wgEndpoint = $"{host}:{_profile.ServerPort}";

        // 解析 DNS 服务器和搜索域
        var (dnsServers, searchDomains) = ParseDnsConfiguration(_profile.DnsServers);

        // 构建配置
        var config = new ClientConfig
        {
            Interface = new InterfaceSection
            {
                PrivateKey = _profile.PrivateKey,
                Addresses = addresses,
                DNS = dnsServers,
                DnsSearchDomains = searchDomains,
                Mtu = (ushort)effectiveWgMtu
            },
            Peers =
            [
                new PeerSection
                {
                    PublicKey = _profile.ServerPublicKey,
                    PresharedKey = string.IsNullOrWhiteSpace(_profile.PresharedKey) ? null : _profile.PresharedKey.Trim(),
                    Endpoint = wgEndpoint,
                    AllowedIPs = _profile.AllowedIPs ?? ["0.0.0.0/0"],
                    PersistentKeepalive = (ushort)_profile.PersistentKeepalive
                }
            ]
        };

        OnLog("应用 WireGuard 配置...");
        await Task.Run(() => _client.ApplyConfig(config), ct);

        OnLog("配置网络...");
        await Task.Run(() => _client.ConfigureNetwork(), ct);

        OnLog("启动隧道...");
        await Task.Run(() => _client.Connect(), ct);

        // 网络类别设置不阻塞连接流程
        _ = Task.Run(() => WindowsNetworkCategoryHelper.TrySetAsync(adapterName, _profile.UsePrivateNetworkProfile, OnLog, CancellationToken.None));

        OnLog("等待握手...");
        await _client.WaitForHandshakeAsync(ct);
        
        _connected = true;
        OnStateChanged();
        OnLog("WireGuard 连接成功!");

        // 启动握手看门狗：定期检查握手是否超时，检测网卡禁用等异常
        _watchdogCts = new CancellationTokenSource();
        _watchdogTask = Task.Run(() => HandshakeWatchdogAsync(_watchdogCts.Token));
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    /// <summary>握手看门狗：如果握手超时则认为连接断开。</summary>
    private async Task HandshakeWatchdogAsync(CancellationToken ct)
    {
        // WireGuard 只在 REKEY_AFTER_TIME(120s) 后、有数据发送时才重新握手；握手失败会重试，
        // 超过 REJECT_AFTER_TIME(180s) 仍未完成才说明会话密钥已失效。
        // 因此健康连接的握手年龄可达 120s + keepalive，阈值必须大于 180s。
        const int rejectAfterTimeSeconds = 180;
        var keepalive = Math.Max(_profile.PersistentKeepalive, 0);
        var staleThreshold = TimeSpan.FromSeconds(rejectAfterTimeSeconds + keepalive + 30);
        // 空闲后首次发包会触发新握手，WireGuard 最多重试 REKEY_ATTEMPT_TIME(90s)。
        const long rekeyAttemptTimeMs = 90_000;
        ulong lastTxBytes = 0;
        long staleTxSinceTick = 0;

        while (!ct.IsCancellationRequested && _connected)
        {
            try
            {
                await Task.Delay(10_000, ct);
            }
            catch (OperationCanceledException) { break; }

            if (!_connected) break;

            try
            {
                var stats = _client?.GetStats();
                if (stats is null) continue;

                var lastHandshake = stats.Value.LastHandshake;
                if (lastHandshake <= DateTimeOffset.MinValue) continue;

                var txBytes = stats.Value.TxBytes;
                var txGrew = txBytes > lastTxBytes;
                lastTxBytes = txBytes;

                var elapsed = DateTimeOffset.UtcNow - lastHandshake;
                if (elapsed <= staleThreshold)
                {
                    staleTxSinceTick = 0;
                    continue;
                }

                // 未启用 PersistentKeepalive 时，空闲隧道不会发包也不会重新握手，这是正常状态；
                // 只有在本端开始发送数据、且等满一次完整的握手重试周期后仍无新握手，才判定异常。
                var stale = keepalive > 0;
                if (!stale && txGrew && staleTxSinceTick == 0)
                    staleTxSinceTick = Environment.TickCount64;
                if (!stale && staleTxSinceTick != 0)
                    stale = Environment.TickCount64 - staleTxSinceTick > rekeyAttemptTimeMs;

                if (stale)
                {
                    OnLog($"WireGuard 握手超时 ({elapsed.TotalSeconds:F0}s > {staleThreshold.TotalSeconds:F0}s)，连接可能异常");
                    _connected = false;
                    OnDisconnected();
                    break;
                }
            }
            catch
            {
                // GetStats 失败（适配器可能已被禁用/移除）
                OnLog("WireGuard GetStats 失败，网卡可能被禁用或移除");
                _connected = false;
                OnDisconnected();
                break;
            }
        }
    }


    // 与官方 wireguard-windows 一致：1500 - 80（IPv6 外层 40 + UDP 8 + WireGuard 32）。
    internal const int DefaultDirectWgMtu = 1420;
    internal const int MinWgMtu = 576;
    internal const int MaxWgMtu = 65535;

    private static (string[]? dnsServers, string[]? searchDomains) ParseDnsConfiguration(string[]? dnsEntries)
    {
        if (dnsEntries is null || dnsEntries.Length == 0)
            return (null, null);

        var servers = new List<string>();
        var domains = new List<string>();

        foreach (var entry in dnsEntries)
        {
            // 官方 WireGuard 逻辑：尝试解析为 IP 地址
            // 如果成功 -> DNS 服务器
            // 如果失败 -> DNS 搜索域（如 lan, localhost, example.com 等）
            if (IPAddress.TryParse(entry, out _))
            {
                servers.Add(entry);
            }
            else
            {
                domains.Add(entry);
            }
        }

        return (
            servers.Count > 0 ? servers.ToArray() : null,
            domains.Count > 0 ? domains.ToArray() : null
        );
    }


    private async Task StopWatchdogAsync(List<Exception> errors)
    {
        var cts = _watchdogCts;
        var task = _watchdogTask;

        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("取消 WireGuard 看门狗失败", ex)); }
        }

        if (task is not null && !task.IsCompleted &&
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(2))) != task)
        {
            errors.Add(new TimeoutException("WireGuard 看门狗未能在 2 秒内退出"));
            return;
        }

        if (task is not null)
        {
            try { await task; }
            catch (OperationCanceledException) when (cts?.IsCancellationRequested == true) { }
            catch (Exception ex) { errors.Add(new InvalidOperationException("WireGuard 看门狗退出异常", ex)); }
            _watchdogTask = null;
        }

        if (cts is not null)
        {
            try { cts.Dispose(); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("释放 WireGuard 看门狗取消源失败", ex)); }
            _watchdogCts = null;
        }
    }

    private async Task StopNativeClientAsync(List<Exception> errors, bool disposeClient)
    {
        var client = _client;
        if (client is null)
            return;

        var disposed = false;
        await Task.Run(() =>
        {
            try { client.Disconnect(); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("断开 WireGuard 适配器失败", ex)); }

            try { client.RestoreNetwork(); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("恢复 WireGuard 网络配置失败", ex)); }

            if (!disposeClient)
                return;

            try
            {
                client.Dispose();
                disposed = true;
            }
            catch (Exception ex)
            {
                errors.Add(new InvalidOperationException("释放 WireGuard native client 失败", ex));
            }
        });

        if (disposed && ReferenceEquals(_client, client))
            _client = null;
    }

    public override async Task DisconnectAsync()
    {
        var errors = new List<Exception>();
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopWatchdogAsync(errors);

            try { OnLog("断开 WireGuard 连接..."); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("输出 WireGuard 断开日志失败", ex)); }
            await StopNativeClientAsync(errors, disposeClient: false);

            _connected = false;
            try { OnStateChanged(); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("通知 WireGuard 断开状态失败", ex)); }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (errors.Count > 0)
            throw new AggregateException("WireGuard 断开未完整完成", errors);
    }

    public override async ValueTask DisposeAsync()
    {
        var errors = new List<Exception>();
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopWatchdogAsync(errors);
            await StopNativeClientAsync(errors, disposeClient: true);

            _connected = false;
            try { OnStateChanged(); }
            catch (Exception ex) { errors.Add(new InvalidOperationException("通知 WireGuard 释放状态失败", ex)); }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        if (errors.Count > 0)
            throw new AggregateException("WireGuard 释放未完整完成", errors);
    }
}
