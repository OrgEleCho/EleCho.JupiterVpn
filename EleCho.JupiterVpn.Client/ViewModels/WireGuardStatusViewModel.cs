using System;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class WireGuardStatusViewModel : VpnStatusViewModelBase
{
    public override string ProtocolName => "WireGuard";

    [ObservableProperty] public partial string ServerEndpoint { get; set; } = "-";
    [ObservableProperty] public partial string LocalAddress { get; set; } = "-";
    [ObservableProperty] public partial string Dns { get; set; } = "-";
    [ObservableProperty] public partial string LastHandshake { get; set; } = "-";
    [ObservableProperty] public partial int PersistentKeepalive { get; set; }

    [ObservableProperty] public partial string MtuText { get; set; } = "-";

    public override void Reset()
    {
        base.Reset();
        ServerEndpoint = "-";
        LocalAddress = "-";
        Dns = "-";
        LastHandshake = "-";
        PersistentKeepalive = 0;
        MtuText = "-";
    }

    public override void UpdateFromConnection(VpnConnection? connection, VpnProfile? profile)
    {
        if (profile is not WireGuardProfile wgProfile)
        {
            Reset();
            return;
        }

        ProfileName = wgProfile.Name;
        ApplyProfileState(wgProfile);
        ServerEndpoint = $"{wgProfile.ServerEndpoint}:{wgProfile.ServerPort}";
        LocalAddress = wgProfile.Address ?? "-";
        Dns = wgProfile.DnsServers is { Length: > 0 } ? string.Join(", ", wgProfile.DnsServers) : "-";
        PersistentKeepalive = wgProfile.PersistentKeepalive;
        MtuText = wgProfile.Mtu > 0
            ? Math.Clamp(wgProfile.Mtu, WireGuardConnection.MinWgMtu, WireGuardConnection.MaxWgMtu).ToString()
            : $"自动 ({WireGuardConnection.DefaultDirectWgMtu})";

        if (connection is WireGuardConnection wgConn && wgConn.IsConnected)
        {
            VirtualIp = wgConn.VirtualIp ?? "-";
            Gateway = wgConn.Gateway ?? "-";
            RouteCount = wgConn.RouteCount;
            RouteListTooltip = wgConn.Routes.Count > 0
                ? string.Join("\n", wgConn.Routes)
                : "无路由";

            UploadTraffic = FormatBytes(wgConn.UploadBytes);
            DownloadTraffic = FormatBytes(wgConn.DownloadBytes);

            var handshake = wgConn.LastHandshake;
            LastHandshake = handshake.HasValue && handshake.Value > DateTimeOffset.MinValue
                ? handshake.Value.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss")
                : "-";
        }
        else
        {
            ClearRuntimeDetails();
            LastHandshake = "-";
        }
    }
}
