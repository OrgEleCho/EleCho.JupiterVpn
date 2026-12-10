using System.Net;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// Windows 单播 IP 地址管理（直接调用 netioapi/iphlpapi）。
/// </summary>
internal static class UnicastAddressManager
{
    private const ushort AF_INET = 2;
    private const uint IpPrefixOriginManual = 1;
    private const uint IpSuffixOriginManual = 1;
    private const uint IpDadStatePreferred = 4;
    private const int ErrorObjectAlreadyExists = 5010;

    public static async ValueTask<bool> SetIpv4AddressAsync(int interfaceIndex, string ipAddress, string netmask, CancellationToken ct = default)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException("Unicast IP address configuration is only implemented for Windows.");

        if (interfaceIndex <= 0)
            throw new ArgumentOutOfRangeException(nameof(interfaceIndex));

        ct.ThrowIfCancellationRequested();

        // 先清理该接口上的所有 IPv4 单播地址，避免前一次失败/崩溃留下脏状态。
        await RemoveAllIpv4AddressesAsync(interfaceIndex, ct);

        if (!TryBuildRow(interfaceIndex, ipAddress, netmask, out var row))
            throw new InvalidOperationException($"Invalid IPv4 address or netmask: {ipAddress}/{netmask}");

        var result = CreateUnicastIpAddressEntry(ref row);
        if (result == 0 || result == ErrorObjectAlreadyExists)
            return true;

        throw new InvalidOperationException($"CreateUnicastIpAddressEntry failed: {result}");
    }

    public static async ValueTask RemoveAllIpv4AddressesAsync(int interfaceIndex, CancellationToken ct = default)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || interfaceIndex <= 0)
            return;

        ct.ThrowIfCancellationRequested();

        IntPtr tablePtr = IntPtr.Zero;
        var status = GetUnicastIpAddressTable(AF_INET, out tablePtr);
        if (status != 0 || tablePtr == IntPtr.Zero)
            return;

        try
        {
            var numEntries = (uint)Marshal.ReadInt32(tablePtr);
            var tableOffset = Marshal.OffsetOf<MIB_UNICASTIPADDRESS_TABLE>(nameof(MIB_UNICASTIPADDRESS_TABLE.Table)).ToInt32();
            var rowSize = Marshal.SizeOf<MIB_UNICASTIPADDRESS_ROW>();

            for (uint i = 0; i < numEntries; i++)
            {
                ct.ThrowIfCancellationRequested();

                var rowPtr = IntPtr.Add(tablePtr, tableOffset + (int)i * rowSize);
                var row = Marshal.PtrToStructure<MIB_UNICASTIPADDRESS_ROW>(rowPtr);
                if (row.InterfaceIndex == (uint)interfaceIndex)
                {
                    try
                    {
                        DeleteUnicastIpAddressEntry(ref row);
                    }
                    catch
                    {
                        // ignore and continue cleaning other rows
                    }
                }
            }
        }
        finally
        {
            FreeMibTable(tablePtr);
        }
    }

    private static bool TryBuildRow(int interfaceIndex, string ipAddress, string netmask, out MIB_UNICASTIPADDRESS_ROW row)
    {
        row = default;

        if (!IPAddress.TryParse(ipAddress, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;

        var prefixLength = NetmaskToPrefixLength(netmask);
        if (prefixLength < 0 || prefixLength > 32)
            return false;

        InitializeUnicastIpAddressEntry(ref row);
        var ipBytes = ip.GetAddressBytes();

        row.Address = default;
        row.Address.Ipv4.sin_family = AF_INET;
        row.Address.Ipv4.sin_port = 0;
        row.Address.Ipv4.sin_addr = BitConverter.ToUInt32(ipBytes, 0);
        row.Address.Ipv4.sin_zero = 0;

        row.InterfaceLuid = 0;
        row.InterfaceIndex = (uint)interfaceIndex;
        row.PrefixOrigin = IpPrefixOriginManual;
        row.SuffixOrigin = IpSuffixOriginManual;
        row.ValidLifetime = uint.MaxValue;
        row.PreferredLifetime = uint.MaxValue;
        row.OnLinkPrefixLength = (byte)prefixLength;
        row.SkipAsSource = 0;
        row.DadState = IpDadStatePreferred;
        row.ScopeId = 0;
        row.CreationTimeStamp = 0;

        return true;
    }

    private static int NetmaskToPrefixLength(string netmask)
    {
        var parts = netmask.Split('.');
        if (parts.Length != 4) return -1;

        uint mask = (uint)(
            byte.Parse(parts[0]) << 24 |
            byte.Parse(parts[1]) << 16 |
            byte.Parse(parts[2]) << 8 |
            byte.Parse(parts[3]));

        int length = 0;
        while ((mask & 0x80000000) != 0)
        {
            length++;
            mask <<= 1;
        }

        return length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SOCKADDR_IN
    {
        public ushort sin_family;
        public ushort sin_port;
        public uint sin_addr;
        public ulong sin_zero;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct SOCKADDR_INET
    {
        [FieldOffset(0)] public SOCKADDR_IN Ipv4;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UNICASTIPADDRESS_ROW
    {
        public SOCKADDR_INET Address;
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public uint PrefixOrigin;
        public uint SuffixOrigin;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public byte OnLinkPrefixLength;
        public byte SkipAsSource;
        public uint DadState;
        public uint ScopeId;
        public long CreationTimeStamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UNICASTIPADDRESS_TABLE
    {
        public uint NumEntries;
        public MIB_UNICASTIPADDRESS_ROW Table;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern void InitializeUnicastIpAddressEntry(ref MIB_UNICASTIPADDRESS_ROW row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int CreateUnicastIpAddressEntry(ref MIB_UNICASTIPADDRESS_ROW row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int DeleteUnicastIpAddressEntry(ref MIB_UNICASTIPADDRESS_ROW row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int GetUnicastIpAddressTable(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr memory);
}