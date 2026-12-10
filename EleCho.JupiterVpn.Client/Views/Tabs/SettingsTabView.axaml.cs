using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Styling;
using EleCho.JupiterVpn.Client.ViewModels;
using Material3Expressive.Components;

namespace EleCho.JupiterVpn.Client.Views.Tabs;

public partial class SettingsTabView : UserControl
{
    public SettingsTabView()
    {
        InitializeComponent();
        // 行底色按明暗切换 (Styles/Pages.axaml 的 .dark)
        ActualThemeVariantChanged += (_, _) => SyncDarkClass();
        SyncDarkClass();
    }

    private SettingsTabPageViewModel? ViewModel => DataContext as SettingsTabPageViewModel;

    private void SyncDarkClass() => Pane.Classes.Set("dark", ActualThemeVariant == ThemeVariant.Dark);

    private void Swatch_CheckedChangeRequested(object? sender, IconCheckedChangeEventArgs e)
    {
        if (sender is Control { DataContext: ThemeSeedOption option } && e.Value)
            ViewModel?.SelectSeed(option);
    }

    /// <summary>连接按钮组是单选: 点了已选中的按钮也保持选中</summary>
    private void ThemeModeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton button)
            button.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
    }

    private void AutoStartRow_CheckedChangeRequested(object? sender, ListItemCheckedChangeEventArgs e)
    {
        if (ViewModel is { } vm)
            vm.AutoStartEnabled = e.Value;
    }

    private void ReconnectRow_CheckedChangeRequested(object? sender, ListItemCheckedChangeEventArgs e)
    {
        if (ViewModel is { } vm)
            vm.AutoReconnectEnabled = e.Value;
    }
}
