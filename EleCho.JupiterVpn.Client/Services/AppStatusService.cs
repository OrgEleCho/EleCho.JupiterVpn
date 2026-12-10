using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

public sealed partial class AppStatusService : ObservableObject
{
    [ObservableProperty] public partial string StatusMessage { get; set; } = "就绪";
    [ObservableProperty] public partial string ReconnectStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsShuttingDown { get; set; }

    public void UpdateGlobalStatus(IEnumerable<VpnProfile> profiles, VpnConnectionManager connectionManager)
    {
        var connectedProfiles = profiles.Where(p => connectionManager.IsConnected(p.Id)).ToList();
        if (connectedProfiles.Count == 0)
        {
            StatusMessage = "就绪";
        }
        else if (connectedProfiles.Count == 1)
        {
            StatusMessage = $"已连接: {connectedProfiles[0].Name}";
        }
        else
        {
            StatusMessage = $"已连接 {connectedProfiles.Count} 个: {string.Join(", ", connectedProfiles.Select(p => p.Name))}";
        }
    }
}
