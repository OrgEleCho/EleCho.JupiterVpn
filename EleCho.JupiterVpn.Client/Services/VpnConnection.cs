using System.Net;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// VPN 连接包装器
/// </summary>
public abstract class VpnConnection : IAsyncDisposable
{
    public VpnProfile Profile { get; }
    public abstract bool IsConnected { get; }
    public abstract string? VirtualIp { get; }
    public abstract string? Gateway { get; }
    public abstract int RouteCount { get; }
    public abstract IReadOnlyList<string> Routes { get; }
    public abstract long UploadBytes { get; }
    public abstract long DownloadBytes { get; }

    // 扩展状态信息（子类可选实现）
    public virtual string? SubnetMask => null;
    public virtual string? Dns => null;
    public virtual DateTimeOffset? LastHandshake => null;

    public event EventHandler<string>? Log;
    public event EventHandler? StateChanged;
    public event EventHandler? Disconnected;

    protected VpnConnection(VpnProfile profile) => Profile = profile;

    public abstract Task ConnectAsync(CancellationToken ct = default);
    public abstract Task DisconnectAsync();
    public abstract ValueTask DisposeAsync();

    protected void OnLog(string message) => Log?.Invoke(this, message);
    protected void OnStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
    protected void OnDisconnected() => Disconnected?.Invoke(this, EventArgs.Empty);
}
