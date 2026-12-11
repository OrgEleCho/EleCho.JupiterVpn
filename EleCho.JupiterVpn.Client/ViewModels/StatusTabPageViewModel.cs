using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;
using Avalonia.Threading;

namespace EleCho.JupiterVpn.Client.ViewModels;

public sealed partial class StatusTabPageViewModel : TabPageViewModel
{
    private readonly ProfileCatalogService _catalog;
    private readonly VpnSessionService _vpnSessionService;
    private readonly VpnConnectionManager _connectionManager;
    private readonly VpnStatusPresenterService _statusPresenter;
    private readonly AppStatusService _appStatus;

    public StatusTabPageViewModel(
        ProfileCatalogService catalog,
        VpnSessionService vpnSessionService,
        VpnConnectionManager connectionManager,
        VpnStatusPresenterService statusPresenter,
        AppStatusService appStatus,
        TailscaleAccountService tailscaleAccounts) : base("状态")
    {
        // Tailscale 登录 / 退出后，连接按钮的可用状态跟着变
        tailscaleAccounts.AccountChanged += (_, _) => Dispatcher.UIThread.Post(RefreshCommandStates);

        _catalog = catalog;
        _vpnSessionService = vpnSessionService;
        _connectionManager = connectionManager;
        _statusPresenter = statusPresenter;
        _appStatus = appStatus;

        _statusPresenter.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VpnStatusPresenterService.CurrentStatusViewModel))
            {
                OnPropertyChanged(nameof(CurrentStatusViewModel));
            }
        };

        _appStatus.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AppStatusService.StatusMessage) or nameof(AppStatusService.ReconnectStatus))
                OnPropertyChanged(e.PropertyName);

            if (e.PropertyName == nameof(AppStatusService.IsShuttingDown))
                RefreshCommandStates();
        };

        _catalog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfileCatalogService.SelectedProfile))
            {
                _statusPresenter.RefreshSelectedProfile(_catalog.SelectedProfile);
                RefreshCommandStates();
            }
        };

        _connectionManager.ConnectionStateChanged += (_, changedProfile) =>
        {
            void DoRefresh()
            {
                // 先同步状态到 ViewModel，再刷新按钮（否则 CanConnect/CanDisconnect 读到旧值）
                var p = _catalog.SelectedProfile;
                if (p is not null && p.Id == changedProfile.Id)
                {
                    SyncProfileState(p);
                    _statusPresenter.RefreshSelectedProfile(p);
                }
                RefreshCommandStates();
            }

            if (Dispatcher.UIThread.CheckAccess())
                DoRefresh();
            else
                Dispatcher.UIThread.Post(DoRefresh);
        };
    }

    public VpnStatusViewModelBase? CurrentStatusViewModel => _statusPresenter.CurrentStatusViewModel;
    public string StatusMessage => _appStatus.StatusMessage;
    public string ReconnectStatus => _appStatus.ReconnectStatus;

    private bool CanConnect()
    {
        var profile = _catalog.SelectedProfile;
        return !_appStatus.IsShuttingDown &&
            profile is not null &&
            profile is not TailscaleProfile { IsLoggedIn: false } &&
            _connectionManager.GetRuntimeState(profile.Id).connectionState is VpnConnectionState.Disconnected or VpnConnectionState.Error;
    }

    private bool CanDisconnect()
    {
        var profile = _catalog.SelectedProfile;
        return profile is not null && _connectionManager.GetRuntimeState(profile.Id).connectionState is VpnConnectionState.Connected or VpnConnectionState.Connecting;
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        var profile = _catalog.SelectedProfile;
        if (_appStatus.IsShuttingDown || profile is null)
            return;

        RefreshCommandStates();
        _statusPresenter.RefreshSelectedProfile(_catalog.SelectedProfile);

        await Task.Yield();

        if (_appStatus.IsShuttingDown)
            return;

        try
        {
            await _vpnSessionService.ConnectProfileAsync(profile);
        }
        catch
        {
        }
        finally
        {
            // 同步刷新状态（不依赖 Post 延迟）
            SyncProfileState(profile);
            _appStatus.UpdateGlobalStatus(_catalog.Profiles, _connectionManager);
            _statusPresenter.RefreshSelectedProfile(_catalog.SelectedProfile);
            RefreshCommandStates();
        }
    }

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        var profile = _catalog.SelectedProfile;
        if (profile is null) return;

        await _vpnSessionService.DisconnectProfileAsync(profile);
        SyncProfileState(profile);
        _appStatus.UpdateGlobalStatus(_catalog.Profiles, _connectionManager);
        _statusPresenter.RefreshSelectedProfile(_catalog.SelectedProfile);
        RefreshCommandStates();
    }

    private void RefreshCommandStates()
    {
        ConnectCommand.NotifyCanExecuteChanged();
        DisconnectCommand.NotifyCanExecuteChanged();
    }

    private void SyncProfileState(VpnProfile profile)
    {
        var s = _connectionManager.GetRuntimeState(profile.Id);
        profile.LastError = s.lastError;
        profile.StatusMessage = s.statusMessage;
        profile.ConnectionState = s.connectionState;
    }
}
