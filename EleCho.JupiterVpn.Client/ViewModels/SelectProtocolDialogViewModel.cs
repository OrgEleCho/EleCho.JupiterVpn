using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class SelectProtocolDialogViewModel : ViewModelBase
{
    [ObservableProperty] public partial VpnProtocolType SelectedProtocol { get; set; } = VpnProtocolType.SSLVPN;

    public bool? DialogResult { get; private set; }
    public Action? CloseAction { get; set; }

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
