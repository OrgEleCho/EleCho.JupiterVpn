using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Messaging;
using EleCho.JupiterVpn.Client.Messages;
using EleCho.JupiterVpn.Client.Models;
using Microsoft.Extensions.Logging;

namespace EleCho.JupiterVpn.Client.Services;

public sealed class ProfileManagementService
{
    private static readonly Regex CloneSuffixRegex = new(@"^(?<base>.+?) 副本(?: (?<index>\d+))?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ProfileCatalogService _catalog;
    private readonly ProfileStore _store;
    private readonly VpnSessionService _vpnSessionService;
    private readonly AppLogService _logService;
    private readonly IMessenger _messenger;
    private readonly ILogger<ProfileManagementService> _logger;

    public ProfileManagementService(
        ProfileCatalogService catalog,
        ProfileStore store,
        VpnSessionService vpnSessionService,
        AppLogService logService,
        IMessenger messenger,
        ILogger<ProfileManagementService> logger)
    {
        _catalog = catalog;
        _store = store;
        _vpnSessionService = vpnSessionService;
        _logService = logService;
        _messenger = messenger;
        _logger = logger;
    }

    public async Task LoadProfilesAsync()
    {
        _catalog.Profiles.Clear();

        var dataList = await _store.LoadProfilesAsync();
        foreach (var data in dataList)
        {
            VpnProfile? profile = data switch
            {
                SslVpnProfileData ssl => SslVpnProfile.FromData(ssl),
                WireGuardProfileData wg => WireGuardProfile.FromData(wg),
                TailscaleProfileData ts => TailscaleProfile.FromData(ts),
                _ => null
            };

            if (profile is not null)
                _catalog.Profiles.Add(profile);
        }
    }

    public Task SaveProfilesAsync()
    {
        var data = _catalog.Profiles.Select(p => p.ToData()).ToList();
        return _store.SaveProfilesAsync(data);
    }

    /// <summary>新建配置; 不指定协议时先让用户选择</summary>
    public async Task<bool> NewProfileAsync(VpnProtocolType? protocolType = null)
    {
        _logger.LogDebug("新建配置...");

        var protocol = protocolType ?? await _messenger.Send(new SelectProtocolDialogMessage());
        if (protocol is null)
            return false;

        var profile = await _messenger.Send(new CreateProfileDialogMessage(protocol.Value));
        if (profile is null)
            return false;

        _catalog.Profiles.Add(profile);
        _catalog.SelectedProfile = profile;
        await SaveProfilesAsync();

        _logService.Append(profile.Name, $"已添加配置: {profile.Name} ({profile.Protocol})");
        _logger.LogInformation("已添加配置: {Name} ({Protocol})", profile.Name, profile.Protocol);
        return true;
    }

    public async Task<bool> EditSelectedProfileAsync()
    {
        var selected = _catalog.SelectedProfile;
        if (selected is null)
            return false;

        _logger.LogDebug("编辑配置: {Name}", selected.Name);

        if (!await _messenger.Send(new EditProfileDialogMessage(selected)))
            return false;

        await SaveProfilesAsync();
        _logService.Append(selected.Name, $"已更新配置: {selected.Name}");
        _logger.LogInformation("已更新配置: {Name}", selected.Name);
        return true;
    }

    public async Task<bool> DeleteSelectedProfileAsync()
    {
        var selected = _catalog.SelectedProfile;
        if (selected is null)
            return false;

        var confirm = await _messenger.Send(new ConfirmDialogMessage($"确定删除配置 '{selected.Name}'?"));
        if (!confirm)
            return false;

        var connectionState = _vpnSessionService.GetConnectionState(selected.Id);
        var requiresDisconnect = _vpnSessionService.HasActiveSession(selected.Id) ||
            connectionState is VpnConnectionState.Connecting
                or VpnConnectionState.Connected
                or VpnConnectionState.Disconnecting
                or VpnConnectionState.Error;

        if (requiresDisconnect)
        {
            try
            {
                await _vpnSessionService.DisconnectProfileAsync(selected);
            }
            catch (Exception ex)
            {
                _logService.Append(selected.Name, $"无法安全删除配置，断开连接失败: {ex.Message}");
                _logger.LogWarning(ex, "删除配置前断开连接失败: {Name}", selected.Name);
                return false;
            }

            if (_vpnSessionService.HasActiveSession(selected.Id) ||
                _vpnSessionService.GetConnectionState(selected.Id) != VpnConnectionState.Disconnected)
            {
                _logService.Append(selected.Name, "无法安全删除配置，VPN 资源尚未完全清理");
                _logger.LogWarning("删除配置前 VPN 资源未完全清理: {Name}", selected.Name);
                return false;
            }
        }

        var name = selected.Name;
        _catalog.Profiles.Remove(selected);
        if (selected is TailscaleProfile)
            DeleteTailscaleState(selected);
        _catalog.SelectedProfile = _catalog.Profiles.FirstOrDefault();
        await SaveProfilesAsync();

        _logService.Append(name, $"已删除配置: {name}");
        _logger.LogInformation("已删除配置: {Name}", name);
        return true;
    }

    public async Task<bool> CloneSelectedProfileAsync()
    {
        var selected = _catalog.SelectedProfile;
        if (selected is null)
            return false;

        var clone = CloneProfile(selected);
        clone.Id = Guid.NewGuid();
        clone.Name = GenerateCloneName(selected.Name, _catalog.Profiles.Select(p => p.Name));
        clone.AutoConnectOnStartup = false;
        // 网卡名为空时按配置名生成；若沿用源配置的网卡名，两个配置会争用同一块网卡。
        clone.AdapterName = string.Empty;
        clone.ConnectionState = VpnConnectionState.Disconnected;
        clone.StatusMessage = string.Empty;
        clone.LastError = string.Empty;

        _catalog.Profiles.Add(clone);
        _catalog.SelectedProfile = clone;
        await SaveProfilesAsync();

        _logService.Append(clone.Name, $"已克隆配置: {selected.Name} -> {clone.Name}");
        _logger.LogInformation("已克隆配置: {SourceName} -> {CloneName}", selected.Name, clone.Name);
        return true;
    }

    /// <summary>删除 Tailscale 配置时一并删掉它的登录状态（设备会留在 tailnet 里，需要的话在管理后台移除）。</summary>
    private void DeleteTailscaleState(VpnProfile profile)
    {
        var dir = TailscaleConnection.GetStateDirectory(profile.Id);
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "删除 Tailscale 登录状态失败: {Dir}", dir);
        }
    }

    private static VpnProfile CloneProfile(VpnProfile source)
    {
        return source switch
        {
            SslVpnProfile ssl => SslVpnProfile.FromData((SslVpnProfileData)ssl.ToData()),
            WireGuardProfile wg => WireGuardProfile.FromData((WireGuardProfileData)wg.ToData()),
            // 克隆出来的是新配置（新 Id），不带原配置的登录状态
            TailscaleProfile ts => TailscaleProfile.FromData((TailscaleProfileData)ts.ToData()),
            _ => throw new NotSupportedException($"Unsupported profile type: {source.GetType().Name}")
        };
    }

    private static string GenerateCloneName(string sourceName, IEnumerable<string> existingNames)
    {
        var existing = existingNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseName = GetCloneBaseName(sourceName).Trim();
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "配置";

        var first = $"{baseName} 副本";
        if (!existing.Contains(first))
            return first;

        for (var index = 2; ; index++)
        {
            var candidate = $"{baseName} 副本 {index}";
            if (!existing.Contains(candidate))
                return candidate;
        }
    }

    private static string GetCloneBaseName(string name)
    {
        var current = name.Trim();

        while (true)
        {
            var match = CloneSuffixRegex.Match(current);
            if (!match.Success)
                return current;

            current = match.Groups["base"].Value.TrimEnd();
        }
    }
}
