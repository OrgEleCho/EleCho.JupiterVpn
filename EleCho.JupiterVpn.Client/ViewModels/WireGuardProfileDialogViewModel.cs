using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class WireGuardProfileDialogViewModel : ViewModelBase
{
    public enum NetworkCategoryOption
    {
        Private,
        Public,
    }

    [ObservableProperty] public partial string ProfileName { get; set; } = "";
    [ObservableProperty] public partial bool AutoConnectOnStartup { get; set; }
    [ObservableProperty] public partial string PrivateKey { get; set; } = "";
    [ObservableProperty] public partial string ServerPublicKey { get; set; } = "";
    [ObservableProperty] public partial string PresharedKey { get; set; } = "";
    [ObservableProperty] public partial string ServerEndpoint { get; set; } = "";
    [ObservableProperty] public partial int ServerPort { get; set; } = 51820;
    [ObservableProperty] public partial string Address { get; set; } = "";
    [ObservableProperty] public partial string Dns { get; set; } = "";
    [ObservableProperty] public partial string AllowedIPs { get; set; } = "0.0.0.0/0";
    [ObservableProperty] public partial int PersistentKeepalive { get; set; } = 25;
    [ObservableProperty] public partial string AdapterName { get; set; } = "";
    [ObservableProperty] public partial int Mtu { get; set; } = 0;
    [ObservableProperty] public partial bool UsePrivateNetworkProfile { get; set; } = true;
    [ObservableProperty] public partial NetworkCategoryOption SelectedNetworkCategory { get; set; } = NetworkCategoryOption.Private;
    [ObservableProperty] public partial bool InfiniteReconnect { get; set; }

    public bool IsEditMode { get; set; }
    public string DialogTitle => IsEditMode ? "编辑 WireGuard 配置" : "新建 WireGuard 配置";
    public Guid? ProfileId { get; set; }
    public bool? DialogResult { get; private set; }
    public Action? CloseAction { get; set; }

    public System.Collections.ObjectModel.ObservableCollection<NetworkCategoryOption> NetworkCategoryOptions { get; } = new()
    {
        NetworkCategoryOption.Private,
        NetworkCategoryOption.Public,
    };

    public WireGuardProfileDialogViewModel()
    {
    }

    public WireGuardProfileDialogViewModel(WireGuardProfile profile)
    {
        IsEditMode = true;
        ProfileId = profile.Id;
        ProfileName = profile.Name;
        AutoConnectOnStartup = profile.AutoConnectOnStartup;
        PrivateKey = profile.PrivateKey;
        ServerPublicKey = profile.ServerPublicKey;
        PresharedKey = profile.PresharedKey;
        ServerEndpoint = profile.ServerEndpoint;
        ServerPort = profile.ServerPort;
        Address = profile.Address;
        Dns = profile.Dns;
        AllowedIPs = profile.AllowedIPsText;
        PersistentKeepalive = profile.PersistentKeepalive;
        AdapterName = profile.AdapterName;
        Mtu = profile.Mtu;
        UsePrivateNetworkProfile = profile.UsePrivateNetworkProfile;
        SelectedNetworkCategory = profile.UsePrivateNetworkProfile ? NetworkCategoryOption.Private : NetworkCategoryOption.Public;
        InfiniteReconnect = profile.InfiniteReconnect;
    }

    public WireGuardProfile ToProfile()
    {
        return new WireGuardProfile
        {
            Id = ProfileId ?? Guid.NewGuid(),
            Name = ProfileName,
            AutoConnectOnStartup = AutoConnectOnStartup,
            PrivateKey = PrivateKey,
            ServerPublicKey = ServerPublicKey,
            PresharedKey = PresharedKey.Trim(),
            ServerEndpoint = ServerEndpoint,
            ServerPort = ServerPort,
            Address = Address,
            Dns = Dns,
            AllowedIPsText = AllowedIPs,
            PersistentKeepalive = PersistentKeepalive,
            AdapterName = AdapterName,
            // 0 = 自动；手动值低于 576 时 netsh 会拒绝，提前钳到合法范围。
            Mtu = Mtu <= 0 ? 0 : Math.Clamp(Mtu, 576, 65535),
            UsePrivateNetworkProfile = SelectedNetworkCategory == NetworkCategoryOption.Private,
            InfiniteReconnect = InfiniteReconnect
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
