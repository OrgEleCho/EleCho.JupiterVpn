using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Messages;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;
using EleCho.JupiterVpn.Tailscale;

namespace EleCho.JupiterVpn.Client.ViewModels;

/// <summary>
/// Tailscale 的状态页：上面是账号（登录和连接分开，未连接时也显示 tailnet 信息），
/// 下面是连接后才有的本机地址、出口节点和设备列表。
/// </summary>
public partial class TailscaleStatusViewModel : VpnStatusViewModelBase
{
    private static readonly TailscaleExitNodeOption NoExitNode = new("", "不使用");

    private readonly VpnSessionService _sessionService;
    private readonly TailscaleAccountService _accounts;
    private readonly ProfileManagementService _profileManagementService;
    private readonly IMessenger _messenger;
    private TailscaleConnection? _connection;
    private TailscaleProfile? _profile;
    private bool _syncing;

    public TailscaleStatusViewModel(
        VpnSessionService sessionService,
        TailscaleAccountService accounts,
        ProfileManagementService profileManagementService,
        IMessenger messenger)
    {
        _sessionService = sessionService;
        _accounts = accounts;
        _profileManagementService = profileManagementService;
        _messenger = messenger;
        ExitNodes.Add(NoExitNode);
        SelectedExitNode = NoExitNode;

        _accounts.PropertyChanged += (_, _) => Dispatcher.UIThread.Post(RefreshAccount);
        _accounts.AccountChanged += (_, _) => Dispatcher.UIThread.Post(RefreshAccount);
    }

    public override string ProtocolName => "Tailscale";

    // ===== 账号 =====

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLoginPrompt), nameof(ShowConnectHint))]
    public partial bool IsLoggedIn { get; set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowLoginPrompt))]
    public partial bool IsLoggingIn { get; set; }

    /// <summary>没登录、也没在登录：显示"登录"按钮。</summary>
    public bool ShowLoginPrompt => !IsLoggedIn && !IsLoggingIn;

    [ObservableProperty] public partial string AccountDisplayName { get; set; } = "";
    [ObservableProperty] public partial string AccountName { get; set; } = "";
    /// <summary>头像位置显示的首字母。</summary>
    [ObservableProperty] public partial string AccountInitial { get; set; } = "";
    [ObservableProperty] public partial string TailnetName { get; set; } = "-";
    [ObservableProperty] public partial string MagicDnsSuffix { get; set; } = "-";
    [ObservableProperty] public partial string ControlServer { get; set; } = "-";
    [ObservableProperty] public partial string DeviceName { get; set; } = "-";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPendingLogin))]
    public partial string PendingLoginUrl { get; set; } = "";

    public bool HasPendingLogin => !string.IsNullOrEmpty(PendingLoginUrl);

    /// <summary>登录、退出、切换出口节点等操作的错误。</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasActionError))]
    public partial string ActionError { get; set; } = "";

    public bool HasActionError => !string.IsNullOrEmpty(ActionError);

    // ===== 连接后 =====

    /// <summary>已登录但没连接：设备和出口节点区域显示提示。</summary>
    public bool ShowConnectHint => IsLoggedIn && !IsConnected;

    [ObservableProperty] public partial string SelfAddresses { get; set; } = "-";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHealthWarning))]
    public partial string HealthWarning { get; set; } = "";

    public bool HasHealthWarning => !string.IsNullOrEmpty(HealthWarning);

    [ObservableProperty] public partial string PeerSummary { get; set; } = "";

    public ObservableCollection<TailscalePeerItem> Peers { get; } = [];

    public ObservableCollection<TailscaleExitNodeOption> ExitNodes { get; } = [];

    [ObservableProperty] public partial TailscaleExitNodeOption? SelectedExitNode { get; set; }

    [ObservableProperty] public partial bool ExitNodeAllowLanAccess { get; set; }

    public override void Reset()
    {
        base.Reset();
        _connection = null;
        _profile = null;
        ActionError = "";
        RefreshAccount();
        ClearRuntime();
    }

    public override void UpdateFromConnection(VpnConnection? connection, VpnProfile? profile)
    {
        if (profile is not TailscaleProfile tsProfile)
        {
            Reset();
            return;
        }

        if (!ReferenceEquals(_profile, tsProfile))
            ActionError = "";
        _profile = tsProfile;
        _connection = connection as TailscaleConnection;
        ProfileName = tsProfile.Name;
        ApplyProfileState(tsProfile);
        OnPropertyChanged(nameof(ShowConnectHint));
        RefreshAccount();

        var status = _connection is { IsConnected: true } ? _connection.Status : null;
        if (status is null)
        {
            ClearRuntime();
            return;
        }

        VirtualIp = _connection!.VirtualIp ?? "-";
        Gateway = status.CurrentTailnet?.Name ?? "-";
        RouteCount = _connection.RouteCount;
        RouteListTooltip = string.Join("\n", _connection.Routes);
        UploadTraffic = FormatBytes(_connection.UploadBytes);
        DownloadTraffic = FormatBytes(_connection.DownloadBytes);

        SelfAddresses = status.TailscaleIPs is { Length: > 0 } ips ? string.Join("\n", ips) : "-";
        HealthWarning = status.Health is { Length: > 0 } health ? string.Join("\n", health) : "";

        var peers = status.Peers
            .OrderByDescending(p => p.Online)
            .ThenBy(p => p.HostName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        SyncPeers(peers);
        PeerSummary = $"{peers.Count(p => p.Online)} 台在线 / 共 {peers.Count} 台";
        SyncExitNodes(peers);
    }

    /// <summary>账号区域：来自配置里缓存的账号信息和正在进行的登录。</summary>
    private void RefreshAccount()
    {
        var profile = _profile;
        IsLoggingIn = profile is not null && _accounts.LoggingInProfileId == profile.Id;
        PendingLoginUrl = IsLoggingIn ? _accounts.PendingLoginUrl : "";
        IsLoggedIn = profile?.IsLoggedIn == true;
        ControlServer = profile is null ? "-"
            : string.IsNullOrWhiteSpace(profile.ControlUrl) ? "Tailscale 官方服务器" : profile.ControlUrl;

        if (profile is { IsLoggedIn: true })
        {
            AccountName = profile.AccountName;
            AccountDisplayName = string.IsNullOrEmpty(profile.AccountDisplayName) ? profile.AccountName : profile.AccountDisplayName;
            AccountInitial = AccountDisplayName.Length > 0 ? AccountDisplayName[..1].ToUpperInvariant() : "?";
            TailnetName = Dash(profile.Tailnet);
            MagicDnsSuffix = Dash(profile.MagicDnsSuffix);
            DeviceName = Dash(profile.DeviceName);
        }
        else
        {
            AccountName = "";
            AccountDisplayName = "";
            AccountInitial = "";
            TailnetName = "-";
            MagicDnsSuffix = "-";
            DeviceName = "-";
        }

        static string Dash(string value) => string.IsNullOrEmpty(value) ? "-" : value;
    }

    private void ClearRuntime()
    {
        ClearRuntimeDetails();
        SelfAddresses = "-";
        HealthWarning = "";
        PeerSummary = "";
        Peers.Clear();
        _syncing = true;
        try
        {
            ExitNodes.Clear();
            ExitNodes.Add(NoExitNode);
            SelectedExitNode = NoExitNode;
            ExitNodeAllowLanAccess = _profile?.ExitNodeAllowLanAccess ?? false;
        }
        finally
        {
            _syncing = false;
        }
    }

    /// <summary>设备列表原地更新：顺序没变时只改各行的内容，避免整表闪烁。</summary>
    private void SyncPeers(IReadOnlyList<TailscalePeer> peers)
    {
        if (!Peers.Select(p => p.Id).SequenceEqual(peers.Select(p => p.Id)))
        {
            Peers.Clear();
            foreach (var peer in peers)
                Peers.Add(new TailscalePeerItem(peer.Id));
        }

        for (var i = 0; i < peers.Count; i++)
            Peers[i].Update(peers[i]);
    }

    private void SyncExitNodes(IReadOnlyList<TailscalePeer> peers)
    {
        var options = peers
            .Where(p => p.ExitNodeOption)
            .OrderBy(p => p.HostName, StringComparer.CurrentCultureIgnoreCase)
            .Select(p => new TailscaleExitNodeOption(p.Id, p.HostName))
            .Prepend(NoExitNode)
            .ToList();
        var current = peers.FirstOrDefault(p => p.ExitNode)?.Id ?? "";

        _syncing = true;
        try
        {
            if (!ExitNodes.SequenceEqual(options))
            {
                ExitNodes.Clear();
                foreach (var option in options)
                    ExitNodes.Add(option);
            }
            SelectedExitNode = ExitNodes.FirstOrDefault(o => o.Id == current) ?? NoExitNode;
            ExitNodeAllowLanAccess = _profile?.ExitNodeAllowLanAccess ?? false;
        }
        finally
        {
            _syncing = false;
        }
    }

    partial void OnSelectedExitNodeChanged(TailscaleExitNodeOption? value)
    {
        if (!_syncing && value is not null)
            _ = ApplyExitNodeAsync(value.Id, ExitNodeAllowLanAccess);
    }

    partial void OnExitNodeAllowLanAccessChanged(bool value)
    {
        if (!_syncing)
            _ = ApplyExitNodeAsync(SelectedExitNode?.Id ?? "", value);
    }

    /// <summary>切换出口节点，并记进配置，下次连接时沿用。</summary>
    private async Task ApplyExitNodeAsync(string exitNodeId, bool allowLanAccess)
    {
        if (_connection is not { IsConnected: true } connection || _profile is null)
            return;
        try
        {
            ActionError = "";
            await connection.SetExitNodeAsync(exitNodeId, allowLanAccess);
            _profile.ExitNodeId = exitNodeId;
            _profile.ExitNodeAllowLanAccess = allowLanAccess;
            await _profileManagementService.SaveProfilesAsync();
        }
        catch (Exception ex)
        {
            ActionError = $"切换出口节点失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LoginAsync()
    {
        if (_profile is not { } profile || profile.IsLoggedIn)
            return;
        ActionError = "";
        try
        {
            await _accounts.LoginAsync(profile);
        }
        catch (OperationCanceledException ex)
        {
            if (ex.Message != "已取消登录")
                ActionError = ex.Message;
        }
        catch (Exception ex)
        {
            ActionError = $"登录失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CancelLogin() => _accounts.CancelLogin();

    [RelayCommand]
    private void OpenLoginUrl()
    {
        if (HasPendingLogin)
            _accounts.OpenInBrowser(PendingLoginUrl);
    }

    /// <summary>退出登录：这台电脑从 tailnet 注销，已连接时一并断开。</summary>
    [RelayCommand]
    private async Task LogoutAsync()
    {
        if (_profile is not { IsLoggedIn: true } profile)
            return;
        var confirmed = await _messenger.Send(new ConfirmDialogMessage(
            $"退出后这台电脑会从 {profile.Tailnet} 注销，下次使用需要重新登录。确定吗？", "退出 Tailscale 登录"));
        if (!confirmed)
            return;

        ActionError = "";
        var connection = _connection;
        try
        {
            await _accounts.LogoutAsync(profile, connection);
        }
        catch (Exception ex)
        {
            ActionError = $"退出登录失败: {ex.Message}";
            return;
        }
        if (connection is { IsConnected: true })
            await _sessionService.DisconnectProfileAsync(profile);
    }

    [RelayCommand]
    private async Task CopyTextAsync(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text) && text != "-")
            await _messenger.Send(new CopyTextToClipboardMessage(text));
    }
}

/// <summary>出口节点选项；Id 为空表示不用出口节点。</summary>
public sealed record TailscaleExitNodeOption(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>设备列表里的一行。</summary>
public sealed partial class TailscalePeerItem(string id) : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty] public partial string Name { get; set; } = "";
    [ObservableProperty] public partial string Os { get; set; } = "";
    /// <summary>首选地址（IPv4），点击复制。</summary>
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string AllAddresses { get; set; } = "";
    [ObservableProperty] public partial bool Online { get; set; }
    [ObservableProperty] public partial bool IsExitNode { get; set; }
    /// <summary>直连 / 中继 / 离线。</summary>
    [ObservableProperty] public partial string ConnectionText { get; set; } = "";

    public void Update(TailscalePeer peer)
    {
        Name = string.IsNullOrEmpty(peer.HostName) ? peer.DNSName : peer.HostName;
        Os = peer.OS;
        var ips = peer.TailscaleIPs ?? [];
        Address = ips.FirstOrDefault(ip => !ip.Contains(':')) ?? ips.FirstOrDefault() ?? "";
        AllAddresses = string.Join("\n", ips);
        Online = peer.Online;
        IsExitNode = peer.ExitNode;
        ConnectionText = !peer.Online ? "离线"
            : !string.IsNullOrEmpty(peer.CurAddr) ? $"直连 {peer.CurAddr}"
            : !string.IsNullOrEmpty(peer.Relay) ? $"中继 {peer.Relay}"
            : "在线";
    }
}
