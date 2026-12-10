using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;

namespace EleCho.JupiterVpn.Client.Services;

public sealed partial class AppSettingsService : ObservableObject
{
    private readonly ProfileStore _store;
    private readonly ScheduledTaskManager _taskManager;
    private readonly VpnConnectionManager _connectionManager;
    private readonly ILogger<AppSettingsService> _logger;
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private bool _initialized;
    private AppSettings _settings = new();

    public AppSettingsService(
        ProfileStore store,
        ScheduledTaskManager taskManager,
        VpnConnectionManager connectionManager,
        ILogger<AppSettingsService> logger)
    {
        _store = store;
        _taskManager = taskManager;
        _connectionManager = connectionManager;
        _logger = logger;
        _settings.PropertyChanged += OnSettingsChanged;
    }

    public AppSettings Settings
    {
        get => _settings;
        private set
        {
            if (ReferenceEquals(_settings, value))
                return;

            _settings.PropertyChanged -= OnSettingsChanged;
            _settings = value;
            _settings.PropertyChanged += OnSettingsChanged;
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    public partial bool AutoStartEnabled { get; set; }

    [ObservableProperty]
    public partial string? AutoStartError { get; set; }

    public async Task InitializeAsync()
    {
        Settings = await _store.LoadSettingsAsync();

        _connectionManager.AutoReconnectEnabled = Settings.AutoReconnect;

        AutoStartEnabled = await _taskManager.ExistsAsync();
        if (AutoStartEnabled && OperatingSystem.IsWindows() && Environment.ProcessPath is { } exePath)
        {
            var taskHealthy = await _taskManager.EnsureExistingUserTaskAsync(exePath);
            AutoStartError = taskHealthy ? null : "开机自启动任务修复失败";
            if (!taskHealthy)
                _logger.LogWarning("开机自启动任务存在，但未能修复其电池或执行时限设置");
        }
        _initialized = true;
    }

    public async Task SetAutoStartEnabledAsync(bool enabled)
    {
        if (!_initialized || AutoStartEnabled == enabled)
            return;

        var success = enabled
            ? Environment.ProcessPath is { } exePath && await _taskManager.CreateAsync(exePath)
            : await _taskManager.DeleteAsync();
        if (success)
        {
            AutoStartEnabled = enabled;
            AutoStartError = null;
            return;
        }

        AutoStartError = enabled ? "启用开机自启动失败" : "关闭开机自启动失败";
        _logger.LogWarning("{AutoStartError}", AutoStartError);
        OnPropertyChanged(nameof(AutoStartEnabled));
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken);
        try
        {
            await _store.SaveSettingsAsync(Settings);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AppSettings.AutoReconnect))
            _connectionManager.AutoReconnectEnabled = Settings.AutoReconnect;

        if (_initialized)
            _ = SaveSettingsSafelyAsync();
    }

    private async Task SaveSettingsSafelyAsync()
    {
        try
        {
            await FlushAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存应用设置失败");
        }
    }
}
