using Avalonia.Controls;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Views;

/// <summary>窗口内对话框的内容, 由 MainWindow.OpenDialog 显示</summary>
public partial class SplitDnsRuleDialog : UserControl
{
    public SplitDnsRuleDialog()
    {
        InitializeComponent();
    }

    public SplitDnsRuleDialog(SplitDnsRuleDialogViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }
}
