using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ComposeAnimation;
using EleCho.JupiterVpn.Client.Controls;
using EleCho.JupiterVpn.Client.Services.Theme;
using Material3Expressive.Foundation.Tokens;
using EleCho.JupiterVpn.Client.ViewModels;
using EleCho.JupiterVpn.Client.Views.Tabs;
using Material3Expressive.Components;
using Material3Expressive.Foundation.Overlays;
using MaterialSymbols;
using MaterialSymbols.Avalonia;
using MaterialSymbol = Material3Expressive.Foundation.Rendering.MaterialSymbol;

namespace EleCho.JupiterVpn.Client.Views;

public partial class MainWindow : Window
{
    // M3 的 fade through: 新页面淡入, 同时从 0.94 放大到 1, 用 emphasized decelerate 曲线
    private static readonly SplineEasing EmphasizedDecelerate = new(0.05, 0.7, 0.1, 1);

    private readonly List<(TabPageViewModel Page, NavigationRailItem Item, MaterialSymbol Icon, Control View)> _pages = [];
    private MainViewModel? _viewModel;

    public MainWindow()
    {
        AnimationScope.Initialize(this);
        InitializeComponent();
        MenuShapes.Apply(NewMenu);

        // 根面板用来接住焦点, 本身没有焦点样式
        Root.Focusable = true;
        Root.FocusAdorner = null;
        Root.IsTabStop = false;
        AddHandler(PointerPressedEvent, Window_PointerPressedTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);

        M3Palette.Changed += OnPaletteChanged;
        Closed += (_, _) => M3Palette.Changed -= OnPaletteChanged;
    }

    /// <summary>主题色变了: 让用共享画刷着色的图标重绘 (包括隐藏的页面和覆盖层里的对话框)</summary>
    private void OnPaletteChanged(object? sender, EventArgs e)
    {
        foreach (var symbol in this.GetVisualDescendants().OfType<MaterialSymbols.Avalonia.MaterialSymbol>())
            symbol.InvalidateVisual();
        foreach (var page in Pages.Children)
            foreach (var symbol in page.GetVisualDescendants().OfType<MaterialSymbols.Avalonia.MaterialSymbol>())
                symbol.InvalidateVisual();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is MainViewModel viewModel && !ReferenceEquals(viewModel, _viewModel))
            BuildPages(viewModel);
    }

    // ---------- 页面与导航轨 ----------

    private void BuildPages(MainViewModel viewModel)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = viewModel;
        _pages.Clear();
        Rail.Items.Clear();
        Pages.Children.Clear();

        foreach (var page in viewModel.Tabs)
        {
            var (label, icon, view) = Describe(viewModel, page);
            var symbol = new MaterialSymbol { Symbol = icon, Width = 24, Height = 24 };
            var item = new NavigationRailItem { Label = label, Icon = symbol };
            item.Click += (_, _) => viewModel.SelectedTab = page;
            Rail.Items.Add(item);

            view.IsVisible = false;
            Pages.Children.Add(view);
            _pages.Add((page, item, symbol, view));
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncSelection(animate: false);
    }

    private static (string Label, MaterialSymbolCodepoint Icon, Control View) Describe(MainViewModel main, TabPageViewModel page) => page switch
    {
        StatusTabPageViewModel => ("连接", MaterialSymbolCodepoint.VpnLock, new ConnectionsPage { DataContext = main }),
        SplitDnsTabPageViewModel => ("DNS", MaterialSymbolCodepoint.Dns, new SplitDnsTabView { DataContext = page }),
        LogTabPageViewModel => ("日志", MaterialSymbolCodepoint.ReceiptLong, new LogTabView { DataContext = page }),
        DiagnosticsTabPageViewModel => ("诊断", MaterialSymbolCodepoint.Stethoscope, new DiagnosticsTabView { DataContext = page }),
        SettingsTabPageViewModel => ("设置", MaterialSymbolCodepoint.Settings, new SettingsTabView { DataContext = page }),
        _ => (page.Title, MaterialSymbolCodepoint.Circle, new ContentControl { Content = page }),
    };

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTab))
            SyncSelection(animate: true);
    }

    private void SyncSelection(bool animate)
    {
        var selected = _viewModel?.SelectedTab;
        foreach (var (page, item, icon, view) in _pages)
        {
            var isSelected = ReferenceEquals(page, selected);
            item.IsSelected = isSelected;
            icon.Fill = isSelected ? 1 : 0;

            if (view.IsVisible == isSelected)
                continue;

            view.IsVisible = isSelected;
            if (isSelected && animate)
                PlayPageEnter(view);
        }
    }

    /// <summary>新页面的进入动画. 用合成器在渲染线程上跑, 页面第一次显示时 UI 线程忙着建界面也不会卡</summary>
    private void PlayPageEnter(Control page)
    {
        if (ElementComposition.GetElementVisual(page) is not { } visual)
            return;

        var size = Pages.Bounds.Size;
        visual.CenterPoint = new Vector3D(size.Width / 2, size.Height / 2, 0);
        var compositor = visual.Compositor;

        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Target = "Opacity";
        fade.InsertKeyFrame(0f, 0f);
        fade.InsertKeyFrame(1f, 1f, new CubicEaseOut());
        fade.Duration = TimeSpan.FromMilliseconds(220);

        var scale = compositor.CreateVector3DKeyFrameAnimation();
        scale.Target = "Scale";
        scale.InsertKeyFrame(0f, new Vector3D(0.94, 0.94, 1));
        scale.InsertKeyFrame(1f, new Vector3D(1, 1, 1), EmphasizedDecelerate);
        scale.Duration = TimeSpan.FromMilliseconds(380);

        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Scale", scale);
    }

    /// <summary>
    /// 输入框有焦点时点了它外面, 输入框就失去焦点. 列表项等不抢焦点的地方被点了焦点会一直留在输入框里
    /// </summary>
    private void Window_PointerPressedTunnel(object? sender, PointerPressedEventArgs e)
    {
        if (FocusManager?.GetFocusedElement() is not TextBox focused)
            return;

        if (e.Source is Visual source && (ReferenceEquals(source, focused) || focused.IsVisualAncestorOf(source)))
            return;

        // 对话框画在覆盖层上, 不在这棵树里; 只处理主界面里的点击
        if (e.Source is Visual inside && !Root.IsVisualAncestorOf(inside))
            return;

        Root.Focus(NavigationMethod.Pointer);
    }

    // ---------- 新建菜单 ----------

    public void OpenNewMenu(Control anchor)
    {
        NewMenu.PlacementTarget = anchor;
        NewMenu.IsOpen = true;
    }

    private void NewMenu_DismissRequested(object? sender, DismissRequestedEventArgs e) => NewMenu.IsOpen = false;

    private void NewSslVpn_Click(object? sender, RoutedEventArgs e)
    {
        NewMenu.IsOpen = false;
        _viewModel?.NewSslVpnProfileCommand.Execute(null);
    }

    private void NewWireGuard_Click(object? sender, RoutedEventArgs e)
    {
        NewMenu.IsOpen = false;
        _viewModel?.NewWireGuardProfileCommand.Execute(null);
    }

    private void NewTailscale_Click(object? sender, RoutedEventArgs e)
    {
        NewMenu.IsOpen = false;
        _viewModel?.NewTailscaleProfileCommand.Execute(null);
    }

    private void ImportWireGuard_Click(object? sender, RoutedEventArgs e)
    {
        NewMenu.IsOpen = false;
        _viewModel?.ImportWireGuardConfigCommand.Execute(null);
    }

    // ---------- 窗口内对话框 ----------

    public void ShowSnackbar(string message) => _ = Snackbars.State.ShowSnackbarAsync(message);

    /// <summary>
    /// 在窗口内的 Material 对话框里显示视图. 对话框有遮罩和进出动画, Esc 请求关闭;
    /// 返回的句柄用来关闭它和等待它结束
    /// </summary>
    /// <param name="canDismiss">按 Esc 时询问能否关闭, 返回 false 时忽略</param>
    /// <param name="onDismiss">按 Esc 关闭时调用 (相当于点了取消)</param>
    public DialogHandle OpenDialog(Control content, double width, Func<bool>? canDismiss = null, Action? onDismiss = null)
    {
        var surface = new Border
        {
            Child = content,
            Classes = { "dialog-surface" },
            MaxHeight = Math.Max(320, Bounds.Height - 64),
        };
        // 输入框的辅助文字按对话框里的实际宽度换行
        var tokens = new MaterialResource();
        tokens.Children.Add(new FullWidthTextFieldTokenSource());
        surface.Resources.MergedDictionaries.Add(tokens);
        var dialog = new Dialog
        {
            Content = surface,
            Width = width,
            UsePlatformDefaultWidth = false,
            DismissOnPointerOutside = false,
        };
        // 窗口变化时对话框高度跟着限制
        var sizeSubscription = this.GetObservable(BoundsProperty).Subscribe(new BoundsObserver(bounds =>
            surface.MaxHeight = Math.Max(320, bounds.Height - 64)));

        var handle = new DialogHandle(dialog);
        dialog.DismissRequested += (_, _) =>
        {
            if (canDismiss?.Invoke() == false)
                return;

            if (onDismiss is not null)
                onDismiss();
            else
                dialog.IsOpen = false;
        };
        dialog.PropertyChanged += (_, e) =>
        {
            // 退出动画期间 IsPresented 保持 true; 关闭后它变回 false 时对话框才算结束
            if (e.Property == Dialog.IsPresentedProperty && !dialog.IsPresented && !dialog.IsOpen)
            {
                sizeSubscription.Dispose();
                handle.Complete();
                // 让弹出层先完成分离, 再把对话框移出可视树
                Dispatcher.UIThread.Post(() => Root.Children.Remove(dialog), DispatcherPriority.Background);
            }
        };

        Root.Children.Add(dialog);
        dialog.IsOpen = true;
        return handle;
    }

    /// <summary>确认对话框; 确认返回 true</summary>
    public async Task<bool> ConfirmAsync(string? title, string message, string confirmText = "确定", string? dismissText = "取消")
    {
        var confirmed = false;
        var confirm = new Button { Content = confirmText, Theme = FindTheme("MaterialTextButtonTheme") };
        var dismiss = dismissText is null ? null : new Button { Content = dismissText, Theme = FindTheme("MaterialTextButtonTheme") };
        var dialog = new AlertDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxHeight = 420 },
            ConfirmButton = confirm,
            DismissButton = dismiss,
        };

        var completion = new TaskCompletionSource();
        confirm.Click += (_, _) =>
        {
            confirmed = true;
            dialog.IsOpen = false;
        };
        if (dismiss is not null)
            dismiss.Click += (_, _) => dialog.IsOpen = false;
        dialog.DismissRequested += (_, _) => dialog.IsOpen = false;
        dialog.PropertyChanged += (_, e) =>
        {
            if (e.Property == Dialog.IsPresentedProperty && !dialog.IsPresented && !dialog.IsOpen)
            {
                completion.TrySetResult();
                Dispatcher.UIThread.Post(() => Root.Children.Remove(dialog), DispatcherPriority.Background);
            }
        };

        Root.Children.Add(dialog);
        dialog.IsOpen = true;
        await completion.Task;
        return confirmed;
    }

    private static Avalonia.Styling.ControlTheme? FindTheme(string key)
        => Application.Current?.TryFindResource(key, out var theme) == true ? theme as Avalonia.Styling.ControlTheme : null;

    private sealed class BoundsObserver(Action<Rect> onNext) : IObserver<Rect>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(Rect value) => onNext(value);
    }
}

/// <summary>窗口内对话框的句柄</summary>
public sealed class DialogHandle
{
    private readonly Dialog _dialog;
    private readonly TaskCompletionSource _completion = new();

    internal DialogHandle(Dialog dialog) => _dialog = dialog;

    /// <summary>对话框关闭并且退出动画结束后完成</summary>
    public Task Completion => _completion.Task;

    public void Close()
    {
        if (Dispatcher.UIThread.CheckAccess())
            _dialog.IsOpen = false;
        else
            Dispatcher.UIThread.Post(() => _dialog.IsOpen = false);
    }

    internal void Complete() => _completion.TrySetResult();
}
