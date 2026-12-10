using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EleCho.JupiterVpn.WireGuard;

internal static class WindowsWireGuardAdapterManager
{
    private static readonly Guid NetClassGuid = new("4d36e972-e325-11ce-bfc1-08002be10318");

    public static bool TryRemoveByInterfaceGuid(Guid interfaceGuid)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            var netClassGuid = NetClassGuid;
            var infoSet = SetupDiGetClassDevs(ref netClassGuid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
                return false;

            try
            {
                uint index = 0;
                while (true)
                {
                    var devInfo = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    if (!SetupDiEnumDeviceInfo(infoSet, index, ref devInfo))
                        break;

                    var netCfgInstanceId = GetDriverRegistryString(infoSet, ref devInfo, "NetCfgInstanceId");
                    if (Guid.TryParse(netCfgInstanceId, out var currentGuid) && currentGuid == interfaceGuid)
                    {
                        RemoveDevice(infoSet, ref devInfo);
                        return true;
                    }

                    index++;
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(infoSet);
            }
        }
        catch
        {
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static string? GetDriverRegistryString(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo, string valueName)
    {
        var keyHandle = SetupDiOpenDevRegKey(infoSet, ref devInfo, DICS_FLAG_GLOBAL, 0, DIREG_DRV, KEY_QUERY_VALUE);
        if (keyHandle == IntPtr.Zero || keyHandle == new IntPtr(-1))
            return null;

        using var safeHandle = new SafeRegistryHandle(keyHandle, ownsHandle: true);
        using var key = RegistryKey.FromHandle(safeHandle, RegistryView.Default);
        return key?.GetValue(valueName) as string;
    }

    private static void RemoveDevice(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo)
    {
        var buffer = new char[512];
        if (!SetupDiGetDeviceInstanceId(infoSet, ref devInfo, buffer, buffer.Length, out _))
            return;

        var zeroIndex = Array.IndexOf(buffer, '\0');
        var instanceId = new string(buffer, 0, zeroIndex >= 0 ? zeroIndex : buffer.Length);
        if (string.IsNullOrWhiteSpace(instanceId))
            return;

        // 正常路径：DiUninstallDevice 卸载设备及其子节点。失败时再走 CfgMgr 兜底。
        if (DiUninstallDevice(IntPtr.Zero, infoSet, ref devInfo, 0, out _))
            return;

        try
        {
            CM_Disable_DevNode(devInfo.DevInst, 0);
            CM_Uninstall_DevNode(devInfo.DevInst, 0);
            CM_Remove_SubTree(devInfo.DevInst, 0);
        }
        catch
        {
        }
    }

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DICS_FLAG_GLOBAL = 0x00000001;
    private const uint DIREG_DRV = 0x00000001;
    private const uint KEY_QUERY_VALUE = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint scope, uint hwProfile, uint keyType, uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, char[] deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    // BOOL DiUninstallDevice(HWND hwndParent, HDEVINFO DeviceInfoSet, PSP_DEVINFO_DATA DeviceInfoData, DWORD Flags, PBOOL NeedReboot)
    [DllImport("newdev.dll", SetLastError = true)]
    private static extern bool DiUninstallDevice(IntPtr hwndParent, IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, uint flags, out bool needReboot);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Uninstall_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Remove_SubTree(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Disable_DevNode(uint devInst, uint flags);
}