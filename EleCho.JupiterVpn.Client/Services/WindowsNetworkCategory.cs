using EleCho.JupiterVpn.SslVpn;

namespace EleCho.JupiterVpn.Client.Services;

internal static class WindowsNetworkCategoryHelper
{
    public static async Task<bool> TrySetAsync(string adapterAlias, bool isPrivate, Action<string>? log, CancellationToken ct)
    {
        var targetName = isPrivate ? "Private" : "Public";
        try
        {
            var error = await WindowsNetworkCategory.TrySetAsync(adapterAlias, isPrivate, ct);
            log?.Invoke(error is null ? $"网卡网络类别: {targetName}" : $"[WARN] 网卡网络类别设置失败: 目标={targetName}, {error}");
            return error is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"设置网卡网络类别失败: {ex.Message}");
            return false;
        }
    }
}
