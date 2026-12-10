using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

public sealed partial class ProfileCatalogService : ObservableObject
{
    public ObservableCollection<VpnProfile> Profiles { get; } = [];

    [ObservableProperty]
    public partial VpnProfile? SelectedProfile { get; set; }
}
