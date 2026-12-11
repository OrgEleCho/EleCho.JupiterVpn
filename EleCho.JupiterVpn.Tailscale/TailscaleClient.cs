using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace EleCho.JupiterVpn.Tailscale;

/// <summary>
/// 进程内的 Tailscale 引擎（每个进程只有一个）。启动后会创建网卡并接管 tailnet 的路由和 DNS。
/// </summary>
public sealed unsafe class TailscaleClient
{
    public static TailscaleClient Shared { get; } = new();

    private readonly Lock _lifecycleLock = new();
    private readonly Channel<(int Kind, byte[] Data)> _events = Channel.CreateUnbounded<(int, byte[])>(new() { SingleReader = true });
    private bool _running;

    private TailscaleClient()
    {
        _ = Task.Run(DispatchEventsAsync);
    }

    /// <summary>引擎是否在运行（网卡已创建）。</summary>
    public bool IsRunning
    {
        get { lock (_lifecycleLock) return _running; }
    }

    /// <summary>Tailscale 的日志，一行一条。在后台线程上触发。</summary>
    public event EventHandler<string>? Log;

    /// <summary>状态、登录链接、设置或设备有变化。在后台线程上按顺序触发。</summary>
    public event EventHandler<TailscaleNotify>? Notified;

    /// <summary>启动引擎（创建网卡）。之前登录过的话会自动恢复连接。</summary>
    public Task StartAsync(TailscaleStartOptions options, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(options, TailscaleJsonContext.Default.TailscaleStartOptions);
        return Task.Run(() =>
        {
            lock (_lifecycleLock)
            {
                if (_running) return;
                TailscaleNative.ThrowIfError(TailscaleNative.JtsStart(json, &OnNativeEvent, 0));
                _running = true;
            }
        }, ct);
    }

    /// <summary>停止引擎，移除网卡、路由和 DNS 设置。登录状态保留，下次启动自动恢复。</summary>
    public Task StopAsync() => Task.Run(() =>
    {
        lock (_lifecycleLock)
        {
            if (!_running) return;
            _running = false;
            TailscaleNative.ThrowIfError(TailscaleNative.JtsStop());
        }
    });

    /// <summary>按给定设置连接（相当于 tailscale up）。需要登录时通过 <see cref="Notified"/> 送出 <see cref="TailscaleNotify.BrowseToURL"/>。</summary>
    public Task UpAsync(TailscaleUpOptions options, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(options, TailscaleJsonContext.Default.TailscaleUpOptions);
        return Task.Run(() => TailscaleNative.ThrowIfError(TailscaleNative.JtsUp(json)), ct);
    }

    /// <summary>断开连接（WantRunning = false），保留登录状态。</summary>
    public Task DownAsync(CancellationToken ct = default) =>
        PatchPrefsAsync("""{"WantRunning":false,"WantRunningSet":true}""", ct);

    /// <summary>退出登录，下次连接需要重新授权。</summary>
    public async Task LogoutAsync(CancellationToken ct = default) =>
        await SendAsync("POST", "logout", null, ct).ConfigureAwait(false);

    /// <summary>设置出口节点；<paramref name="stableNodeId"/> 为空表示不用出口节点。</summary>
    public Task SetExitNodeAsync(string? stableNodeId, bool allowLanAccess, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("ExitNodeID", stableNodeId ?? "");
            w.WriteBoolean("ExitNodeIDSet", true);
            w.WriteString("ExitNodeIP", "");
            w.WriteBoolean("ExitNodeIPSet", true);
            w.WriteBoolean("ExitNodeAllowLANAccess", allowLanAccess);
            w.WriteBoolean("ExitNodeAllowLANAccessSet", true);
            w.WriteEndObject();
        }
        return PatchPrefsAsync(Encoding.UTF8.GetString(buffer.ToArray()), ct);
    }

    /// <summary>读取本机和所有设备的状态。</summary>
    public async Task<TailscaleStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var body = await SendAsync("GET", "status", null, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(body, TailscaleJsonContext.Default.TailscaleStatus)
               ?? throw new TailscaleException("LocalAPI status 返回为空");
    }

    /// <summary>读取当前登录的账号和 tailnet；还没登录时返回 null。</summary>
    public async Task<TailscaleLoginProfile?> GetCurrentProfileAsync(CancellationToken ct = default)
    {
        var body = await SendAsync("GET", "profiles/current", null, ct).ConfigureAwait(false);
        var profile = JsonSerializer.Deserialize(body, TailscaleJsonContext.Default.TailscaleLoginProfile);
        return string.IsNullOrEmpty(profile?.UserProfile?.LoginName) ? null : profile;
    }

    /// <summary>调用一次 LocalAPI（路径是 /localapi/v0/ 之后的部分），返回 HTTP 状态码和响应体。不要用于流式接口（watch-ipn-bus）。</summary>
    public Task<(int Status, byte[] Body)> LocalApiAsync(string method, string path, byte[]? body = null, CancellationToken ct = default) =>
        Task.Run(() =>
        {
            fixed (byte* p = body)
            {
                var resp = TailscaleNative.JtsLocalApi(method, path, p, body?.Length ?? 0, out var status, out var length);
                try
                {
                    var bytes = resp == 0 || length == 0 ? [] : new ReadOnlySpan<byte>((void*)resp, length).ToArray();
                    return (status, bytes);
                }
                finally
                {
                    if (resp != 0) TailscaleNative.JtsFree(resp);
                }
            }
        }, ct);

    /// <summary>
    /// Windows 上启用出口节点时，Tailscale 会以 "&lt;exe&gt; /firewall {GUID}" 重新启动宿主程序来设置 WFP 防火墙。
    /// 宿主程序的 Main 必须在做任何其它事情之前调用 <see cref="TryRunFirewallChild"/>。
    /// </summary>
    /// <returns>是防火墙子进程时返回 true，此时 <paramref name="exitCode"/> 是进程应当返回的退出码。</returns>
    public static bool TryRunFirewallChild(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (!OperatingSystem.IsWindows() || args.Length != 2 || args[0] != "/firewall")
            return false;
        exitCode = TailscaleNative.JtsFirewallChild(args[1]);
        return true;
    }

    private async Task PatchPrefsAsync(string maskedPrefsJson, CancellationToken ct) =>
        await SendAsync("PATCH", "prefs", Encoding.UTF8.GetBytes(maskedPrefsJson), ct).ConfigureAwait(false);

    private async Task<byte[]> SendAsync(string method, string path, byte[]? body, CancellationToken ct)
    {
        var (status, resp) = await LocalApiAsync(method, path, body, ct).ConfigureAwait(false);
        if (status is < 200 or >= 300)
            throw new TailscaleException(status == 0
                ? Encoding.UTF8.GetString(resp)
                : $"LocalAPI {method} {path} 失败 ({status}): {Encoding.UTF8.GetString(resp).Trim()}");
        return resp;
    }

    // 原生库在自己的线程上回调：这里只复制数据，交给 DispatchEventsAsync 按顺序处理，不能阻塞也不能回调原生库。
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeEvent(nint context, int kind, byte* data, int length)
    {
        if (length <= 0) return;
        Shared._events.Writer.TryWrite((kind, new ReadOnlySpan<byte>(data, length).ToArray()));
    }

    private async Task DispatchEventsAsync()
    {
        await foreach (var (kind, data) in _events.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                switch (kind)
                {
                    case TailscaleNative.EventLog:
                        Log?.Invoke(this, Encoding.UTF8.GetString(data));
                        break;
                    case TailscaleNative.EventNotify:
                        Notified?.Invoke(this, TailscaleNotify.Parse(data));
                        break;
                }
            }
            catch (Exception ex)
            {
                Log?.Invoke(this, $"[JupiterVPN] 处理 Tailscale 事件失败: {ex.Message}");
            }
        }
    }
}
