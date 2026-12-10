using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class SslVpnStatusViewModel : VpnStatusViewModelBase
{
    public override string ProtocolName => "SSLVPN";

    [ObservableProperty] public partial string ServerAddress { get; set; } = "-";
    [ObservableProperty] public partial string SubnetMask { get; set; } = "-";
    [ObservableProperty] public partial int Mtu { get; set; }
    [ObservableProperty] public partial string Dns { get; set; } = "-";
    [ObservableProperty] public partial string UdpQueueDepth { get; set; } = "0";
    [ObservableProperty] public partial bool UseDefaultGateway { get; set; }
    [ObservableProperty] public partial string LastHeartbeat { get; set; } = "-";
    [ObservableProperty] public partial string ControlTcpState { get; set; } = "-";

    public override void Reset()
    {
        base.Reset();
        ServerAddress = "-";
        SubnetMask = "-";
        Mtu = 0;
        Dns = "-";
        UdpQueueDepth = "0";
        UseDefaultGateway = false;
        LastHeartbeat = "-";
        ControlTcpState = "-";
    }

    public override void UpdateFromConnection(VpnConnection? connection, VpnProfile? profile)
    {
        if (profile is not SslVpnProfile sslProfile)
        {
            Reset();
            return;
        }

        ProfileName = sslProfile.Name;
        ApplyProfileState(sslProfile);
        ServerAddress = $"{sslProfile.Server}:{sslProfile.Port}";
        UseDefaultGateway = sslProfile.UseDefaultGateway;
        Mtu = sslProfile.AdapterMtu;

        if (connection is SslVpnConnection sslConn && sslConn.IsConnected)
        {
            VirtualIp = sslConn.VirtualIp ?? "-";
            Gateway = sslConn.Gateway ?? "-";
            SubnetMask = sslConn.SubnetMask ?? "-";
            Dns = sslConn.Dns ?? "-";
            RouteCount = sslConn.RouteCount;
            RouteListTooltip = sslConn.Routes.Count > 0
                ? string.Join("\n", sslConn.Routes)
                : "无路由";

            UploadTraffic = FormatBytes(sslConn.UploadBytes);
            DownloadTraffic = FormatBytes(sslConn.DownloadBytes);

            var (_, _, depth, _) = sslConn.UdpSendQueueStats;
            UdpQueueDepth = depth.ToString("N0");

            LastHeartbeat = sslConn.LastHeartbeatAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-";

            if (sslConn.IsControlSocketClosed)
                ControlTcpState = "Closed";
            else if (sslConn.IsControlChannelConnected)
                ControlTcpState = "Connected";
            else if (sslConn.IsControlTcpConnected)
                ControlTcpState = "TcpConnected";
            else
                ControlTcpState = "Disconnected";
        }
        else
        {
            ClearRuntimeDetails();
            SubnetMask = "-";
            Dns = "-";
            UdpQueueDepth = "0";
            LastHeartbeat = "-";
            ControlTcpState = sslProfile.ConnectionState == VpnConnectionState.Connected
                ? "连接对象缺失"
                : "-";
        }
    }
}
