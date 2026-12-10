using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Messages;
using EleCho.JupiterVpn.Client.Models;
using Microsoft.Extensions.Logging;

namespace EleCho.JupiterVpn.Client.Services;

public sealed class WireGuardToolsService
{
    private readonly IMessenger _messenger;
    private readonly ProfileCatalogService _catalog;
    private readonly ProfileManagementService _profileManagementService;
    private readonly AppLogService _logService;
    private readonly AppStatusService _statusService;
    private readonly ILogger<WireGuardToolsService> _logger;

    public WireGuardToolsService(
        IMessenger messenger,
        ProfileCatalogService catalog,
        ProfileManagementService profileManagementService,
        AppLogService logService,
        AppStatusService statusService,
        ILogger<WireGuardToolsService> logger)
    {
        _messenger = messenger;
        _catalog = catalog;
        _profileManagementService = profileManagementService;
        _logService = logService;
        _statusService = statusService;
        _logger = logger;
    }

    public async Task ImportWireGuardConfigAsync()
    {
        _logger.LogDebug("导入 WireGuard 配置...");

        var msg = new OpenFileDialogMessage("选择 WireGuard 配置文件", "*.conf");
        var filePath = await _messenger.Send(msg);
        if (string.IsNullOrEmpty(filePath))
            return;

        try
        {
            var profile = WireGuardConfigParser.ParseFile(filePath);
            _catalog.Profiles.Add(profile);
            _catalog.SelectedProfile = profile;
            await _profileManagementService.SaveProfilesAsync();
            _logService.Append(profile.Name, $"已导入 WireGuard 配置: {profile.Name}");
            _statusService.StatusMessage = $"已导入: {profile.Name}";
            _logger.LogInformation("已导入 WireGuard 配置: {Name} from {Path}", profile.Name, filePath);
        }
        catch (Exception ex)
        {
            _logService.Append("System", $"导入失败: {ex.Message}");
            _statusService.StatusMessage = "导入失败";
            _logger.LogError(ex, "导入 WireGuard 配置失败: {Path}", filePath);
        }
    }

    public async Task EditSelectedWireGuardRawAsync()
    {
        if (_catalog.SelectedProfile is not WireGuardProfile wgProfile)
            return;

        _logger.LogDebug("编辑 WireGuard 原始配置: {Name}", wgProfile.Name);

        var msg = new EditWireGuardRawConfigMessage(wgProfile);
        if (await _messenger.Send(msg))
        {
            await _profileManagementService.SaveProfilesAsync();
            _logService.Append(wgProfile.Name, $"已更新 WireGuard 配置: {wgProfile.Name}");
            _logger.LogInformation("已更新 WireGuard 原始配置: {Name}", wgProfile.Name);
        }
    }
}
