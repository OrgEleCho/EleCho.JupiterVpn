using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.SslVpn;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class SslVpnProfileDialogViewModel : ViewModelBase
{
    public enum NetworkCategoryOption
    {
        Private,
        Public,
    }

    [ObservableProperty] public partial string ProfileName { get; set; } = "";
    [ObservableProperty] public partial bool AutoConnectOnStartup { get; set; }
    [ObservableProperty] public partial string Server { get; set; } = "";
    [ObservableProperty] public partial int Port { get; set; } = 10443;
    [ObservableProperty] public partial string Username { get; set; } = "";
    [ObservableProperty] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string AdapterName { get; set; } = "";
    [ObservableProperty] public partial int AdapterMtu { get; set; } = 1400;
    [ObservableProperty] public partial bool UseDefaultGateway { get; set; } = false;
    [ObservableProperty] public partial bool UseManualRoutes { get; set; }
    [ObservableProperty] public partial string ManualRoutes { get; set; } = "";
    [ObservableProperty] public partial bool UsePrivateNetworkProfile { get; set; } = true;
    [ObservableProperty] public partial bool ValidateServerCertificate { get; set; }
    [ObservableProperty] public partial NetworkCategoryOption SelectedNetworkCategory { get; set; } = NetworkCategoryOption.Private;
    [ObservableProperty] public partial bool InfiniteReconnect { get; set; }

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

    public ObservableCollection<ActiveHealthProbeMode> ActiveHealthProbeModes { get; } = new()
    {
        ActiveHealthProbeMode.IcmpPing
    };

    public ObservableCollection<NetworkCategoryOption> NetworkCategoryOptions { get; } = new()
    {
        NetworkCategoryOption.Private,
        NetworkCategoryOption.Public,
    };

    public bool IsEditMode { get; set; }
    public string DialogTitle => IsEditMode ? "编辑 SSLVPN 配置" : "新建 SSLVPN 配置";
    public Guid? ProfileId { get; set; }
    public bool? DialogResult { get; private set; }
    public Action? CloseAction { get; set; }

    public SslVpnProfileDialogViewModel()
    {
    }

    public SslVpnProfileDialogViewModel(SslVpnProfile profile)
    {
        IsEditMode = true;
        ProfileId = profile.Id;
        ProfileName = profile.Name;
        AutoConnectOnStartup = profile.AutoConnectOnStartup;
        Server = profile.Server;
        Port = profile.Port;
        Username = profile.Username;
        Password = profile.Password;
        AdapterName = profile.AdapterName;
        AdapterMtu = profile.AdapterMtu;
        UseDefaultGateway = profile.UseDefaultGateway;
        UseManualRoutes = profile.UseManualRoutes;
        ManualRoutes = profile.ManualRoutes;
        UsePrivateNetworkProfile = profile.UsePrivateNetworkProfile;
        ValidateServerCertificate = profile.ValidateServerCertificate;
        SelectedNetworkCategory = profile.UsePrivateNetworkProfile ? NetworkCategoryOption.Private : NetworkCategoryOption.Public;
        InfiniteReconnect = profile.InfiniteReconnect;

        ConnectTimeout = profile.ConnectTimeout;
        HeartbeatInterval = profile.HeartbeatInterval;
        TcpMssClamp = profile.TcpMssClamp;
        UdpSendWorkers = profile.UdpSendWorkers;
        DisableAdapterOffloads = profile.DisableAdapterOffloads;

        TunnelMode = profile.TunnelMode;
        RouteCoverType = profile.RouteCoverType;
        GmAlgorithmSel = profile.GmAlgorithmSel;

        EnableActiveHealthProbe = profile.EnableActiveHealthProbe;
        ActiveHealthProbeMode = profile.ActiveHealthProbeMode;
        ActiveHealthProbeTargetIp = profile.ActiveHealthProbeTargetIp;
        ActiveHealthProbeTimeoutMs = profile.ActiveHealthProbeTimeoutMs;
        ActiveHealthProbeFailThreshold = profile.ActiveHealthProbeFailThreshold;

        EnableTcpKeepAlive = profile.EnableTcpKeepAlive;
        TcpKeepAliveTimeMs = profile.TcpKeepAliveTimeMs;
        TcpKeepAliveIntervalMs = profile.TcpKeepAliveIntervalMs;
        TcpKeepAliveRetryCount = profile.TcpKeepAliveRetryCount;
    }

    public SslVpnProfile ToProfile()
    {
        return new SslVpnProfile
        {
            Id = ProfileId ?? Guid.NewGuid(),
            Name = ProfileName,
            AutoConnectOnStartup = AutoConnectOnStartup,
            Server = Server,
            Port = Port,
            Username = Username,
            Password = Password,
            AdapterName = AdapterName,
            AdapterMtu = AdapterMtu,
            UseDefaultGateway = UseDefaultGateway,
            UseManualRoutes = UseManualRoutes,
            ManualRoutes = ManualRoutes,
            UsePrivateNetworkProfile = SelectedNetworkCategory == NetworkCategoryOption.Private,
            ValidateServerCertificate = ValidateServerCertificate,
            InfiniteReconnect = InfiniteReconnect,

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
    }

    partial void OnUsePrivateNetworkProfileChanged(bool value)
    {
        SelectedNetworkCategory = value ? NetworkCategoryOption.Private : NetworkCategoryOption.Public;
    }

    partial void OnSelectedNetworkCategoryChanged(NetworkCategoryOption value)
    {
        UsePrivateNetworkProfile = value == NetworkCategoryOption.Private;
    }

    [RelayCommand]
    private void Confirm()
    {
        DialogResult = true;
        CloseAction?.Invoke();
    }

    [RelayCommand]
    private void Cancel()
    {
        DialogResult = false;
        CloseAction?.Invoke();
    }
}
