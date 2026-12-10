using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace EleCho.JupiterVpn.Client.Controls;

/// <summary>
/// 用于设了 <c>ExtendClientAreaToDecorationsHint</c> 的窗口的标题栏按钮. 只设装饰角色不会
/// 触发对应操作, 所以每个按钮还要自己处理点击
/// </summary>
public partial class CaptionButtons : UserControl
{
    private static readonly Geometry MaximizeGeometry = Geometry.Parse("M0.5,0.5 H9.5 V9.5 H0.5 Z");
    private static readonly Geometry RestoreGeometry = Geometry.Parse("M2.5,0.5 H9.5 V7.5 M0.5,2.5 H7.5 V9.5 H0.5 Z");

    public static readonly StyledProperty<bool> CanMinimizeProperty =
        AvaloniaProperty.Register<CaptionButtons, bool>(nameof(CanMinimize), true);

    public static readonly StyledProperty<bool> CanMaximizeProperty =
        AvaloniaProperty.Register<CaptionButtons, bool>(nameof(CanMaximize), true);

    private Window? _window;
    private IDisposable? _stateSubscription;

    public CaptionButtons()
    {
        InitializeComponent();

        // macOS 窗口左上角有系统自带的红绿灯按钮, 不再画这一组
        if (OperatingSystem.IsMacOS())
            IsVisible = false;
    }

    public bool CanMinimize
    {
        get => GetValue(CanMinimizeProperty);
        set => SetValue(CanMinimizeProperty, value);
    }

    public bool CanMaximize
    {
        get => GetValue(CanMaximizeProperty);
        set => SetValue(CanMaximizeProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CanMinimizeProperty)
            MinimizeButton.IsVisible = CanMinimize;
        else if (change.Property == CanMaximizeProperty)
            MaximizeButton.IsVisible = CanMaximize;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        _stateSubscription = _window?.GetObservable(Window.WindowStateProperty).Subscribe(new StateObserver(this));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _stateSubscription?.Dispose();
        _stateSubscription = null;
        _window = null;
    }

    private void UpdateMaximizeGlyph()
    {
        var maximized = _window?.WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = maximized ? RestoreGeometry : MaximizeGeometry;
        ToolTip.SetTip(MaximizeButton, maximized ? "还原" : "最大化");
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e)
    {
        if (_window is not null)
            _window.WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object? sender, RoutedEventArgs e)
    {
        if (_window is not null)
            _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        _window?.Close();
    }

    private sealed class StateObserver(CaptionButtons owner) : IObserver<WindowState>
    {
        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(WindowState value) => owner.UpdateMaximizeGlyph();
    }
}
