using Avalonia.Controls;
using Avalonia.Interactivity;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Views;

/// <summary>窗口内对话框的内容, 由 MainWindow.OpenDialog 显示</summary>
public partial class SelectProtocolDialog : UserControl
{
    public SelectProtocolDialog()
    {
        InitializeComponent();
    }

    public SelectProtocolDialog(SelectProtocolDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void Choose(VpnProtocolType protocol)
    {
        if (DataContext is not SelectProtocolDialogViewModel vm)
            return;

        vm.SelectedProtocol = protocol;
        vm.ConfirmCommand.Execute(null);
    }

    private void Ssl_Click(object? sender, RoutedEventArgs e) => Choose(VpnProtocolType.SSLVPN);

    private void WireGuard_Click(object? sender, RoutedEventArgs e) => Choose(VpnProtocolType.WireGuard);

    private void Tailscale_Click(object? sender, RoutedEventArgs e) => Choose(VpnProtocolType.Tailscale);
}
