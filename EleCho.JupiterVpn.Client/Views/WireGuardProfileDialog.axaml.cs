using Avalonia.Controls;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Views;

/// <summary>窗口内对话框的内容, 由 MainWindow.OpenDialog 显示</summary>
public partial class WireGuardProfileDialog : UserControl
{
    public WireGuardProfileDialog()
    {
        InitializeComponent();
    }

    public WireGuardProfileDialog(WireGuardProfileDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
