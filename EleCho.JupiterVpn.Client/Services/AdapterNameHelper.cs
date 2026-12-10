namespace EleCho.JupiterVpn.Client.Services;

internal static class AdapterNameHelper
{
    public static string GetAdapterName(string? configuredName, string profileName)
    {
        // 如果用户配置了适配器名就用配置的，否则用配置文件名
        return string.IsNullOrWhiteSpace(configuredName) ? profileName : configuredName;
    }
}
