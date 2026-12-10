using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// Windows 侧清理工具（best-effort）。
/// 主要用于在异常/超时导致的泄漏场景下，强制移除残留的 WinTun 适配器。
/// </summary>
public static class VpnWindowsCleanup
{
    /// <summary>
    /// 按接口 GUID 精确删除网卡设备（使用 SetupAPI）。
    /// 仅在 Windows 上有效。
    /// </summary>
    public static bool TryRemoveAdapterByGuid(Guid interfaceGuid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return false;

        return WindowsNetAdapterManager.TryRemoveByInterfaceGuid(interfaceGuid);
    }
}
