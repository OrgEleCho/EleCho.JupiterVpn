using Avalonia.Controls;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Views;

/// <summary>窗口内对话框的内容, 由 MainWindow.OpenDialog 显示</summary>
public partial class TailscaleProfileDialog : UserControl
{
    public TailscaleProfileDialog()
    {
        InitializeComponent();
    }

    public TailscaleProfileDialog(TailscaleProfileDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
