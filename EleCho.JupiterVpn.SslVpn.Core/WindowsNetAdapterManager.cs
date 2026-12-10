using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// Windows 网卡删除工具（使用 SetupAPI）。
/// </summary>
internal static class WindowsNetAdapterManager
{
    /// <summary>网络设备类 GUID</summary>
    private static readonly Guid NetClassGuid = new("4d36e972-e325-11ce-bfc1-08002be10318");
    private static readonly Guid WintunNamePropertyGuid = new("3361c968-2f2e-4660-b47e-699cdc4c32b9");
    private static readonly DEVPROPKEY DevpkeyWintunName = new() { fmtid = WintunNamePropertyGuid, pid = 3 };

    private const uint DN_HAS_PROBLEM = 0x00000400;

    /// <summary>按接口 GUID 精确删除网卡设备。</summary>
    public static bool TryRemoveByInterfaceGuid(Guid interfaceGuid)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }

        if (TryRemoveWintunAdapters(null, interfaceGuid, onlyProblemDevices: false) > 0)
            return true;

        try
        {
            var netClassGuid = NetClassGuid;
            IntPtr infoSet = SetupDiGetClassDevs(ref netClassGuid, null, IntPtr.Zero, 0);
            if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
            {
                return false;
            }

            try
            {
                uint index = 0;
                while (true)
                {
                    var devInfo = new SP_DEVINFO_DATA();
                    devInfo.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();

                    if (!SetupDiEnumDeviceInfo(infoSet, index, ref devInfo))
                    {
                        break;
                    }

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

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 删除匹配 WinTun 专属设备属性的适配器（包含非 present/problem devnode）。
    /// </summary>
    public static int TryRemoveWintunAdapters(string? adapterName, Guid? interfaceGuid, bool onlyProblemDevices)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return 0;

        var removed = 0;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        removed += TryRemoveWintunAdaptersCore(adapterName, interfaceGuid, onlyProblemDevices, "SWD\\Wintun", visited);
        removed += TryRemoveWintunAdaptersCore(adapterName, interfaceGuid, onlyProblemDevices, "ROOT\\Wintun", visited);
        removed += TryRemoveWintunAdaptersCore(adapterName, interfaceGuid, onlyProblemDevices, null, visited);

        return removed;
    }

    [SupportedOSPlatform("windows")]
    private static int TryRemoveWintunAdaptersCore(string? adapterName, Guid? interfaceGuid, bool onlyProblemDevices, string? enumerator, HashSet<string> visited)
    {
        try
        {
            var netClassGuid = NetClassGuid;
            IntPtr infoSet = SetupDiGetClassDevs(ref netClassGuid, enumerator, IntPtr.Zero, 0);
            if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
                return 0;

            var removed = 0;
            try
            {
                uint index = 0;
                while (true)
                {
                    var devInfo = new SP_DEVINFO_DATA();
                    devInfo.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();

                    if (!SetupDiEnumDeviceInfo(infoSet, index, ref devInfo))
                        break;

                    index++;

                    var instanceId = GetDeviceInstanceId(infoSet, ref devInfo);
                    if (!string.IsNullOrWhiteSpace(instanceId) && !visited.Add(instanceId))
                        continue;

                    var wintunName = GetDevicePropertyString(infoSet, ref devInfo, DevpkeyWintunName);
                    var isWintun = !string.IsNullOrWhiteSpace(wintunName) ||
                                   (instanceId?.StartsWith("SWD\\WINTUN\\", StringComparison.OrdinalIgnoreCase) ?? false) ||
                                   (instanceId?.StartsWith("ROOT\\WINTUN\\", StringComparison.OrdinalIgnoreCase) ?? false);
                    if (!isWintun)
                        continue;

                    var netCfgInstanceId = GetDriverRegistryString(infoSet, ref devInfo, "NetCfgInstanceId");
                    var nameMatches = !string.IsNullOrWhiteSpace(adapterName) &&
                                      string.Equals(wintunName, adapterName, StringComparison.OrdinalIgnoreCase);
                    var guidMatches = interfaceGuid.HasValue &&
                                      Guid.TryParse(netCfgInstanceId, out var currentGuid) &&
                                      currentGuid == interfaceGuid.Value;

                    if (!nameMatches && !guidMatches)
                        continue;

                    if (onlyProblemDevices && !HasDeviceProblem(ref devInfo))
                        continue;

                    RemoveDevice(infoSet, ref devInfo);
                    removed++;
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(infoSet);
            }

            return removed;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>强制设置适配器友好名称（覆盖 Windows 自动追加的数字后缀）</summary>
    public static bool TrySetAdapterFriendlyName(string currentPrefix, string newName)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }

        try
        {
            var netClassGuid = NetClassGuid;
            IntPtr infoSet = SetupDiGetClassDevs(ref netClassGuid, null, IntPtr.Zero, DIGCF_PRESENT);
            if (infoSet == IntPtr.Zero || infoSet == new IntPtr(-1))
            {
                return false;
            }

            try
            {
                uint index = 0;
                while (true)
                {
                    var devInfo = new SP_DEVINFO_DATA();
                    devInfo.cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>();

                    if (!SetupDiEnumDeviceInfo(infoSet, index, ref devInfo))
                    {
                        break;
                    }

                    var name = GetDevicePropertyString(infoSet, ref devInfo, SPDRP_FRIENDLYNAME);
                    if (!string.IsNullOrWhiteSpace(name) && name.StartsWith(currentPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        // 找到匹配的设备，设置新名称
                        var nameBytes = System.Text.Encoding.Unicode.GetBytes(newName + "\0");
                        SetupDiSetDeviceRegistryProperty(infoSet, ref devInfo, SPDRP_FRIENDLYNAME, nameBytes, (uint)nameBytes.Length);
                        return true;
                    }

                    index++;
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(infoSet);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取设备属性字符串</summary>
    private static string? GetDevicePropertyString(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo, uint property)
    {
        byte[] buffer = new byte[1024];
        if (!SetupDiGetDeviceRegistryProperty(infoSet, ref devInfo, property, out _, buffer, (uint)buffer.Length, out var requiredSize))
        {
            return null;
        }

        return Marshal.PtrToStringUni(Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0));
    }

    private static string? GetDevicePropertyString(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo, DEVPROPKEY propertyKey)
    {
        byte[] buffer = new byte[1024];
        if (!SetupDiGetDeviceProperty(infoSet, ref devInfo, ref propertyKey, out _, buffer, (uint)buffer.Length, out _, 0))
        {
            return null;
        }

        return Marshal.PtrToStringUni(Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0));
    }

    private static string? GetDeviceInstanceId(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo)
    {
        var buffer = new char[512];
        if (!SetupDiGetDeviceInstanceId(infoSet, ref devInfo, buffer, buffer.Length, out _))
            return null;

        var end = Array.IndexOf(buffer, '\0');
        return new string(buffer, 0, end >= 0 ? end : buffer.Length);
    }

    private static bool HasDeviceProblem(ref SP_DEVINFO_DATA devInfo)
    {
        return CM_Get_DevNode_Status(out var status, out _, devInfo.DevInst, 0) != 0 ||
               (status & DN_HAS_PROBLEM) != 0;
    }

    [SupportedOSPlatform("windows")]
    private static string? GetDriverRegistryString(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo, string valueName)
    {
        var keyHandle = SetupDiOpenDevRegKey(infoSet, ref devInfo, DICS_FLAG_GLOBAL, 0, DIREG_DRV, KEY_QUERY_VALUE);
        if (keyHandle == IntPtr.Zero || keyHandle == new IntPtr(-1))
        {
            return null;
        }

        using var safeHandle = new SafeRegistryHandle(keyHandle, ownsHandle: true);
        using var key = RegistryKey.FromHandle(safeHandle, RegistryView.Default);
        return key?.GetValue(valueName) as string;
    }

    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DICS_FLAG_GLOBAL = 0x00000001;
    private const uint DIREG_DRV = 0x00000001;
    private const uint KEY_QUERY_VALUE = 0x0001;
    private const uint SPDRP_DEVICEDESC = 0x00000000;
    private const uint SPDRP_FRIENDLYNAME = 0x0000000C;

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }


    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        uint property,
        out uint propertyRegDataType,
        byte[] propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDevicePropertyW")]
    private static extern bool SetupDiGetDeviceProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        byte[] propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiSetDeviceRegistryProperty(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        uint property,
        byte[] propertyBuffer,
        uint propertyBufferSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiOpenDevRegKey(
        IntPtr deviceInfoSet,
        ref SP_DEVINFO_DATA deviceInfoData,
        uint scope,
        uint hwProfile,
        uint keyType,
        uint samDesired);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr deviceInfoSet, ref SP_DEVINFO_DATA deviceInfoData, char[] deviceInstanceId, int deviceInstanceIdSize, out int requiredSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("newdev.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool DiUninstallDevice(IntPtr hwndParent, string deviceInstanceId, uint flags, out bool needReboot);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Uninstall_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Remove_SubTree(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Disable_DevNode(uint devInst, uint flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problemNumber, uint devInst, uint flags);

    /// <summary>移除设备实例</summary>
    private static void RemoveDevice(IntPtr infoSet, ref SP_DEVINFO_DATA devInfo)
    {
        var buffer = new char[512];
        if (!SetupDiGetDeviceInstanceId(infoSet, ref devInfo, buffer, buffer.Length, out var required))
        {
            return;
        }

        var instanceId = new string(buffer, 0, Array.IndexOf(buffer, '\0') >= 0 ? Array.IndexOf(buffer, '\0') : buffer.Length);
        if (string.IsNullOrWhiteSpace(instanceId))
        {
            return;
        }

        DiUninstallDevice(IntPtr.Zero, instanceId, 0, out _);

        try
        {
            CM_Disable_DevNode(devInfo.DevInst, 0);
            CM_Uninstall_DevNode(devInfo.DevInst, 0);
            CM_Remove_SubTree(devInfo.DevInst, 0);
        }
        catch
        {
            // ignore
        }
    }
}
