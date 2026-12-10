using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.ViewModels;

namespace EleCho.JupiterVpn.Client.Views.Tabs;

public partial class SplitDnsTabView : UserControl
{
    public SplitDnsTabView() => InitializeComponent();

    private SplitDnsTabPageViewModel? ViewModel => DataContext as SplitDnsTabPageViewModel;

    private void Rule_Click(object? sender, RoutedEventArgs e)
    {
        // 只认整行的点击, 不认行内按钮冒泡上来的 Click
        if (ReferenceEquals(e.Source, sender) && sender is Control { DataContext: SplitDnsRule rule } && ViewModel is { } vm)
            vm.SelectedRule = rule;
    }

    private async void Rule_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: SplitDnsRule rule } || ViewModel is not { } vm)
            return;

        vm.SelectedRule = rule;
        if (vm.EditRuleCommand.CanExecute(null))
        {
            e.Handled = true;
            await vm.EditRuleCommand.ExecuteAsync(null);
        }
    }

    private async void EditRule_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SplitDnsRule rule } || ViewModel is not { } vm)
            return;

        e.Handled = true;
        vm.SelectedRule = rule;
        if (vm.EditRuleCommand.CanExecute(null))
            await vm.EditRuleCommand.ExecuteAsync(null);
    }

    private async void DeleteRule_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: SplitDnsRule rule } || ViewModel is not { } vm)
            return;

        e.Handled = true;
        vm.SelectedRule = rule;
        if (vm.DeleteCommand.CanExecute(null))
            await vm.DeleteCommand.ExecuteAsync(null);
    }
}
