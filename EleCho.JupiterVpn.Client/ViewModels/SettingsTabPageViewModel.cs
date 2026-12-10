using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EleCho.JupiterVpn.Client.Services.Theme;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public sealed partial class SettingsTabPageViewModel : TabPageViewModel
{
    private readonly AppSettingsService _settingsService;
    private readonly WireGuardToolsService _wireGuardToolsService;
    private readonly ProfileCatalogService _catalog;
    private AppSettings? _observedSettings;

    public SettingsTabPageViewModel(
        AppSettingsService settingsService,
        WireGuardToolsService wireGuardToolsService,
        ProfileCatalogService catalog) : base("设置")
    {
        _settingsService = settingsService;
        _wireGuardToolsService = wireGuardToolsService;
        _catalog = catalog;

        _settingsService.PropertyChanged += OnSettingsServiceChanged;

        Seeds = ThemeService.SeedPresets.Select(p => new ThemeSeedOption(p.Name, p.Seed)).ToArray();

        RebindSettings();
        SyncAppearance();
        _catalog.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProfileCatalogService.SelectedProfile))
                EditWireGuardRawCommand.NotifyCanExecuteChanged();
        };
    }

    private void OnSettingsServiceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSettingsService.AutoStartEnabled)
            or nameof(AppSettingsService.AutoStartError))
        {
            OnPropertyChanged(e.PropertyName);
        }

        if (e.PropertyName == nameof(AppSettingsService.Settings))
        {
            RebindSettings();
            OnPropertyChanged(nameof(AutoReconnectEnabled));
            SyncAppearance();
        }
    }

    private void RebindSettings()
    {
        if (_observedSettings is not null)
            _observedSettings.PropertyChanged -= OnSettingsChanged;

        _observedSettings = _settingsService.Settings;
        _observedSettings.PropertyChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.AutoReconnect))
            OnPropertyChanged(nameof(AutoReconnectEnabled));
        if (e.PropertyName is nameof(AppSettings.ThemeMode) or nameof(AppSettings.ThemeSeed))
            SyncAppearance();
    }

    // ---------- 外观 ----------

    public IReadOnlyList<ThemeSeedOption> Seeds { get; }

    public string SeedText => Seeds.FirstOrDefault(s => s.IsSelected)?.Name ?? _settingsService.Settings.ThemeSeed;

    public bool IsSystemMode => _settingsService.Settings.ThemeMode is not ("light" or "dark");
    public bool IsLightMode => _settingsService.Settings.ThemeMode == "light";
    public bool IsDarkMode => _settingsService.Settings.ThemeMode == "dark";

    [RelayCommand]
    private void SetThemeMode(string mode) => _settingsService.Settings.ThemeMode = mode;

    public void SelectSeed(ThemeSeedOption option) => _settingsService.Settings.ThemeSeed = option.Seed;

    private void SyncAppearance()
    {
        var seed = _settingsService.Settings.ThemeSeed;
        foreach (var option in Seeds)
            option.IsSelected = string.Equals(option.Seed, seed, System.StringComparison.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(SeedText));
        OnPropertyChanged(nameof(IsSystemMode));
        OnPropertyChanged(nameof(IsLightMode));
        OnPropertyChanged(nameof(IsDarkMode));
    }

    // ---------- 关于 ----------

    public string VersionText => $"版本 {typeof(SettingsTabPageViewModel).Assembly.GetName().Version?.ToString(3)} · .NET {System.Environment.Version.Major}";

    public bool AutoStartEnabled
    {
        get => _settingsService.AutoStartEnabled;
        set => _ = _settingsService.SetAutoStartEnabledAsync(value);
    }

    public string? AutoStartError => _settingsService.AutoStartError;

    public bool AutoReconnectEnabled
    {
        get => _settingsService.Settings.AutoReconnect;
        set => _settingsService.Settings.AutoReconnect = value;
    }

    private bool CanEditWireGuardRaw() => _catalog.SelectedProfile is WireGuardProfile;

    [RelayCommand]
    private Task ImportWireGuardConfigAsync() => _wireGuardToolsService.ImportWireGuardConfigAsync();

    [RelayCommand(CanExecute = nameof(CanEditWireGuardRaw))]
    private Task EditWireGuardRawAsync() => _wireGuardToolsService.EditSelectedWireGuardRawAsync();
}

/// <summary>设置页的一个主题色选项</summary>
public sealed partial class ThemeSeedOption : ObservableObject
{
    public ThemeSeedOption(string name, string seed)
    {
        Name = name;
        Seed = seed;
        var color = Color.Parse(seed);
        Brush = new SolidColorBrush(color);
        // 对勾用和色块反差大的颜色
        var luminance = (0.299 * color.R + 0.587 * color.G + 0.114 * color.B) / 255;
        CheckBrush = luminance > 0.62 ? Brushes.Black : Brushes.White;
    }

    public string Name { get; }
    public string Seed { get; }
    public IBrush Brush { get; }
    public IBrush CheckBrush { get; }

    [ObservableProperty] public partial bool IsSelected { get; set; }
}
