using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// IP 接口配置管理（Windows 专用）。
/// </summary>
internal static class IpInterfaceManager
{
    /// <summary>设置接口 MTU</summary>
    public static ValueTask SetMtuAsync(int interfaceIndex, int mtu, CancellationToken ct)
    {
        UpdateRow(interfaceIndex, (ref MIB_IPINTERFACE_ROW row) => row.NlMtu = (uint)mtu);
        return ValueTask.CompletedTask;
    }

    /// <summary>设置接口 Metric</summary>
    public static ValueTask SetInterfaceMetricAsync(int interfaceIndex, int metric, CancellationToken ct)
    {
        UpdateRow(interfaceIndex, (ref MIB_IPINTERFACE_ROW row) =>
        {
            // UseAutomaticMetric 为 TRUE 时 SetIpInterfaceEntry 会忽略 Metric。
            row.UseAutomaticMetric = 0;
            row.Metric = (uint)metric;
        });
        return ValueTask.CompletedTask;
    }

    /// <summary>读取接口当前 IPv4 MTU（失败返回 null）</summary>
    public static int? TryGetMtu(int interfaceIndex)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || interfaceIndex <= 0)
            return null;

        var row = CreateRow(interfaceIndex);
        return GetIpInterfaceEntry(ref row) == 0 ? (int)row.NlMtu : null;
    }

    private delegate void RowUpdater(ref MIB_IPINTERFACE_ROW row);

    /// <summary>读取-修改-写回接口配置行</summary>
    private static void UpdateRow(int interfaceIndex, RowUpdater update)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            throw new PlatformNotSupportedException("IP interface configuration is not implemented for this OS yet.");
        }

        var row = CreateRow(interfaceIndex);
        var result = GetIpInterfaceEntry(ref row);
        if (result != 0)
        {
            throw new InvalidOperationException($"GetIpInterfaceEntry failed: {result} (ifIndex={interfaceIndex})");
        }

        update(ref row);

        // IPv4 接口必须把 SitePrefixLength 置 0，否则 SetIpInterfaceEntry 返回 ERROR_INVALID_PARAMETER(87)。
        row.SitePrefixLength = 0;

        result = SetIpInterfaceEntry(ref row);
        if (result != 0)
        {
            throw new InvalidOperationException($"SetIpInterfaceEntry failed: {result} (ifIndex={interfaceIndex})");
        }
    }

    /// <summary>创建 IP 接口配置行</summary>
    private static MIB_IPINTERFACE_ROW CreateRow(int interfaceIndex)
    {
        var row = new MIB_IPINTERFACE_ROW();
        InitializeIpInterfaceEntry(ref row);
        row.Family = AF_INET;
        row.InterfaceLuid = 0;
        row.InterfaceIndex = (uint)Math.Max(interfaceIndex, 0);
        return row;
    }

    /// <summary>IPv4 地址族</summary>
    private const ushort AF_INET = 2;

    [InlineArray(16)]
    private struct ZoneIndexArray
    {
        private uint _element0;
    }

    /// <summary>
    /// IP 接口行结构，严格对应 netioapi.h 的 MIB_IPINTERFACE_ROW（x86/x64 均为 168 字节）。
    /// BOOLEAN 为 1 字节，NL_INTERFACE_OFFLOAD_ROD 为 1 字节位域，ZoneIndices 为 ScopeLevelCount(16) 个 ULONG。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPINTERFACE_ROW
    {
        public ushort Family;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public uint MaxReassemblySize;
        public ulong InterfaceIdentifier;
        public uint MinRouterAdvertisementInterval;
        public uint MaxRouterAdvertisementInterval;
        public byte AdvertisingEnabled;
        public byte ForwardingEnabled;
        public byte WeakHostSend;
        public byte WeakHostReceive;
        public byte UseAutomaticMetric;
        public byte UseNeighborUnreachabilityDetection;
        public byte ManagedAddressConfigurationSupported;
        public byte OtherStatefulConfigurationSupported;
        public byte AdvertiseDefaultRoute;
        public uint RouterDiscoveryBehavior;
        public uint DadTransmits;
        public uint BaseReachableTime;
        public uint RetransmitTime;
        public uint PathMtuDiscoveryTimeout;
        public uint LinkLocalAddressBehavior;
        public uint LinkLocalAddressTimeout;
        public ZoneIndexArray ZoneIndices;
        public uint SitePrefixLength;
        public uint Metric;
        public uint NlMtu;
        public byte Connected;
        public byte SupportsWakeUpPatterns;
        public byte SupportsNeighborDiscovery;
        public byte SupportsRouterDiscovery;
        public uint ReachableTime;
        public byte TransmitOffload;
        public byte ReceiveOffload;
        public byte DisableDefaultRoutes;
    }

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    [DllImport("iphlpapi.dll")]
    private static extern int SetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);
}
