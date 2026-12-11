using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using EleCho.JupiterVpn.Client.Messages;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;
using EleCho.JupiterVpn.Client.Services.Theme;
using EleCho.JupiterVpn.Client.ViewModels;
using EleCho.JupiterVpn.Client.Views;
using Avalonia.Platform;
using Avalonia.Threading;

namespace EleCho.JupiterVpn.Client;

public partial class App : Application,
    IRecipient<SelectProtocolDialogMessage>,
    IRecipient<CreateProfileDialogMessage>,
    IRecipient<EditProfileDialogMessage>,
    IRecipient<EditSplitDnsRuleMessage>,
    IRecipient<ConfirmDialogMessage>,
    IRecipient<OpenFileDialogMessage>,
    IRecipient<SaveFileDialogMessage>,
    IRecipient<CopyTextToClipboardMessage>,
    IRecipient<EditWireGuardRawConfigMessage>,
    IRecipient<ShowMainWindowMessage>,
    IRecipient<ExitApplicationMessage>
{
    private MainWindow? _mainWindow;
    private MainViewModel? _viewModel;
    private ILogger<App>? _logger;
    private TrayIcon? _trayIcon;
    private IServiceScopeFactory? _scopeFactory;
    private SingleInstanceCoordinator? _singleInstanceCoordinator;
    private Task<bool>? _initializationTask;
    private Task? _startupConnectionsTask;
    private volatile bool _isExiting;

    public override void Initialize()
    {
        // 托盘菜单等没有父窗口的独立弹出窗口也要有动画作用域, 否则 Material 菜单项会抛异常导致闪退
        Controls.AnimationScopes.EnsureForAllTopLevels();
        AvaloniaXamlLoader.Load(this);
        M3Palette.Attach(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var isAutoStart = HasArg(desktop.Args, "--autostart");
            var isService = HasArg(desktop.Args, "--service");

            // 从 DI 容器获取服务
            var services = Program.AppHost?.Services;
            if (services is not null)
            {
                _logger = services.GetService<ILogger<App>>();
                Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
                _scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
                // 主题跟随设置; 设置加载完成后它会再应用一次
                services.GetRequiredService<ThemeService>().Apply();
                _viewModel = services.GetRequiredService<MainViewModel>();
                _mainWindow = new MainWindow { DataContext = _viewModel };
                _singleInstanceCoordinator = services.GetRequiredService<SingleInstanceCoordinator>();
                _singleInstanceCoordinator.ActivationRequested += OnSingleInstanceActivationRequested;
                _singleInstanceCoordinator.StartListening();

                // For autostart/service mode: never show a window during boot.
                // We'll keep the window instance for later (tray click), but avoid assigning it as MainWindow
                // so Avalonia won't auto-show it.
                if (isAutoStart || isService)
                {
                    _mainWindow.ShowInTaskbar = false;
                    _mainWindow.Hide();
                }

                // 注册消息处理
                WeakReferenceMessenger.Default.RegisterAll(this);

                // 创建托盘图标
                if (!isService)
                    CreateTrayIcon();

                _mainWindow.Closing += MainWindow_OnClosing;
                if (!isAutoStart && !isService)
                {
                    desktop.MainWindow = _mainWindow;
                }
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                desktop.ShutdownRequested += (_, _) =>
                    _logger?.LogInformation("平台请求关闭应用");
                desktop.Exit += (_, eventArgs) =>
                    _logger?.LogInformation("Avalonia lifetime 正在退出，ExitCode={ExitCode}", eventArgs.ApplicationExitCode);

                // 初始化
                _initializationTask = InitializeViewModelAsync(_viewModel);
                _startupConnectionsTask = ConnectOnStartupAsync(_viewModel, _initializationTask);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void CreateTrayIcon()
    {
        _logger?.LogDebug("创建托盘图标...");

        // 创建托盘菜单
        var trayMenu = new NativeMenu();

        var showItem = new NativeMenuItem("显示主窗口");
        showItem.Click += (_, _) => ShowMainWindow();
        trayMenu.Add(showItem);

        trayMenu.Add(new NativeMenuItemSeparator());

        var connectItem = new NativeMenuItem("连接");
        connectItem.Click += (_, _) =>
        {
            if (!_isExiting && _viewModel?.ConnectCommand.CanExecute(null) == true)
                _ = _viewModel.ConnectCommand.ExecuteAsync(null);
        };
        trayMenu.Add(connectItem);

        var disconnectItem = new NativeMenuItem("断开");
        disconnectItem.Click += (_, _) =>
        {
            if (_viewModel?.DisconnectCommand.CanExecute(null) == true)
                _ = _viewModel.DisconnectCommand.ExecuteAsync(null);
        };
        trayMenu.Add(disconnectItem);

        trayMenu.Add(new NativeMenuItemSeparator());

        var exitItem = new NativeMenuItem("退出");
        exitItem.Click += (_, _) => ExitApplication();
        trayMenu.Add(exitItem);

        // 创建托盘图标
        _trayIcon = new TrayIcon
        {
            ToolTipText = "JupiterVPN",
            Menu = trayMenu,
            IsVisible = true
        };

        // 加载图标
        try
        {
            using var iconStream = AssetLoader.Open(new Uri($"avares://{typeof(App).Assembly.GetName().Name}/Assets/logo.ico"));
            _trayIcon.Icon = new WindowIcon(iconStream);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "加载托盘图标失败");
        }

        // 点击托盘图标显示窗口
        _trayIcon.Clicked += (_, _) =>
        {
            _logger?.LogDebug("托盘图标被点击");
            ShowMainWindow();
        };

        TrayIcon.SetIcons(this, new TrayIcons { _trayIcon });
        _logger?.LogInformation("托盘图标已注册，原生菜单可用={NativeMenuAvailable}", _trayIcon.NativeMenuExporter is not null);
    }

    private async Task<bool> InitializeViewModelAsync(MainViewModel viewModel)
    {
        try
        {
            await viewModel.InitializeAsync();
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "初始化失败");
            return false;
        }
    }

    private async Task ConnectOnStartupAsync(MainViewModel viewModel, Task<bool> initialization)
    {
        try
        {
            if (await initialization)
                await viewModel.ConnectOnStartupAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "启动时自动连接失败");
        }
    }

    private void MainWindow_OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // 正在退出时不阻止关闭
        if (_isExiting) return;

        // 总是阻止关闭，改为隐藏到托盘
        // 这样可以防止 "Cannot re-show a closed window" 错误
        e.Cancel = true;
        _mainWindow?.Hide();
        if (_mainWindow is not null)
            _mainWindow.ShowInTaskbar = false;
    }

    #region Messenger 消息处理

    public void Receive(SelectProtocolDialogMessage message)
    {
        // 回复一个 Task，让调用方等待
        message.Reply(ShowSelectProtocolDialogAsync());
    }

    private async Task<VpnProtocolType?> ShowSelectProtocolDialogAsync()
    {
        // 切换到 UI 线程
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null || _scopeFactory is null) return null;

        using var scope = _scopeFactory.CreateScope();
        var vm = scope.ServiceProvider.GetRequiredService<SelectProtocolDialogViewModel>();
        await ShowDialogAsync(new SelectProtocolDialog(vm), 460, close => vm.CloseAction = close, vm.CancelCommand.Execute);
        return vm.DialogResult == true ? vm.SelectedProtocol : null;
    }

    public void Receive(CreateProfileDialogMessage message)
    {
        message.Reply(ShowCreateProfileDialogAsync(message.ProtocolType));
    }

    private async Task<VpnProfile?> ShowCreateProfileDialogAsync(VpnProtocolType protocolType)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null || _scopeFactory is null) return null;

        VpnProfile? result = null;
        using var scope = _scopeFactory.CreateScope();
        switch (protocolType)
        {
            case VpnProtocolType.SSLVPN:
                var sslVm = scope.ServiceProvider.GetRequiredService<SslVpnProfileDialogViewModel>();
                await ShowDialogAsync(new SslVpnProfileDialog(sslVm), ProfileDialogWidth, close => sslVm.CloseAction = close, sslVm.CancelCommand.Execute);
                result = sslVm.DialogResult == true ? sslVm.ToProfile() : null;
                break;

            case VpnProtocolType.WireGuard:
                var wgVm = scope.ServiceProvider.GetRequiredService<WireGuardProfileDialogViewModel>();
                await ShowDialogAsync(new WireGuardProfileDialog(wgVm), ProfileDialogWidth, close => wgVm.CloseAction = close, wgVm.CancelCommand.Execute);
                result = wgVm.DialogResult == true ? wgVm.ToProfile() : null;
                break;

            case VpnProtocolType.Tailscale:
                var tsVm = scope.ServiceProvider.GetRequiredService<TailscaleProfileDialogViewModel>();
                await ShowDialogAsync(new TailscaleProfileDialog(tsVm), ProfileDialogWidth, close => tsVm.CloseAction = close, tsVm.CancelCommand.Execute);
                result = tsVm.DialogResult == true ? tsVm.ToProfile() : null;
                break;
        }

        return result;
    }

    public void Receive(EditProfileDialogMessage message)
    {
        message.Reply(ShowEditProfileDialogAsync(message.Profile));
    }

    private async Task<bool> ShowEditProfileDialogAsync(VpnProfile profile)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null || _scopeFactory is null) return false;

        var success = false;
        using var scope = _scopeFactory.CreateScope();
        switch (profile)
        {
            case SslVpnProfile ssl:
            var sslVm = ActivatorUtilities.CreateInstance<SslVpnProfileDialogViewModel>(scope.ServiceProvider, ssl);
                await ShowDialogAsync(new SslVpnProfileDialog(sslVm), ProfileDialogWidth, close => sslVm.CloseAction = close, sslVm.CancelCommand.Execute);
                if (sslVm.DialogResult == true)
                {
                    ssl.CopyFrom(sslVm.ToProfile());
                    success = true;
                }
                break;

            case WireGuardProfile wg:
                var wgVm = ActivatorUtilities.CreateInstance<WireGuardProfileDialogViewModel>(scope.ServiceProvider, wg);
                await ShowDialogAsync(new WireGuardProfileDialog(wgVm), ProfileDialogWidth, close => wgVm.CloseAction = close, wgVm.CancelCommand.Execute);
                if (wgVm.DialogResult == true)
                {
                    wg.CopyFrom(wgVm.ToProfile());
                    success = true;
                }
                break;

            case TailscaleProfile ts:
                var tsVm = ActivatorUtilities.CreateInstance<TailscaleProfileDialogViewModel>(scope.ServiceProvider, ts);
                await ShowDialogAsync(new TailscaleProfileDialog(tsVm), ProfileDialogWidth, close => tsVm.CloseAction = close, tsVm.CancelCommand.Execute);
                if (tsVm.DialogResult == true)
                {
                    ts.CopyFrom(tsVm.ToProfile());
                    success = true;
                }
                break;
        }

        return success;
    }

    public void Receive(EditSplitDnsRuleMessage message)
    {
        message.Reply(ShowSplitDnsRuleDialogAsync(message.Rule));
    }

    private async Task<SplitDnsSystemState?> ShowSplitDnsRuleDialogAsync(SplitDnsRule? rule)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { });
        EnsureMainWindowVisible();
        if (_mainWindow is null || _scopeFactory is null) return null;

        using var scope = _scopeFactory.CreateScope();
        var vm = new SplitDnsRuleDialogViewModel(scope.ServiceProvider.GetRequiredService<WindowsSplitDnsService>(), rule);
        // 正在写入系统规则时不能关闭
        await ShowDialogAsync(new SplitDnsRuleDialog(vm), 560, close => vm.CloseAction = close, () =>
        {
            if (vm.CancelCommand.CanExecute(null))
                vm.CancelCommand.Execute(null);
        }, canDismiss: () => !vm.IsBusy || vm.Result is not null);
        return vm.Result;
    }

    public void Receive(ConfirmDialogMessage message)
    {
        message.Reply(ShowConfirmDialogAsync(message.Message, message.Title));
    }

    private async Task<bool> ShowConfirmDialogAsync(string messageText, string title = "确认")
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null) return false;

        return await _mainWindow.ConfirmAsync(title, messageText);
    }

    public void Receive(OpenFileDialogMessage message)
    {
        message.Reply(ShowOpenFileDialogAsync(message.Title));
    }

    public void Receive(SaveFileDialogMessage message)
    {
        message.Reply(ShowSaveFileDialogAsync(message.Title, message.SuggestedFileName));
    }

    private async Task<string?> ShowSaveFileDialogAsync(string title, string suggestedFileName)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null) return null;

        var file = await _mainWindow.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = ".txt",
            ShowOverwritePrompt = true,
            FileTypeChoices =
            [
                new FilePickerFileType("文本") { Patterns = ["*.txt"] },
                new FilePickerFileType("所有文件") { Patterns = ["*"] }
            ]
        });

        return file?.Path.LocalPath;
    }

    public void Receive(CopyTextToClipboardMessage message)
    {
        message.Reply(CopyToClipboardAsync(message.Text));
    }

    private async Task<bool> CopyToClipboardAsync(string text)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null) return false;

        try
        {
            var clipboard = _mainWindow.Clipboard;
            if (clipboard is null) return false;
            await clipboard.SetTextAsync(text ?? string.Empty);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> ShowOpenFileDialogAsync(string title)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null) return null;

        var files = await _mainWindow.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("WireGuard 配置文件") { Patterns = ["*.conf"] },
                new FilePickerFileType("所有文件") { Patterns = ["*"] }
            ]
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    public void Receive(EditWireGuardRawConfigMessage message)
    {
        message.Reply(ShowEditWireGuardRawConfigAsync(message.Profile));
    }

    private async Task<bool> ShowEditWireGuardRawConfigAsync(WireGuardProfile profile)
    {
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

        EnsureMainWindowVisible();
        if (_mainWindow is null || _scopeFactory is null) return false;

        using var scope = _scopeFactory.CreateScope();
        var vm = ActivatorUtilities.CreateInstance<WireGuardRawConfigDialogViewModel>(scope.ServiceProvider, profile);
        await ShowDialogAsync(new WireGuardRawConfigDialog(vm), 720, close => vm.CloseAction = close, vm.CancelCommand.Execute);
        return vm.DialogResult == true;
    }

    public void Receive(ShowMainWindowMessage message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(ShowMainWindow);
    }

    public void Receive(ExitApplicationMessage message)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(ExitApplication);
    }

    #endregion

    private const double ProfileDialogWidth = 600;

    /// <summary>
    /// 在主窗口里显示对话框并等它关闭. <paramref name="bindClose"/> 把关闭动作交给对话框的 ViewModel,
    /// <paramref name="cancel"/> 在按 Esc 时调用 (相当于点了取消)
    /// </summary>
    private async Task ShowDialogAsync(Control content, double width, Action<Action> bindClose, Action<object?> cancel, Func<bool>? canDismiss = null)
    {
        if (_mainWindow is null)
            return;

        var handle = _mainWindow.OpenDialog(content, width, canDismiss, () => cancel(null));
        bindClose(handle.Close);
        await handle.Completion;
    }

    private Task ShowDialogAsync(Control content, double width, Action<Action> bindClose, Action cancel, Func<bool>? canDismiss = null)
        => ShowDialogAsync(content, width, bindClose, _ => cancel(), canDismiss);

    private void EnsureMainWindowVisible()
    {
        if (_mainWindow is null) return;

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.ShowInTaskbar = true;
            _mainWindow.Show();
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;

        try
        {
            _logger?.LogDebug("显示主窗口");
            _mainWindow.ShowInTaskbar = true;
            _mainWindow.Show();
            _mainWindow.WindowState = WindowState.Normal;
            _mainWindow.Activate();
        }
        catch (InvalidOperationException ex)
        {
            _logger?.LogWarning(ex, "无法显示主窗口，可能已被关闭");
            // 窗口已被关闭，需要重新创建
            RecreateMainWindow();
        }
    }

    private void RecreateMainWindow()
    {
        if (_viewModel is null) return;

        _logger?.LogInformation("重新创建主窗口");
        _mainWindow = new MainWindow { DataContext = _viewModel };
        _mainWindow.Closing += MainWindow_OnClosing;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = _mainWindow;
        }

        _mainWindow.Show();
        _mainWindow.Activate();
    }

    private void OnSingleInstanceActivationRequested(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(ShowMainWindow);
    }

    private async void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;

        _logger?.LogInformation("退出应用程序");

        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            _isExiting = false;
            return;
        }

        _viewModel?.BeginShutdown();

        if (_viewModel is not null)
        {
            try
            {
                if (_initializationTask is not null)
                    await _initializationTask;

                _logger?.LogInformation("正在断开所有 VPN 连接并保存设置...");
                await _viewModel.ShutdownAsync();
                if (_startupConnectionsTask is not null)
                    await _startupConnectionsTask;
                _logger?.LogInformation("所有 VPN 连接已断开");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "退出时保存设置或断开 VPN 连接失败");

                // 不能静默取消退出，否则用户无法关闭程序；让用户决定是否强制退出。
                bool forceExit;
                try
                {
                    forceExit = await ShowConfirmDialogAsync(
                        $"断开 VPN 连接时出错：{ex.Message}\n部分路由/DNS 配置可能未恢复。\n\n仍要退出程序吗？");
                }
                catch (Exception dialogEx)
                {
                    _logger?.LogWarning(dialogEx, "显示退出确认对话框失败");
                    forceExit = false;
                }

                if (!forceExit)
                {
                    _viewModel.CancelShutdown();
                    _isExiting = false;
                    return;
                }

                _logger?.LogWarning("用户选择在断开失败后强制退出");
            }
        }

        try
        {
            if (_singleInstanceCoordinator is not null)
                await _singleInstanceCoordinator.StopListeningAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "停止单实例监听时发生错误");
        }
        WeakReferenceMessenger.Default.UnregisterAll(this);

        if (_singleInstanceCoordinator is not null)
            _singleInstanceCoordinator.ActivationRequested -= OnSingleInstanceActivationRequested;

        try
        {
            _mainWindow?.Hide();
        }
        catch
        {
        }

        try
        {
            TrayIcon.SetIcons(this, null);
            _trayIcon?.Dispose();
            _trayIcon = null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "销毁托盘图标时发生错误");
        }

        desktop.Shutdown();
    }

    private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs eventArgs)
    {
        try
        {
            _logger?.LogCritical(eventArgs.Exception, "Avalonia UI 线程出现未处理异常");
        }
        catch
        {
        }

        // 命令（AsyncRelayCommand）中的异常会经 async void 抛回 UI 线程；
        // 不标记 Handled 会直接终止进程，可能把路由/DNS 清理打断在一半。
        eventArgs.Handled = true;
    }

    private static bool HasArg(string[]? args, string value)
    {
        return args?.Any(arg => arg.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? false;
    }
}
