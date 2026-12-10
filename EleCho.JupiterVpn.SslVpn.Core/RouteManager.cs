using System.Net;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// 路由管理（使用系统 API，不依赖命令行）。
/// </summary>
public static class RouteManager
{
    private const int ErrorAlreadyExists = 183;
    private const int ErrorObjectAlreadyExists = 5010;
    private const int ErrorNotFound = 1168;

    /// <summary>添加路由</summary>
    public static ValueTask AddRouteAsync(string network, string netmask, string gateway, int ifIndex, CancellationToken ct = default)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            throw new PlatformNotSupportedException("Route management is not implemented for this OS yet.");
        }

        return WindowsRouteManager.AddRouteAsync(network, netmask, gateway, ifIndex);
    }

    /// <summary>删除路由</summary>
    public static ValueTask RemoveRouteAsync(string network, string netmask, string gateway, int ifIndex, CancellationToken ct = default)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            throw new PlatformNotSupportedException("Route management is not implemented for this OS yet.");
        }

        return WindowsRouteManager.RemoveRouteAsync(network, netmask, gateway, ifIndex);
    }

    /// <summary>Windows 路由实现</summary>
    private static class WindowsRouteManager
    {
        /// <summary>添加路由（Windows）</summary>
        public static ValueTask AddRouteAsync(string network, string netmask, string gateway, int ifIndex)
        {
            var row = CreateRow(network, netmask, gateway, ifIndex);
            int result = CreateIpForwardEntry(ref row);
            if (result is ErrorAlreadyExists or ErrorObjectAlreadyExists)
                return ValueTask.CompletedTask;

            if (result != 0)
            {
                throw new InvalidOperationException($"CreateIpForwardEntry failed: {result}");
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>删除路由（Windows）</summary>
        public static ValueTask RemoveRouteAsync(string network, string netmask, string gateway, int ifIndex)
        {
            var row = CreateRow(network, netmask, gateway, ifIndex);
            int result = DeleteIpForwardEntry(ref row);
            if (result == ErrorNotFound)
                return ValueTask.CompletedTask;

            if (result != 0)
            {
                throw new InvalidOperationException($"DeleteIpForwardEntry failed: {result}");
            }

            return ValueTask.CompletedTask;
        }

        /// <summary>构造路由结构</summary>
        private static MIB_IPFORWARDROW CreateRow(string network, string netmask, string gateway, int ifIndex)
        {
            var isOnLink = string.IsNullOrWhiteSpace(gateway) || gateway == "0.0.0.0";

            return new MIB_IPFORWARDROW
            {
                dwForwardDest = ToIPv4(IPAddress.Parse(network)),
                dwForwardMask = ToIPv4(IPAddress.Parse(netmask)),
                dwForwardPolicy = 0,
                dwForwardNextHop = ToIPv4(IPAddress.Parse(isOnLink ? "0.0.0.0" : gateway)),
                dwForwardIfIndex = (uint)Math.Max(ifIndex, 0),
                dwForwardType = isOnLink ? 3u : 4u, // direct/on-link or indirect
                dwForwardProto = 3, // netmgmt
                dwForwardAge = 0,
                dwForwardNextHopAS = 0,
                // On Windows Vista+ Metric1 is the combined route+interface metric and must be >= interface metric.
                // Specific VPN routes still win by prefix length; use a safe value instead of 1 to avoid ERROR_BAD_ARGUMENTS(160).
                dwForwardMetric1 = 256,
                dwForwardMetric2 = uint.MaxValue,
                dwForwardMetric3 = uint.MaxValue,
                dwForwardMetric4 = uint.MaxValue,
                dwForwardMetric5 = uint.MaxValue
            };
        }

        /// <summary>IPv4 转 UInt32</summary>
        private static uint ToIPv4(IPAddress ip)
        {
            var bytes = ip.GetAddressBytes();
            return BitConverter.ToUInt32(bytes, 0);
        }

        [StructLayout(LayoutKind.Sequential)]
        /// <summary>路由表结构</summary>
        private struct MIB_IPFORWARDROW
        {
            public uint dwForwardDest;
            public uint dwForwardMask;
            public uint dwForwardPolicy;
            public uint dwForwardNextHop;
            public uint dwForwardIfIndex;
            public uint dwForwardType;
            public uint dwForwardProto;
            public uint dwForwardAge;
            public uint dwForwardNextHopAS;
            public uint dwForwardMetric1;
            public uint dwForwardMetric2;
            public uint dwForwardMetric3;
            public uint dwForwardMetric4;
            public uint dwForwardMetric5;
        }

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int CreateIpForwardEntry(ref MIB_IPFORWARDROW row);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int DeleteIpForwardEntry(ref MIB_IPFORWARDROW row);
    }
}
