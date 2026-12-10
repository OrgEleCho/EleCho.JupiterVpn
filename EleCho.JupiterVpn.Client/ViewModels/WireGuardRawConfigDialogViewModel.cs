using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class WireGuardRawConfigDialogViewModel : ViewModelBase
{
    [ObservableProperty] public partial string ConfigText { get; set; } = "";
    [ObservableProperty] public partial string ErrorMessage { get; set; } = "";

    private readonly WireGuardProfile _profile;
    public bool? DialogResult { get; private set; }
    public Action? CloseAction { get; set; }

    public WireGuardRawConfigDialogViewModel()
    {
        _profile = new WireGuardProfile();
        ConfigText = GenerateEmptyConfig();
    }

    public WireGuardRawConfigDialogViewModel(WireGuardProfile profile)
    {
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        ConfigText = WireGuardConfigParser.Export(profile);

        if (string.IsNullOrWhiteSpace(ConfigText))
            ConfigText = GenerateEmptyConfig();
    }

    private static string GenerateEmptyConfig()
    {
        return """
               [Interface]
               PrivateKey =
               Address = 10.0.0.2/24
               DNS = 8.8.8.8

               [Peer]
               PublicKey =
               AllowedIPs = 0.0.0.0/0
               Endpoint = vpn.example.com:51820
               PersistentKeepalive = 25
               """;
    }

    [RelayCommand]
    private void Confirm()
    {
        try
        {
            var parsed = WireGuardConfigParser.Parse(ConfigText, _profile.Name);
            _profile.PrivateKey = parsed.PrivateKey;
            _profile.ServerPublicKey = parsed.ServerPublicKey;
            _profile.PresharedKey = parsed.PresharedKey;
            _profile.ServerEndpoint = parsed.ServerEndpoint;
            _profile.ServerPort = parsed.ServerPort;
            _profile.Address = parsed.Address;
            _profile.Dns = parsed.Dns;
            _profile.AllowedIPsText = parsed.AllowedIPsText;
            _profile.PersistentKeepalive = parsed.PersistentKeepalive;
            _profile.Mtu = parsed.Mtu;

            ErrorMessage = "";
            DialogResult = true;
            CloseAction?.Invoke();
        }
        catch (Exception ex)
        {
            // 解析失败：保持对话框打开，并告诉用户原因。
            ErrorMessage = $"配置解析失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        DialogResult = false;
        CloseAction?.Invoke();
    }
}
