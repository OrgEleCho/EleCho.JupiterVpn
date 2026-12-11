// EleCho.JupiterVpn.Client - Main ViewModel

using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using EleCho.JupiterVpn.Client.Models;
using EleCho.JupiterVpn.Client.Services;

namespace EleCho.JupiterVpn.Client.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    #region 静态转换器

    /// <summary>连接状态颜色转换器（已连接=绿色）</summary>
    public static readonly IValueConverter ConnectionColorConverter = new FuncValueConverter<bool, IBrush>(
        isConnected => isConnected ? Brushes.LimeGreen : Brushes.Gray);

    /// <summary>状态枚举颜色转换器</summary>
    public static readonly IValueConverter StateColorConverter = new FuncValueConverter<VpnConnectionState, IBrush>(
        state => state switch
        {
            VpnConnectionState.Connected => Brushes.LimeGreen,
            VpnConnectionState.Connecting or VpnConnectionState.Disconnecting => Brushes.Orange,
            VpnConnectionState.Error => Brushes.Red,
            _ => Brushes.Gray
        });

    /// <summary>状态枚举文本转换器</summary>
    public static readonly IValueConverter StateTextConverter = new FuncValueConverter<VpnConnectionState, string>(GetStateText);

    public static string GetStateText(VpnConnectionState state) => state switch
    {
        VpnConnectionState.Connected => "已连接",
        VpnConnectionState.Connecting => "连接中",
        VpnConnectionState.Disconnecting => "断开中",
        VpnConnectionState.Error => "错误",
        _ => "未连接"
    };

    /// <summary>布尔转是/否</summary>
    public static readonly IValueConverter BoolToYesNoConverter = new FuncValueConverter<bool, string>(
        value => value ? "是" : "否");

    #endregion

    #region 字段

    private readonly ILogger<MainViewModel> _logger;
    private readonly AppLogService _appLogService;
    private readonly AppStatusService _appStatusService;
    private readonly AppSettingsService _appSettingsService;
    private readonly ProfileCatalogService _profileCatalog;
    private readonly ProfileManagementService _profileManagementService;
    private readonly VpnSessionService _vpnSessionService;
    private readonly VpnStatusPresenterService _statusPresenterService;
    private readonly WireGuardToolsService _wireGuardToolsService;
    private readonly VpnConnectionManager _connectionManager;
    private readonly DispatcherTimer _statsTimer;

    private AppSettings Settings => _appSettingsService.Settings;

    #endregion

    #region 属性

    public ObservableCollection<VpnProfile> Profiles => _profileCatalog.Profiles;

    public VpnProfile? SelectedProfile
    {
        get => _profileCatalog.SelectedProfile;
        set
        {
            if (!ReferenceEquals(_profileCatalog.SelectedProfile, value))
                _profileCatalog.SelectedProfile = value;
        }
    }

    [ObservableProperty] public partial TabPageViewModel? SelectedTab { get; set; }
    public ObservableCollection<TabPageViewModel> Tabs { get; } = [];

    /// <summary>连接页右侧的状态面板</summary>
    public StatusTabPageViewModel StatusPage { get; }

    // 是否有活跃连接（用于托盘最小化判断）
    public bool HasActiveConnections => Profiles.Any(p => p.IsConnected || p.IsConnecting);

    public bool HasProfiles => Profiles.Count > 0;

    public string ProfileCountText => Profiles.Count == 0 ? "还没有配置" : $"{Profiles.Count} 个配置";

    /// <summary>标题栏上的全局连接状态</summary>
    public string ActiveConnectionsText
    {
        get
        {
            var connected = Profiles.Count(p => p.IsConnected);
            var connecting = Profiles.Count(p => p.IsConnecting);
            return (connected, connecting) switch
            {
                (> 0, > 0) => $"已连接 {connected} 个 · 正在连接 {connecting} 个",
                (> 0, _) => connected == 1 ? "已连接" : $"已连接 {connected} 个",
                (_, > 0) => "正在连接",
                _ => "",
            };
        }
    }

    private TabPageViewModel? _activeTab;
    private bool _isShuttingDown;

    #endregion

    #region 构造函数

    public MainViewModel(
        ILogger<MainViewModel> logger,
        AppLogService appLogService,
        AppStatusService appStatusService,
        AppSettingsService appSettingsService,
        ProfileCatalogService profileCatalog,
        ProfileManagementService profileManagementService,
        VpnSessionService vpnSessionService,
        VpnStatusPresenterService statusPresenterService,
        WireGuardToolsService wireGuardToolsService,
        VpnConnectionManager connectionManager,
        StatusTabPageViewModel statusTabPageViewModel,
        LogTabPageViewModel logTabPageViewModel,
        SettingsTabPageViewModel settingsTabPageViewModel,
        DiagnosticsTabPageViewModel diagnosticsTabPageViewModel,
        SplitDnsTabPageViewModel splitDnsTabPageViewModel,
        TailscaleAccountService tailscaleAccounts)
    {
        tailscaleAccounts.AccountChanged += (_, _) => RefreshCommands();

        _logger = logger;
        _appLogService = appLogService;
        _appStatusService = appStatusService;
        _appSettingsService = appSettingsService;
        _profileCatalog = profileCatalog;
        _profileManagementService = profileManagementService;
        _vpnSessionService = vpnSessionService;
        _statusPresenterService = statusPresenterService;
        _wireGuardToolsService = wireGuardToolsService;
        _connectionManager = connectionManager;

        _profileCatalog.PropertyChanged += OnProfileCatalogPropertyChanged;
        Profiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasProfiles));
            OnPropertyChanged(nameof(ProfileCountText));
            OnPropertyChanged(nameof(HasActiveConnections));
            OnPropertyChanged(nameof(ActiveConnectionsText));
        };

        _connectionManager.Log += (_, e) => Dispatcher.UIThread.Post(() =>
        {
            AppendLog($"[{e.Profile.Name}] {e.Message}");
        });

        _connectionManager.ConnectionStateChanged += (_, changedProfile) => Dispatcher.UIThread.Post(() =>
        {
            // 只更新发生变化的配置
            var p = Profiles.FirstOrDefault(x => x.Id == changedProfile.Id);
            if (p is not null)
            {
                var s = _connectionManager.GetRuntimeState(p.Id);

                // 原子更新：先设 StatusMessage/LastError（不触发 ConnectionState 变化），
                // 再设 ConnectionState（一次性通知 UI 刷新全部派生属性）。
                p.LastError = s.lastError;
                p.StatusMessage = s.statusMessage;
                p.ConnectionState = s.connectionState;

                // 只在变化的配置就是当前选中的配置时，更新底部重连状态
                if (SelectedProfile is not null && p.Id == SelectedProfile.Id)
                {
                    UpdateReconnectStatusForProfile(p);
                }
            }
            RefreshCommands();
            UpdateProfileDisplay();
            UpdateGlobalStatusMessage();
            OnPropertyChanged(nameof(HasActiveConnections));
            OnPropertyChanged(nameof(ActiveConnectionsText));
        });

        // 初始化流量统计定时器
        _statsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _statsTimer.Tick += (_, _) =>
        {
            UpdateTrafficStats();
            DeleteProfileCommand.NotifyCanExecuteChanged();
        };
        _statsTimer.Start();

        StatusPage = statusTabPageViewModel;
        Tabs.Add(statusTabPageViewModel);
        Tabs.Add(splitDnsTabPageViewModel);
        Tabs.Add(logTabPageViewModel);
        Tabs.Add(diagnosticsTabPageViewModel);
        Tabs.Add(settingsTabPageViewModel);
        SelectedTab = Tabs.FirstOrDefault();
        _activeTab = SelectedTab;
        _activeTab?.OnActivated();

        _logger.LogInformation("MainViewModel 已创建");
    }

    #endregion

    #region 初始化

    public async Task InitializeAsync()
    {
        _logger.LogInformation("初始化 ViewModel...");

        await _appSettingsService.InitializeAsync();

        await _profileManagementService.LoadProfilesAsync();

        _logger.LogInformation("已加载 {Count} 个配置", Profiles.Count);

        SelectedProfile = Profiles.FirstOrDefault(p => p.Id == Settings.LastProfileId) ?? Profiles.FirstOrDefault();

        if (Profiles.Count == 0)
            _appStatusService.StatusMessage = "请添加配置";

        _logger.LogInformation("初始化完成");
    }

    public async Task ConnectOnStartupAsync()
    {
        if (_appStatusService.IsShuttingDown)
            return;

        var targets = Profiles.Where(profile => profile.AutoConnectOnStartup).ToArray();
        if (targets.Length == 0)
            return;

        _logger.LogInformation("启动时自动连接 {Count} 个配置", targets.Length);
        _appLogService.Append("System", $"启动时自动连接：{targets.Length} 个配置");

        foreach (var profile in targets)
        {
            if (_appStatusService.IsShuttingDown)
                break;

            await ConnectProfileAsync(profile, onStartup: true);
        }
    }

    public async Task DisconnectAllAsync()
    {
        _logger.LogInformation("断开所有连接...");
        await _vpnSessionService.DisconnectAllAsync(Profiles);
        RefreshCommands();
        UpdateProfileDisplay();
    }

    public async Task ShutdownAsync()
    {
        if (_isShuttingDown)
            return;

        BeginShutdown();
        _isShuttingDown = true;
        _statsTimer.Stop();

        try
        {
            await DisconnectAllAsync();
            await _appSettingsService.FlushAsync();
        }
        catch
        {
            _isShuttingDown = false;
            _statsTimer.Start();
            throw;
        }
    }

    public void BeginShutdown()
    {
        if (_appStatusService.IsShuttingDown)
            return;

        _appStatusService.IsShuttingDown = true;
        RefreshCommands();
    }

    public void CancelShutdown()
    {
        _appStatusService.IsShuttingDown = false;
        _isShuttingDown = false;
        RefreshCommands();
    }

    #endregion

    #region 属性变更处理

    private void OnProfileCatalogPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProfileCatalogService.SelectedProfile))
            return;

        if (Dispatcher.UIThread.CheckAccess())
            HandleSelectedProfileChanged();
        else
            Dispatcher.UIThread.Post(HandleSelectedProfileChanged);
    }

    private void HandleSelectedProfileChanged()
    {
        var value = _profileCatalog.SelectedProfile;
        OnPropertyChanged(nameof(SelectedProfile));
        RefreshCommands();
        UpdateProfileDisplay();
        UpdateGlobalStatusMessage();
        // 切换配置时刷新重连状态为当前选中配置的状态
        UpdateReconnectStatusForProfile(value);
        Settings.LastProfileId = value?.Id;
        if (value is not null)
        {
            _logger.LogDebug("选中配置: {Name}", value.Name);
        }
    }

    partial void OnSelectedTabChanged(TabPageViewModel? value)
    {
        if (ReferenceEquals(_activeTab, value))
            return;

        _activeTab?.OnDeactivated();
        _activeTab = value;
        _activeTab?.OnActivated();
    }

    private void UpdateProfileDisplay()
    {
        if (SelectedProfile is null)
        {
            _statusPresenterService.CurrentStatusViewModel = null;
            return;
        }

        _statusPresenterService.RefreshSelectedProfile(SelectedProfile);
    }

    private void UpdateTrafficStats()
    {
        _statusPresenterService.RefreshTraffic(SelectedProfile);
    }

    private void UpdateGlobalStatusMessage()
    {
        _appStatusService.UpdateGlobalStatus(Profiles, _connectionManager);
    }

    #endregion

    #region Commands

    [RelayCommand]
    private Task NewProfileAsync() => RunCommandSafelyAsync("新建配置", async () =>
    {
        await _profileManagementService.NewProfileAsync();
    });

    [RelayCommand]
    private void SelectProfile(VpnProfile? profile)
    {
        if (profile is not null)
            SelectedProfile = profile;
    }

    [RelayCommand]
    private Task NewSslVpnProfileAsync() => RunCommandSafelyAsync("新建配置", async () =>
    {
        await _profileManagementService.NewProfileAsync(VpnProtocolType.SSLVPN);
    });

    [RelayCommand]
    private Task NewWireGuardProfileAsync() => RunCommandSafelyAsync("新建配置", async () =>
    {
        await _profileManagementService.NewProfileAsync(VpnProtocolType.WireGuard);
    });

    [RelayCommand]
    private Task NewTailscaleProfileAsync() => RunCommandSafelyAsync("新建配置", async () =>
    {
        await _profileManagementService.NewProfileAsync(VpnProtocolType.Tailscale);
    });

    [RelayCommand]
    private Task EditProfileAsync() => RunCommandSafelyAsync("编辑配置", async () =>
    {
        await _profileManagementService.EditSelectedProfileAsync();
        // 编辑后刷新状态面板，确保显示新的服务器地址等
        UpdateProfileDisplay();
    });

    [RelayCommand]
    private Task CloneProfileAsync() => RunCommandSafelyAsync("克隆配置", async () =>
    {
        await _profileManagementService.CloneSelectedProfileAsync();
        RefreshCommands();
        UpdateProfileDisplay();
    });

    [RelayCommand(CanExecute = nameof(CanDeleteProfile))]
    private Task DeleteProfileAsync() => RunCommandSafelyAsync("删除配置", async () =>
    {
        await _profileManagementService.DeleteSelectedProfileAsync();
    });

    [RelayCommand]
    private Task SaveProfilesAsync() => RunCommandSafelyAsync("保存配置", async () =>
    {
        await _profileManagementService.SaveProfilesAsync();
        _logger.LogDebug("配置已保存");
    });

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (SelectedProfile is null) return;

        // 捕获当前要连接的配置引用，防止用户切换配置后引用丢失
        var profile = SelectedProfile;

        await ConnectProfileAsync(profile);
    }

    private async Task ConnectProfileAsync(VpnProfile profile, bool onStartup = false)
    {
        if (_appStatusService.IsShuttingDown)
            return;

        RefreshCommands();
        UpdateProfileDisplay();

        await Task.Yield();

        if (_appStatusService.IsShuttingDown)
            return;

        // 前一个配置连接期间，用户可能删除、取消勾选或手动连接了当前配置。
        if (onStartup && (!profile.AutoConnectOnStartup || !Profiles.Contains(profile) ||
            _vpnSessionService.HasActiveSession(profile.Id) ||
            _vpnSessionService.GetConnectionState(profile.Id) is not (VpnConnectionState.Disconnected or VpnConnectionState.Error)))
            return;

        try
        {
            // 启动时网络可能尚未就绪；失败后由现有的自动重连处理网络恢复。
            await _vpnSessionService.ConnectProfileAsync(profile, keepIntentOnFailure: onStartup);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "连接流程结束于异常: {Name}", profile.Name);
        }
        finally
        {
            // 同步刷新该配置的运行时状态到 ViewModel（避免依赖 Post 的延迟）
            SyncProfileState(profile);
            RefreshCommands();
            UpdateProfileDisplay();
            UpdateGlobalStatusMessage();
        }
    }

    [RelayCommand(CanExecute = nameof(CanDisconnect))]
    private async Task DisconnectAsync()
    {
        if (SelectedProfile is null) return;

        // 捕获当前要断开的配置引用
        var profile = SelectedProfile;

        try
        {
            await _vpnSessionService.DisconnectProfileAsync(profile);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "断开连接失败: {Name}", profile.Name);
        }
        finally
        {
            SyncProfileState(profile);
            UpdateGlobalStatusMessage();
            RefreshCommands();
            UpdateProfileDisplay();
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        _appLogService.Clear();
        _logger.LogDebug("日志已清空");
    }

    [RelayCommand]
    private Task ImportWireGuardConfigAsync() => RunCommandSafelyAsync("导入 WireGuard 配置", async () =>
    {
        await _wireGuardToolsService.ImportWireGuardConfigAsync();
    });

    [RelayCommand]
    private Task EditWireGuardRawAsync() => RunCommandSafelyAsync("编辑 WireGuard 原始配置", async () =>
    {
        await _wireGuardToolsService.EditSelectedWireGuardRawAsync();
    });

    /// <summary>执行命令并记录异常，避免异常经 AsyncRelayCommand 抛回 UI 线程导致进程退出。</summary>
    private async Task RunCommandSafelyAsync(string operation, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Operation}失败", operation);
        }
    }

    // Tailscale 要先登录才能连接
    private bool CanConnect => !_appStatusService.IsShuttingDown && SelectedProfile is not null &&
        SelectedProfile is not TailscaleProfile { IsLoggedIn: false } &&
        _connectionManager.GetRuntimeState(SelectedProfile.Id).connectionState is VpnConnectionState.Disconnected or VpnConnectionState.Error;

    private bool CanDisconnect => SelectedProfile is not null &&
        _connectionManager.GetRuntimeState(SelectedProfile.Id).connectionState is VpnConnectionState.Connected or VpnConnectionState.Connecting;

    private bool CanDeleteProfile => !_appStatusService.IsShuttingDown &&
        SelectedProfile is not null &&
        !_vpnSessionService.HasActiveSession(SelectedProfile.Id) &&
        _connectionManager.GetRuntimeState(SelectedProfile.Id).connectionState is
            VpnConnectionState.Disconnected or VpnConnectionState.Error;

    private void RefreshCommands()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ConnectCommand.NotifyCanExecuteChanged();
            DisconnectCommand.NotifyCanExecuteChanged();
            DeleteProfileCommand.NotifyCanExecuteChanged();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                ConnectCommand.NotifyCanExecuteChanged();
                DisconnectCommand.NotifyCanExecuteChanged();
                DeleteProfileCommand.NotifyCanExecuteChanged();
            });
        }
    }

    private void UpdateReconnectStatusForProfile(VpnProfile? profile)
    {
        if (profile is null)
        {
            _appStatusService.ReconnectStatus = string.Empty;
            return;
        }

        var s = _connectionManager.GetRuntimeState(profile.Id);
        _appStatusService.ReconnectStatus = s.reconnectAttempts > 0
            ? $"自动重连中({s.reconnectAttempts}/{(profile.InfiniteReconnect ? "∞" : _connectionManager.AutoReconnectMaxAttempts.ToString())})..."
            : s.reconnectExhausted ? "自动重连失败(已达最大次数)" : string.Empty;
    }

    /// <summary>
    /// 从 ConnectionManager 的运行时状态同步到 VpnProfile ViewModel。
    /// 用于 await 返回后立即刷新（不依赖 Dispatcher.Post 的延迟）。
    /// </summary>
    private void SyncProfileState(VpnProfile profile)
    {
        var s = _connectionManager.GetRuntimeState(profile.Id);
        profile.LastError = s.lastError;
        profile.StatusMessage = s.statusMessage;
        profile.ConnectionState = s.connectionState;

        if (SelectedProfile is not null && profile.Id == SelectedProfile.Id)
        {
            UpdateReconnectStatusForProfile(profile);
        }
    }

    #endregion

    #region 私有方法

    private void AppendLog(string message)
    {
        _appLogService.Append(SelectedProfile?.Name ?? "System", message);
    }

    #endregion
}
