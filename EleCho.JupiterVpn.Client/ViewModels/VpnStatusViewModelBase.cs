using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EleCho.JupiterVpn.Client.ViewModels;

public abstract partial class VpnStatusViewModelBase : ViewModelBase
{
    [ObservableProperty] public partial string ProfileName { get; set; } = "-";
    [ObservableProperty] public partial VpnConnectionState ConnectionState { get; set; } = VpnConnectionState.Disconnected;
    [ObservableProperty] public partial string VirtualIp { get; set; } = "-";
    [ObservableProperty] public partial string Gateway { get; set; } = "-";
    [ObservableProperty] public partial int RouteCount { get; set; }
    [ObservableProperty] public partial string RouteListTooltip { get; set; } = "";
    [ObservableProperty] public partial string UploadTraffic { get; set; } = "0 B";
    [ObservableProperty] public partial string DownloadTraffic { get; set; } = "0 B";

    public abstract string ProtocolName { get; }
    /// <summary>
    /// 状态下面的补充说明，只放错误、"等待网络恢复..."这类额外信息；
    /// 没有额外信息或和大字状态重复（如"未连接""断开中..."）时为空，界面上整行隐藏
    /// </summary>
    public string StatusDescription
    {
        get
        {
            var text = ConnectionState switch
            {
                VpnConnectionState.Connected => string.IsNullOrWhiteSpace(LastError) ? StatusMessage : LastError,
                VpnConnectionState.Error => string.IsNullOrWhiteSpace(LastError) ? StatusMessage : LastError,
                _ => StatusMessage
            };
            text = text?.Trim() ?? "";
            return text.TrimEnd('.', '。', '…') == MainViewModel.GetStateText(ConnectionState) ? "" : text;
        }
    }

    [ObservableProperty] public partial string StatusMessage { get; set; } = "";
    [ObservableProperty] public partial string LastError { get; set; } = "";

    public bool IsConnected => ConnectionState == VpnConnectionState.Connected;
    public bool IsTransitioning => ConnectionState is VpnConnectionState.Connecting or VpnConnectionState.Disconnecting;
    public bool HasError => ConnectionState == VpnConnectionState.Error;
    /// <summary>可以发起连接 (未连接或出错)</summary>
    public bool CanStart => ConnectionState is VpnConnectionState.Disconnected or VpnConnectionState.Error;

    partial void OnConnectionStateChanged(VpnConnectionState value)
    {
        OnPropertyChanged(nameof(StatusDescription));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(IsTransitioning));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(CanStart));
    }
    partial void OnStatusMessageChanged(string value) => OnPropertyChanged(nameof(StatusDescription));
    partial void OnLastErrorChanged(string value) => OnPropertyChanged(nameof(StatusDescription));

    public virtual void Reset()
    {
        ProfileName = "-";
        ConnectionState = VpnConnectionState.Disconnected;
        StatusMessage = "";
        LastError = "";
        VirtualIp = "-";
        Gateway = "-";
        RouteCount = 0;
        RouteListTooltip = "";
        UploadTraffic = "0 B";
        DownloadTraffic = "0 B";
    }

    public abstract void UpdateFromConnection(VpnConnection? connection, VpnProfile? profile);

    protected void ApplyProfileState(VpnProfile profile)
    {
        ConnectionState = profile.ConnectionState;
        StatusMessage = profile.StatusMessage;
        LastError = profile.LastError;
    }

    protected void ClearRuntimeDetails()
    {
        VirtualIp = "-";
        Gateway = "-";
        RouteCount = 0;
        RouteListTooltip = "";
        UploadTraffic = "0 B";
        DownloadTraffic = "0 B";
    }

    protected static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F2} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}
