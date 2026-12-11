using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Tailscale;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// Tailscale 账号：登录和连接是分开的。登录只启动一下引擎完成授权，拿到账号和 tailnet 信息后就停掉；
/// 账号信息缓存在配置里，未连接时也能显示。
/// </summary>
public sealed partial class TailscaleAccountService : ObservableObject
{
    /// <summary>等待用户在浏览器里完成登录的最长时间。</summary>
    public static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(5);

    // Tailscale 引擎每个进程只有一个：登录和连接都要先拿到它。
    private static int s_engineOwner;

    internal static bool TryAcquireEngine() => Interlocked.CompareExchange(ref s_engineOwner, 1, 0) == 0;

    internal static void ReleaseEngine() => Interlocked.Exchange(ref s_engineOwner, 0);

    private readonly ProfileCatalogService _catalog;
    private readonly ProfileStore _store;
    private readonly AppLogService _log;
    private CancellationTokenSource? _loginCts;

    public TailscaleAccountService(ProfileCatalogService catalog, ProfileStore store, AppLogService log)
    {
        _catalog = catalog;
        _store = store;
        _log = log;
    }

    /// <summary>正在登录的配置；同一时间只能登录一个。</summary>
    [ObservableProperty] public partial Guid? LoggingInProfileId { get; private set; }

    /// <summary>等待用户打开的登录链接。</summary>
    [ObservableProperty] public partial string PendingLoginUrl { get; private set; } = "";

    /// <summary>某个配置的登录状态变了（登录、退出、登录失效）。在 UI 线程上触发。</summary>
    public event EventHandler<TailscaleProfile>? AccountChanged;

    /// <summary>登录（不连接）：没登录过时在浏览器里授权，填了授权密钥则直接登录。</summary>
    public async Task LoginAsync(TailscaleProfile profile)
    {
        if (!TailscaleRuntime.IsAvailable)
            throw new PlatformNotSupportedException("这个版本没有内置 Tailscale（编译时被跳过了）");
        if (LoggingInProfileId is not null)
            throw new InvalidOperationException("正在登录另一个 Tailscale 配置");
        if (!TryAcquireEngine())
            throw new InvalidOperationException("另一个 Tailscale 配置正在连接，请先断开它再登录");

        using var cts = new CancellationTokenSource(LoginTimeout);
        _loginCts = cts;
        LoggingInProfileId = profile.Id;
        PendingLoginUrl = "";

        var client = TailscaleClient.Shared;
        var loggedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNotified(object? sender, TailscaleNotify notify)
        {
            if (notify.ErrMessage is { } error)
                _log.Append(profile.Name, $"[ERR] Tailscale: {error}");
            if (notify.BrowseToURL is { } url)
                Dispatcher.UIThread.Post(() => ShowLoginUrl(profile, url));
            // 登录完成：WantRunning=false 时停在 Stopped
            if (notify.State is TailscaleState.Stopped or TailscaleState.Running)
                loggedIn.TrySetResult();
        }

        client.Notified += OnNotified;
        try
        {
            _log.Append(profile.Name, "登录 Tailscale...");
            await client.StartAsync(CreateStartOptions(profile), cts.Token);
            await client.UpAsync(CreateUpOptions(profile, wantRunning: false, login: true), cts.Token);
            await loggedIn.Task.WaitAsync(cts.Token);
            await UpdateAccountFromEngineAsync(profile, cts.Token);
            _log.Append(profile.Name, $"已登录 Tailscale: {profile.AccountName} @ {profile.Tailnet}");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new OperationCanceledException(PendingLoginUrl.Length > 0 && !_userCancelled
                ? "等待浏览器登录超时，请重新登录"
                : "已取消登录");
        }
        finally
        {
            client.Notified -= OnNotified;
            try { await client.StopAsync(); }
            catch (Exception ex) { _log.Append(profile.Name, $"[WARN] 停止 Tailscale 失败: {ex.Message}"); }
            ReleaseEngine();
            _loginCts = null;
            _userCancelled = false;
            LoggingInProfileId = null;
            PendingLoginUrl = "";
            AccountChanged?.Invoke(this, profile);
        }
    }

    private bool _userCancelled;

    public void CancelLogin()
    {
        _userCancelled = true;
        _loginCts?.Cancel();
    }

    /// <summary>
    /// 退出登录：设备从 tailnet 注销，清掉缓存的账号信息。
    /// 已连接时用正在运行的引擎（调用方随后应当断开连接）；未连接时临时启动一下引擎通知控制服务器。
    /// </summary>
    public async Task LogoutAsync(TailscaleProfile profile, TailscaleConnection? connection)
    {
        try
        {
            if (connection is { IsConnected: true })
            {
                await connection.LogoutAsync();
            }
            else if (TryAcquireEngine())
            {
                var client = TailscaleClient.Shared;
                try
                {
                    await client.StartAsync(CreateStartOptions(profile));
                    await client.LogoutAsync();
                }
                finally
                {
                    try { await client.StopAsync(); } catch { }
                    ReleaseEngine();
                }
            }
            else
            {
                throw new InvalidOperationException("另一个 Tailscale 配置正在使用，请先断开它");
            }
        }
        catch (Exception ex) when (ex is TailscaleException)
        {
            // 控制服务器连不上时也照样在本地退出
            _log.Append(profile.Name, $"[WARN] 通知控制服务器退出登录失败: {ex.Message}");
        }

        await MarkLoggedOutAsync(profile);
        _log.Append(profile.Name, "已退出 Tailscale 登录");
    }

    /// <summary>引擎在运行时读取当前账号和 tailnet，写进配置并保存。</summary>
    internal async Task UpdateAccountFromEngineAsync(TailscaleProfile profile, CancellationToken ct)
    {
        var client = TailscaleClient.Shared;
        var login = await client.GetCurrentProfileAsync(ct);
        var status = await client.GetStatusAsync(ct);
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (login is null)
                profile.ClearAccount();
            else
                profile.SetAccount(
                    login.UserProfile!.LoginName,
                    login.UserProfile.DisplayName,
                    login.NetworkProfile?.DomainName ?? "",
                    (login.NetworkProfile?.MagicDNSName ?? "").TrimEnd('.'),
                    status.Self?.HostName ?? "");
            await SaveAsync();
            AccountChanged?.Invoke(this, profile);
        });
    }

    /// <summary>登录失效或退出后清掉缓存的账号信息。</summary>
    internal Task MarkLoggedOutAsync(TailscaleProfile profile) => Dispatcher.UIThread.InvokeAsync(async () =>
    {
        profile.ClearAccount();
        await SaveAsync();
        AccountChanged?.Invoke(this, profile);
    });

    internal static TailscaleStartOptions CreateStartOptions(TailscaleProfile profile) => new()
    {
        StateDir = TailscaleConnection.GetStateDirectory(profile.Id),
        TunName = string.IsNullOrWhiteSpace(profile.AdapterName) ? TailscaleProfile.DefaultAdapterName : profile.AdapterName,
    };

    internal static TailscaleUpOptions CreateUpOptions(TailscaleProfile profile, bool wantRunning, bool login) => new()
    {
        ControlURL = profile.ControlUrl.Trim(),
        AuthKey = profile.AuthKey.Trim(),
        Hostname = profile.Hostname.Trim(),
        AcceptRoutes = profile.AcceptRoutes,
        AcceptDNS = profile.AcceptDns,
        ExitNodeID = profile.ExitNodeId,
        ExitNodeAllowLANAccess = profile.ExitNodeAllowLanAccess,
        WantRunning = wantRunning,
        Login = login,
    };

    private void ShowLoginUrl(TailscaleProfile profile, string url)
    {
        if (PendingLoginUrl == url)
            return;
        PendingLoginUrl = url;
        _log.Append(profile.Name, $"请在浏览器中完成登录: {url}");
        OpenInBrowser(url);
    }

    public void OpenInBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Append("Tailscale", $"[WARN] 无法自动打开浏览器，请手动打开登录链接: {ex.Message}");
        }
    }

    private Task SaveAsync() => _store.SaveProfilesAsync(_catalog.Profiles.Select(p => p.ToData()).ToList());
}
