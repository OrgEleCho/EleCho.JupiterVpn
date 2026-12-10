using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using EleCho.JupiterVpn.Client.Controls;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.ViewModels;
using Material3Expressive.Foundation.Overlays;

namespace EleCho.JupiterVpn.Client.Views;

public partial class ConnectionsPage : UserControl
{
    public ConnectionsPage()
    {
        InitializeComponent();
        MenuShapes.Apply(ProfileMenu);
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    private void AddButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control anchor && this.FindAncestorOfType<MainWindow>() is { } window)
            window.OpenNewMenu(anchor);
    }

    private void Profile_ContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control { DataContext: VpnProfile profile } row || ViewModel is not { } vm)
            return;

        vm.SelectedProfile = profile;
        ConnectMenuItem.IsEnabled = vm.ConnectCommand.CanExecute(null);
        DisconnectMenuItem.IsEnabled = vm.DisconnectCommand.CanExecute(null);
        DeleteMenuItem.IsEnabled = vm.DeleteProfileCommand.CanExecute(null);
        RawConfigMenuItem.IsVisible = profile is WireGuardProfile;
        // 鼠标右键: 菜单从光标处弹出; 键盘 (菜单键 / Shift+F10) 没有光标位置, 贴着整行弹出
        if (e.TryGetPosition(this, out var point))
        {
            MenuAnchor.Margin = new Thickness(point.X, point.Y, 0, 0);
            ProfileMenu.PlacementTarget = MenuAnchor;
            // 先排版, 菜单按锚点的新位置定位
            UpdateLayout();
        }
        else
        {
            ProfileMenu.PlacementTarget = row;
        }
        ProfileMenu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>双击配置: 未连接时连接, 已连接时断开</summary>
    private void Profile_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: VpnProfile profile } || ViewModel is not { } vm)
            return;

        vm.SelectedProfile = profile;
        if (vm.ConnectCommand.CanExecute(null))
            vm.ConnectCommand.Execute(null);
        else if (vm.DisconnectCommand.CanExecute(null))
            vm.DisconnectCommand.Execute(null);
        e.Handled = true;
    }

    private void ProfileMenu_DismissRequested(object? sender, DismissRequestedEventArgs e) => ProfileMenu.IsOpen = false;

    private void Run(System.Windows.Input.ICommand command)
    {
        ProfileMenu.IsOpen = false;
        if (command.CanExecute(null))
            command.Execute(null);
    }

    private void ConnectMenuItem_Click(object? sender, RoutedEventArgs e) => Run(ViewModel!.ConnectCommand);

    private void DisconnectMenuItem_Click(object? sender, RoutedEventArgs e) => Run(ViewModel!.DisconnectCommand);

    private void EditMenuItem_Click(object? sender, RoutedEventArgs e) => Run(ViewModel!.EditProfileCommand);

    private void RawConfigMenuItem_Click(object? sender, RoutedEventArgs e) => Run(ViewModel!.EditWireGuardRawCommand);

    private void CloneMenuItem_Click(object? sender, RoutedEventArgs e) => Run(ViewModel!.CloneProfileCommand);

    private void DeleteMenuItem_Click(object? sender, RoutedEventArgs e) => Run(ViewModel!.DeleteProfileCommand);
}
