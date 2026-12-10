using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Material3Expressive.Baseline;
using Material3Expressive.Foundation.Tokens;
using MaterialColorUtilities.DynamicColors;

namespace EleCho.JupiterVpn.Client.Services.Theme;

/// <summary>
/// 把外观设置 (种子色, 明暗) 应用到 Material 配色方案. 所有 token 和共享画刷都跟着配色方案变,
/// 改了设置整个界面都会以动画重绘
/// </summary>
public sealed class ThemeService
{
    private readonly AppSettingsService _settingsService;
    private AppSettings? _observed;

    public ThemeService(AppSettingsService settingsService)
    {
        _settingsService = settingsService;
        _settingsService.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppSettingsService.Settings))
                Observe();
        };
        Observe();
    }

    /// <summary>设置里提供的主题色</summary>
    public static IReadOnlyList<(string Name, string Seed)> SeedPresets { get; } =
    [
        ("蓝", ThemeDefaults.Seed), ("靛", "#5B5BD6"), ("紫", "#8B6FF0"), ("粉", "#EC4F93"), ("红", "#E0443E"),
        ("橙", "#F2833A"), ("琥珀", "#E8A33D"), ("绿", "#3FAE7A"), ("青", "#2AB3AD"), ("石墨", "#6B7280"),
    ];

    private void Observe()
    {
        if (_observed is not null)
            _observed.PropertyChanged -= OnSettingsChanged;
        _observed = _settingsService.Settings;
        _observed.PropertyChanged += OnSettingsChanged;
        Apply();
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettings.ThemeMode) or nameof(AppSettings.ThemeSeed))
            Apply();
    }

    public void Apply()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(Apply);
            return;
        }

        if (Application.Current is not { } app)
            return;

        var settings = _settingsService.Settings;
        if (FindScheme(app) is { } scheme)
        {
            scheme.Seed = Color.TryParse(settings.ThemeSeed, out var seed) ? seed : Color.Parse(ThemeDefaults.Seed);
            scheme.Variant = Variant.Vibrant;
        }

        app.RequestedThemeVariant = settings.ThemeMode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };

        // 共享画刷不会自己跟着配色方案变, 要重新取色
        M3Palette.Refresh();
    }

    private static ColorScheme? FindScheme(Application app)
    {
        return app.Resources.MergedDictionaries.OfType<MaterialResource>()
            .SelectMany(static resource => resource.Children.OfType<ColorScheme>())
            .FirstOrDefault();
    }
}
