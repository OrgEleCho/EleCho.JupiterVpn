using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EleCho.JupiterVpn.Client.Models;
using Microsoft.Extensions.Logging;

namespace EleCho.JupiterVpn.Client.Services;

public sealed class VpnSessionService
{
    private readonly VpnConnectionManager _connectionManager;
    private readonly AppLogService _logService;
    private readonly ILogger<VpnSessionService> _logger;

    public VpnSessionService(
        VpnConnectionManager connectionManager,
        AppLogService logService,
        ILogger<VpnSessionService> logger)
    {
        _connectionManager = connectionManager;
        _logService = logService;
        _logger = logger;
    }

    /// <param name="keepIntentOnFailure">
    /// 失败后是否保留“期望连接”意图，使后续网络变化仍会触发重连（开机自启用；用户手动连接失败则不保留）。
    /// </param>
    public async Task ConnectProfileAsync(VpnProfile profile, bool keepIntentOnFailure = false)
    {
        _logger.LogInformation("连接: {Name}", profile.Name);

        // 不直接设置 profile 属性，让 VpnConnectionManager 通过 SetRuntimeState → ConnectionStateChanged 事件统一驱动 UI 状态。
        // 这样避免 VpnSessionService 和 VpnConnectionManager 双写导致的状态竞争。
        _logService.Append(profile.Name, $"正在连接: {profile.Name}...");

        try
        {
            await _connectionManager.ConnectAsync(profile, keepIntentOnFailure: keepIntentOnFailure);
            _logService.Append(profile.Name, $"连接成功: {profile.Name}");
            _logger.LogInformation("连接成功: {Name}", profile.Name);
        }
        catch (OperationCanceledException)
        {
            _logService.Append(profile.Name, $"连接已取消: {profile.Name}");
            _logger.LogWarning("连接已取消: {Name}", profile.Name);
            throw;
        }
        catch (Exception ex)
        {
            _logService.Append(profile.Name, $"连接失败: {profile.Name} - {ex.Message}");
            _logger.LogError(ex, "连接失败: {Name}", profile.Name);
            throw;
        }
    }

    public async Task DisconnectProfileAsync(VpnProfile profile)
    {
        _logger.LogInformation("断开: {Name}", profile.Name);

        _logService.Append(profile.Name, $"正在断开: {profile.Name}...");
        await _connectionManager.DisconnectAsync(profile.Id);

        // VpnConnectionManager.DisconnectAsync 内部已通过 SetRuntimeState 设置了断开状态，
        // ConnectionStateChanged 事件会把状态同步到 profile 属性。
        // 不再手动重置，避免和事件处理形成竞态。

        _logService.Append(profile.Name, $"已断开: {profile.Name}");
    }

    public async Task DisconnectAllAsync(IEnumerable<VpnProfile> profiles)
    {
        _logger.LogInformation("断开所有连接...");
        await _connectionManager.DisconnectAllAsync();

        // VpnConnectionManager.DisconnectAllAsync 内部已通过 SetRuntimeState → ConnectionStateChanged
        // 事件将状态同步到 profile 属性，不再手动重置以避免竞态。
    }

    public bool HasActiveSession(Guid profileId) => _connectionManager.HasActiveSession(profileId);

    public VpnConnectionState GetConnectionState(Guid profileId) =>
        _connectionManager.GetRuntimeState(profileId).connectionState;
}
