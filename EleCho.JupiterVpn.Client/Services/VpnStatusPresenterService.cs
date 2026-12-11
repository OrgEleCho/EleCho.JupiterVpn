using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Services;

public sealed partial class VpnStatusPresenterService : ObservableObject
{
    private readonly VpnConnectionManager _connectionManager;

    public SslVpnStatusViewModel SslVpnStatus { get; }
    public WireGuardStatusViewModel WireGuardStatus { get; }
    public TailscaleStatusViewModel TailscaleStatus { get; }

    [ObservableProperty]
    public partial VpnStatusViewModelBase? CurrentStatusViewModel { get; set; }

    public VpnStatusPresenterService(
        VpnConnectionManager connectionManager,
        SslVpnStatusViewModel sslVpnStatus,
        WireGuardStatusViewModel wireGuardStatus,
        TailscaleStatusViewModel tailscaleStatus)
    {
        _connectionManager = connectionManager;
        SslVpnStatus = sslVpnStatus;
        WireGuardStatus = wireGuardStatus;
        TailscaleStatus = tailscaleStatus;
    }

    public void RefreshSelectedProfile(VpnProfile? selectedProfile)
    {
        if (selectedProfile is null)
        {
            CurrentStatusViewModel = null;
            return;
        }

        var conn = _connectionManager.GetConnection(selectedProfile.Id);
        if (selectedProfile is SslVpnProfile)
        {
            CurrentStatusViewModel = SslVpnStatus;
            SslVpnStatus.UpdateFromConnection(conn, selectedProfile);
            return;
        }

        if (selectedProfile is WireGuardProfile)
        {
            CurrentStatusViewModel = WireGuardStatus;
            WireGuardStatus.UpdateFromConnection(conn, selectedProfile);
            return;
        }

        if (selectedProfile is TailscaleProfile)
        {
            CurrentStatusViewModel = TailscaleStatus;
            TailscaleStatus.UpdateFromConnection(conn, selectedProfile);
            return;
        }

        CurrentStatusViewModel = null;
    }

    public void RefreshTraffic(VpnProfile? selectedProfile)
    {
        if (selectedProfile is null || CurrentStatusViewModel is null)
            return;

        var conn = _connectionManager.GetConnection(selectedProfile.Id);
        CurrentStatusViewModel.UpdateFromConnection(conn, selectedProfile);
    }
}
