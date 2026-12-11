using System.Net;
using System.Net.Sockets;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Tailscale;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// Tailscale 连接：要先登录（见 <see cref="TailscaleAccountService"/>）。连接时启动进程内的 Tailscale 引擎（创建网卡），
/// 断开时停止引擎。引擎每个进程只有一个，所以同一时间只能连接一个 Tailscale 配置。
/// </summary>
public sealed class TailscaleConnection : VpnConnection
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StatusRefreshInterval = TimeSpan.FromSeconds(2);
    // 刚启动时状态可能短暂经过 NeedsLogin，持续这么久才算登录失效
    private static readonly TimeSpan NeedsLoginGrace = TimeSpan.FromSeconds(3);

    private readonly TailscaleProfile _profile;
    private readonly TailscaleAccountService _accounts;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private TaskCompletionSource? _running;
    private CancellationTokenSource? _refreshCts;
    private bool _ownsEngine;
    private volatile bool _connected;
    private volatile bool _loggingOut;
    private volatile TailscaleStatus? _status;
    private int _needsLoginCheck;

    public TailscaleConnection(TailscaleProfile profile, TailscaleAccountService accounts) : base(profile)
    {
        _profile = profile;
        _accounts = accounts;
    }

    /// <summary>每个配置单独保存登录状态，不同 tailnet / Headscale 的配置互不影响。</summary>
    public static string GetStateDirectory(Guid profileId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "EleCho.JupiterVpn", "tailscale", profileId.ToString("N"));

    /// <summary>最近一次读到的状态（本机和所有设备）；没连上时为 null。</summary>
    public TailscaleStatus? Status => _status;

    public override bool IsConnected => _connected;

    public override string? VirtualIp => _status?.TailscaleIPs?.FirstOrDefault(ip => IPAddress.TryParse(ip, out var a) && a.AddressFamily == AddressFamily.InterNetwork)
                                        ?? _status?.TailscaleIPs?.FirstOrDefault();

    /// <summary>tailnet 名称。</summary>
    public override string? Gateway => _status?.CurrentTailnet?.Name;

    /// <summary>其它设备通告的子网路由。</summary>
    public override IReadOnlyList<string> Routes => (_status?.Peers ?? [])
        .SelectMany(p => p.PrimaryRoutes ?? [])
        .Distinct()
        .ToList();

    public override int RouteCount => Routes.Count;

    public override long UploadBytes => (_status?.Peers ?? []).Sum(p => p.TxBytes);

    public override long DownloadBytes => (_status?.Peers ?? []).Sum(p => p.RxBytes);

    public override string? Dns => _status?.MagicDNSSuffix;

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (!TailscaleRuntime.IsAvailable)
                throw new PlatformNotSupportedException("这个版本没有内置 Tailscale（编译时被跳过了）");
            if (!_profile.IsLoggedIn)
                throw new InvalidOperationException("请先登录 Tailscale");
            if (!TailscaleAccountService.TryAcquireEngine())
                throw new InvalidOperationException("另一个 Tailscale 配置正在连接或登录，同一时间只能使用一个");
            _ownsEngine = true;

            var client = TailscaleClient.Shared;
            client.Log += OnEngineLog;
            client.Notified += OnEngineNotified;
            _running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            try
            {
                OnLog($"启动 Tailscale {TailscaleRuntime.Version}...");
                await client.StartAsync(TailscaleAccountService.CreateStartOptions(_profile), ct);

                OnLog($"连接 tailnet {_profile.Tailnet}...");
                await client.UpAsync(TailscaleAccountService.CreateUpOptions(_profile, wantRunning: true, login: false), ct);
                try
                {
                    await _running.Task.WaitAsync(ConnectTimeout, ct);
                }
                catch (TimeoutException)
                {
                    throw new TimeoutException("连接 Tailscale 超时");
                }

                _connected = true;
                await RefreshStatusAsync(ct);
                // 顺便更新缓存的账号和 tailnet 信息
                try { await _accounts.UpdateAccountFromEngineAsync(_profile, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { OnLog($"[WARN] 读取 Tailscale 账号信息失败: {ex.Message}"); }
                OnLog($"已连接 tailnet {_status?.CurrentTailnet?.Name}，本机地址 {VirtualIp}");
                StartStatusRefresh();
                OnStateChanged();
            }
            catch
            {
                await StopEngineAsync();
                throw;
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public override async Task DisconnectAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopEngineAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        _lifecycleLock.Dispose();
        _refreshLock.Dispose();
    }

    /// <summary>退出登录（引擎在运行时）。调用方随后应当断开连接。</summary>
    internal async Task LogoutAsync()
    {
        _loggingOut = true;
        await TailscaleClient.Shared.LogoutAsync();
    }

    /// <summary>切换出口节点；<paramref name="stableNodeId"/> 为空表示不用出口节点。</summary>
    public async Task SetExitNodeAsync(string? stableNodeId, bool allowLanAccess)
    {
        await TailscaleClient.Shared.SetExitNodeAsync(stableNodeId, allowLanAccess);
        await RefreshStatusAsync(CancellationToken.None);
    }

    private async Task StopEngineAsync()
    {
        _connected = false;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
        _running?.TrySetCanceled();

        if (!_ownsEngine)
            return;

        var client = TailscaleClient.Shared;
        try
        {
            await client.StopAsync();
        }
        finally
        {
            client.Log -= OnEngineLog;
            client.Notified -= OnEngineNotified;
            _status = null;
            _ownsEngine = false;
            TailscaleAccountService.ReleaseEngine();
        }
    }

    private void StartStatusRefresh()
    {
        var cts = new CancellationTokenSource();
        _refreshCts = cts;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(StatusRefreshInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token))
                    await RefreshStatusAsync(cts.Token);
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task RefreshStatusAsync(CancellationToken ct)
    {
        if (!await _refreshLock.WaitAsync(0, ct))
            return; // 已经有一次刷新在进行
        try
        {
            _status = await TailscaleClient.Shared.GetStatusAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            OnLog($"[WARN] 读取 Tailscale 状态失败: {ex.Message}");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void OnEngineLog(object? sender, string line)
    {
        // [v1] / [v2] 是 Tailscale 的详细调试日志，量很大，不放进日志页
        if (line.StartsWith("[v1]", StringComparison.Ordinal) || line.StartsWith("[v2]", StringComparison.Ordinal))
            return;
        OnLog($"[TS] {line}");
    }

    private void OnEngineNotified(object? sender, TailscaleNotify notify)
    {
        if (notify.ErrMessage is { } error)
            OnLog($"[ERR] Tailscale: {error}");

        if (notify.State is { } state)
        {
            if (state == TailscaleState.Running)
                _running?.TrySetResult();
            else if (state == TailscaleState.NeedsLogin && !_loggingOut)
                _ = CheckLoginExpiredAsync();
            OnStateChanged();
        }

        if (notify.PeersChanged && _connected)
            _ = RefreshStatusAsync(CancellationToken.None);
    }

    /// <summary>NeedsLogin 持续一小会儿才算登录失效（设备在管理后台被移除、密钥过期等）。</summary>
    private async Task CheckLoginExpiredAsync()
    {
        if (Interlocked.Exchange(ref _needsLoginCheck, 1) != 0)
            return;
        try
        {
            await Task.Delay(NeedsLoginGrace);
            if (_loggingOut || !_ownsEngine)
                return;
            var status = await TailscaleClient.Shared.GetStatusAsync();
            if (status.BackendState != nameof(TailscaleState.NeedsLogin))
                return;

            OnLog("Tailscale 登录已失效（设备可能在管理后台被移除，或者密钥过期），请重新登录");
            await _accounts.MarkLoggedOutAsync(_profile);
            if (_connected)
            {
                // 已连接时交给连接管理器按断线处理
                _connected = false;
                OnDisconnected();
            }
            else
            {
                _running?.TrySetException(new InvalidOperationException("Tailscale 登录已失效，请重新登录"));
            }
        }
        catch (Exception ex)
        {
            OnLog($"[WARN] 检查 Tailscale 登录状态失败: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _needsLoginCheck, 0);
        }
    }
}
