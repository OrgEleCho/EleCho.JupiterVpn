using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using EleCho.JupiterVpn.Client.Models;
using MaterialShapes;
using MaterialShapes.Controls;
using MaterialSymbols;
using MaterialSymbol = Material3Expressive.Foundation.Rendering.MaterialSymbol;

namespace EleCho.JupiterVpn.Client.Controls;

/// <summary>
/// 连接状态的主视觉: 一个 M3E 曲边形状, 中间放状态图标.
/// 状态变化时形状平滑变形 (morph) 并换色, 同时轻轻弹一下; 连接中或断开中时形状持续旋转,
/// 结束后减速停下; 已连接时背后有一圈淡淡的光晕
/// </summary>
public sealed class ConnectionGlyph : Panel
{
    public static readonly StyledProperty<VpnConnectionState> StateProperty =
        AvaloniaProperty.Register<ConnectionGlyph, VpnConnectionState>(nameof(State));

    private static readonly SplineEasing Emphasized = new(0.2, 0, 0, 1);
    private static readonly SplineEasing EmphasizedDecelerate = new(0.05, 0.7, 0.1, 1);
    /// <summary>带一点回弹的曲线, 用在弹出的缩放上</summary>
    private static readonly SplineEasing Overshoot = new(0.34, 1.45, 0.64, 1);

    private readonly Border _halo;
    private readonly MorphShapeView _shape;
    private readonly MaterialSymbol _icon;
    private readonly RotateTransform _rotation = new();
    private readonly ScaleTransform _scale = new();
    private readonly ScaleTransform _haloScale = new(0.6, 0.6);

    private RoundedPolygon _currentPolygon;
    private CancellationTokenSource? _morphCts;
    private CancellationTokenSource? _spinCts;
    private CancellationTokenSource? _popCts;
    private CancellationTokenSource? _haloPopCts;
    private bool _spinning;

    public ConnectionGlyph()
    {
        _currentPolygon = PolygonFor(VpnConnectionState.Disconnected);

        _halo = new Border
        {
            CornerRadius = new CornerRadius(9999),
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = _haloScale,
            Transitions =
            [
                new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(500), Easing = EmphasizedDecelerate },
            ],
        };

        _shape = new MorphShapeView
        {
            From = _currentPolygon,
            To = _currentPolygon,
            Progress = 1,
            Stretch = Stretch.Uniform,
            Center = true,
            RenderTransform = new TransformGroup { Children = { _scale, _rotation } },
            Transitions =
            [
                new BrushTransition { Property = MorphShapeView.FillProperty, Duration = TimeSpan.FromMilliseconds(450), Easing = Emphasized },
            ],
        };

        _icon = new MaterialSymbol
        {
            Fill = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Transitions =
            [
                new BrushTransition { Property = MaterialSymbol.ForegroundProperty, Duration = TimeSpan.FromMilliseconds(450), Easing = Emphasized },
            ],
        };

        Children.Add(_halo);
        Children.Add(_shape);
        Children.Add(_icon);
        IsHitTestVisible = false;
    }

    public VpnConnectionState State
    {
        get => GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyState(animate: false);
        ActualThemeVariantChanged += OnThemeChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ActualThemeVariantChanged -= OnThemeChanged;
        _morphCts?.Cancel();
        _popCts?.Cancel();
        _haloPopCts?.Cancel();
        StopSpin(animate: false);
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyColors();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StateProperty && IsAttachedToVisualTree())
            ApplyState(animate: true);
        else if (change.Property == BoundsProperty)
            UpdateSizes();
    }

    private bool IsAttachedToVisualTree() => TopLevel.GetTopLevel(this) is not null;

    private void UpdateSizes()
    {
        var size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0)
            return;

        // 图标约占形状的 40%; 光晕比形状大一圈
        _icon.Width = _icon.Height = Math.Round(size * 0.4);
        _halo.Margin = new Thickness(-size * 0.16);
    }

    private void ApplyState(bool animate)
    {
        var state = State;
        ApplyColors();
        _icon.Symbol = SymbolFor(state);

        var target = PolygonFor(state);
        if (!ReferenceEquals(target, _currentPolygon))
        {
            if (animate)
                Morph(target);
            else
            {
                _shape.From = target;
                _shape.To = target;
                _shape.Progress = 1;
            }
            _currentPolygon = target;
        }

        var connected = state == VpnConnectionState.Connected;
        _halo.Opacity = connected ? 0.12 : 0;
        if (animate && connected)
            Pop(_haloScale, 0.6, 1, 700);
        else if (!animate)
            _haloScale.ScaleX = _haloScale.ScaleY = connected ? 1 : 0.6;

        if (state is VpnConnectionState.Connecting or VpnConnectionState.Disconnecting)
            StartSpin();
        else
            StopSpin(animate);

        if (animate)
            Pop(_scale, 0.86, 1, 520);
    }

    private void ApplyColors()
    {
        // 已连接时主卡片换成 PrimaryContainer; 深色模式下 Primary 和它太接近, 改用反差更大的 OnPrimaryContainer
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var (container, content) = State switch
        {
            VpnConnectionState.Connected when dark => ("M3.OnPrimaryContainer", "M3.PrimaryContainer"),
            VpnConnectionState.Connected => ("M3.Primary", "M3.OnPrimary"),
            VpnConnectionState.Connecting or VpnConnectionState.Disconnecting => ("M3.TertiaryContainer", "M3.OnTertiaryContainer"),
            VpnConnectionState.Error => ("M3.ErrorContainer", "M3.OnErrorContainer"),
            _ => ("M3.SurfaceContainerHighest", "M3.OnSurfaceVariant"),
        };

        _shape.Fill = Brush(container);
        _icon.Foreground = Brush(content);
        // 光晕和形状同色, 靠透明度变淡
        _halo.Background = Brush(container);
    }

    private static IBrush? Brush(string key)
        => Application.Current?.TryGetResource(key, null, out var value) == true ? value as IBrush : null;

    /// <summary>
    /// 按帧推进的补间动画. Avalonia 的关键帧动画不能直接作用在 Transform 上, 这里用渲染帧回调自己算,
    /// 每帧把缓动后的进度 (0..1) 交给 <paramref name="apply"/>
    /// </summary>
    private async Task TweenAsync(TimeSpan duration, IEasing easing, Action<double> apply, CancellationToken ct)
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
        {
            apply(1);
            return;
        }

        var clock = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            var t = Math.Min(1, clock.Elapsed / duration);
            apply(easing.Ease(t));
            if (t >= 1)
                return;
            await NextFrame(top);
        }
    }

    private static Task NextFrame(TopLevel top)
    {
        var tcs = new TaskCompletionSource();
        top.RequestAnimationFrame(_ => tcs.TrySetResult());
        return tcs.Task;
    }

    private async void Morph(RoundedPolygon target)
    {
        _morphCts?.Cancel();
        var cts = _morphCts = new CancellationTokenSource();

        // 上一次变形还没完成时从它的目标形状开始, 视觉上只有一点跳变
        _shape.From = _currentPolygon;
        _shape.To = target;
        _shape.Progress = 0;
        await TweenAsync(TimeSpan.FromMilliseconds(600), Emphasized, p => _shape.Progress = p, cts.Token);
    }

    private async void Pop(ScaleTransform transform, double from, double to, int durationMs)
    {
        var isHalo = ReferenceEquals(transform, _haloScale);
        (isHalo ? _haloPopCts : _popCts)?.Cancel();
        var cts = new CancellationTokenSource();
        if (isHalo)
            _haloPopCts = cts;
        else
            _popCts = cts;

        await TweenAsync(TimeSpan.FromMilliseconds(durationMs), Overshoot,
            p => transform.ScaleX = transform.ScaleY = from + (to - from) * p, cts.Token);
    }

    /// <summary>连接中: 先加速, 再一直匀速转 (每秒 330°)</summary>
    private async void StartSpin()
    {
        if (_spinning)
            return;

        _spinning = true;
        _spinCts?.Cancel();
        var cts = _spinCts = new CancellationTokenSource();
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;

        const double speed = 330; // 度/秒
        const double rampSeconds = 0.5;
        var start = _rotation.Angle % 360;
        var clock = Stopwatch.StartNew();
        while (!cts.IsCancellationRequested)
        {
            var t = clock.Elapsed.TotalSeconds;
            // 前 rampSeconds 秒速度从 0 线性升到 speed, 角度是速度的积分
            var angle = t < rampSeconds
                ? speed * t * t / (2 * rampSeconds)
                : speed * (rampSeconds / 2 + (t - rampSeconds));
            _rotation.Angle = start + angle;
            await NextFrame(top);
        }
    }

    /// <summary>从当前角度按原来的速度减速停下</summary>
    private async void StopSpin(bool animate)
    {
        if (!_spinning)
            return;

        _spinning = false;
        _spinCts?.Cancel();
        if (!animate)
            return;

        var cts = _spinCts = new CancellationTokenSource();
        var current = _rotation.Angle;
        // 330°/s 匀减速 0.7 秒走过的角度约 115°
        await TweenAsync(TimeSpan.FromMilliseconds(700), EmphasizedDecelerate, p => _rotation.Angle = current + 115 * p, cts.Token);
    }

    private static RoundedPolygon PolygonFor(VpnConnectionState state) => state switch
    {
        VpnConnectionState.Connected => MaterialShapeCatalog.Cookie12Sided,
        VpnConnectionState.Connecting or VpnConnectionState.Disconnecting => MaterialShapeCatalog.SoftBurst,
        VpnConnectionState.Error => MaterialShapeCatalog.Clover4Leaf,
        _ => MaterialShapeCatalog.Cookie9Sided,
    };

    private static MaterialSymbolCodepoint SymbolFor(VpnConnectionState state) => state switch
    {
        VpnConnectionState.Connected => MaterialSymbolCodepoint.VpnLock,
        VpnConnectionState.Connecting or VpnConnectionState.Disconnecting => MaterialSymbolCodepoint.VpnKey,
        VpnConnectionState.Error => MaterialSymbolCodepoint.PriorityHigh,
        _ => MaterialSymbolCodepoint.PowerSettingsNew,
    };
}
