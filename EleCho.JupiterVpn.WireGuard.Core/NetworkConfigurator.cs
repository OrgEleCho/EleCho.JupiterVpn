using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.WireGuard;

internal static class NetworkConfigurator
{
    public sealed class NetworkSnapshot
    {
        public string[]? DnsV4 { get; init; }
        public string[]? DnsV6 { get; init; }
        public string? ConnectionSpecificSuffix { get; init; }
        public int? MtuV4 { get; init; }
        public int? MtuV6 { get; init; }
    }

    public sealed class ApplyRollbackException : AggregateException
    {
        public ApplyRollbackException(
            string message,
            NetworkSnapshot snapshot,
            IEnumerable<Exception> errors)
            : base(message, errors)
        {
            Snapshot = snapshot;
        }

        public NetworkSnapshot Snapshot { get; }
    }

    private static NetworkSnapshot Capture(NetworkInterface networkInterface)
    {
        // 只保存这块网卡自己的静态 DNS 设置（不含 DHCP 下发的），恢复时原样写回；不碰全局设置。
        var interfaceGuid = GetInterfaceGuid(networkInterface);
        var (nameServer4, suffix) = GetDnsSettings(interfaceGuid, ipv6: false);
        var (nameServer6, _) = GetDnsSettings(interfaceGuid, ipv6: true);
        var dns4 = SplitNameServers(nameServer4);
        var dns6 = SplitNameServers(nameServer6);
        var ipProps = networkInterface.GetIPProperties();
        int? mtuV4 = null;
        int? mtuV6 = null;
        try { mtuV4 = ipProps.GetIPv4Properties()?.Mtu; } catch (NetworkInformationException) { }
        try { mtuV6 = ipProps.GetIPv6Properties()?.Mtu; } catch (NetworkInformationException) { }

        return new NetworkSnapshot
        {
            DnsV4 = dns4 is { Length: > 0 } ? dns4 : null,
            DnsV6 = dns6 is { Length: > 0 } ? dns6 : null,
            ConnectionSpecificSuffix = string.IsNullOrWhiteSpace(suffix) ? null : suffix,
            MtuV4 = mtuV4,
            MtuV6 = mtuV6,
        };
    }

    public static void Restore(string adapterName, ulong adapterLuid, NetworkSnapshot? snapshot)
    {
        if (snapshot is null)
            return;

        // 网卡已经不在了就没有要恢复的东西。
        var iface = FindInterface(adapterName, adapterLuid);
        if (iface is null)
            return;

        adapterName = iface.Name;
        var errors = new List<Exception>();

        try
        {
            RestoreDnsServers(iface, snapshot.DnsV4, snapshot.DnsV6);
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException($"Failed to restore DNS servers for '{adapterName}'.", ex));
        }

        try
        {
            RestoreDnsSuffix(iface, snapshot.ConnectionSpecificSuffix);
        }
        catch (Exception ex)
        {
            errors.Add(new InvalidOperationException($"Failed to restore the DNS suffix for '{adapterName}'.", ex));
        }

        if (snapshot.MtuV4 is > 0 and <= ushort.MaxValue)
        {
            try
            { SetMtu(iface, (ushort)snapshot.MtuV4.Value, ipv6: false); }
            catch (Exception ex)
            { errors.Add(new InvalidOperationException($"Failed to restore the IPv4 MTU for '{adapterName}'.", ex)); }
        }

        if (snapshot.MtuV6 is >= MinIpv6Mtu and <= ushort.MaxValue)
        {
            try
            { SetMtu(iface, (ushort)snapshot.MtuV6.Value, ipv6: true); }
            catch (Exception ex)
            { errors.Add(new InvalidOperationException($"Failed to restore the IPv6 MTU for '{adapterName}'.", ex)); }
        }

        if (errors.Count > 0)
            throw new AggregateException($"Network restoration for '{adapterName}' did not complete.", errors);
    }

    public static NetworkSnapshot Apply(string adapterName, ulong adapterLuid, ClientConfig config)
    {
        var iface = WaitForInterface(adapterName, adapterLuid, 5000);
        if (iface is null)
            throw new InvalidOperationException($"Network interface '{adapterName}' not found.");

        var actualName = iface.Name;
        var snapshot = Capture(iface);

        try
        {
            var ipProps = iface.GetIPProperties();
            var ipv4Index = ipProps.GetIPv4Properties()?.Index;
            var ipv6Index = ipProps.GetIPv6Properties()?.Index;

            if (config.Interface?.Addresses is { Length: > 0 })
            {
                foreach (var addr in config.Interface.Addresses)
                    AddAddress(ipv4Index, ipv6Index, addr);
            }

            // 应用 MTU 设置：IPv4 与 IPv6 子接口各自独立，只设 IPv4 会让 IPv6 内层包超过隧道承载能力。
            if (config.Interface?.Mtu > 0)
            {
                SetMtu(iface, config.Interface.Mtu, ipv6: false);
                if (ipv6Index.HasValue && config.Interface.Mtu >= MinIpv6Mtu)
                    SetMtu(iface, config.Interface.Mtu, ipv6: true);
            }

            // 应用路由
            if (config.Peers is { Length: > 0 })
            {
                foreach (var peer in config.Peers)
                {
                    if (peer.AllowedIPs is null) continue;
                    foreach (var cidr in peer.AllowedIPs)
                        AddRoute(ipv4Index, ipv6Index, cidr);
                }
            }

            if (config.Interface?.DNS is { Length: > 0 })
            {
                SetDnsServers(iface, config.Interface.DNS, config.Interface.DnsSearchDomains);
            }

            return snapshot;
        }
        catch (Exception applyException)
        {
            // Apply is multi-step. If any later step fails, remove everything this
            // config may have added and restore the pre-apply interface snapshot.
            var errors = new List<Exception>
            {
                new InvalidOperationException($"Failed to apply network configuration to '{actualName}'.", applyException)
            };
            var rollbackFailed = false;

            try
            { RemoveConfiguredNetwork(actualName, adapterLuid, config); }
            catch (Exception ex)
            {
                rollbackFailed = true;
                errors.Add(new InvalidOperationException($"Failed to roll back addresses/routes for '{actualName}'.", ex));
            }

            try
            { Restore(actualName, adapterLuid, snapshot); }
            catch (Exception ex)
            {
                rollbackFailed = true;
                errors.Add(new InvalidOperationException($"Failed to restore the pre-apply settings for '{actualName}'.", ex));
            }

            if (rollbackFailed)
            {
                throw new ApplyRollbackException(
                    $"Applying network configuration to '{actualName}' failed and rollback did not complete.",
                    snapshot,
                    errors);
            }

            throw new AggregateException($"Applying network configuration to '{actualName}' failed and rollback was attempted.", errors);
        }
    }

    public static void RemoveConfiguredNetwork(string adapterName, ulong adapterLuid, ClientConfig config)
    {
        var iface = WaitForInterface(adapterName, adapterLuid, 2000);

        if (iface is null)
            return;

        var ipProps = iface.GetIPProperties();
        var ipv4Index = ipProps.GetIPv4Properties()?.Index;
        var ipv6Index = ipProps.GetIPv6Properties()?.Index;
        var errors = new List<Exception>();

        if (config.Peers is { Length: > 0 })
        {
            foreach (var peer in config.Peers)
            {
                if (peer.AllowedIPs is null) continue;
                foreach (var cidr in peer.AllowedIPs)
                {
                    try
                    { DeleteRoute(ipv4Index, ipv6Index, cidr); }
                    catch (Exception ex)
                    { errors.Add(new InvalidOperationException($"Failed to remove route '{cidr}' from '{iface.Name}'.", ex)); }
                }
            }
        }

        if (config.Interface?.Addresses is { Length: > 0 })
        {
            foreach (var addr in config.Interface.Addresses)
            {
                try
                { DeleteAddress(ipv4Index, ipv6Index, addr); }
                catch (Exception ex)
                { errors.Add(new InvalidOperationException($"Failed to remove address '{addr}' from '{iface.Name}'.", ex)); }
            }
        }

        if (errors.Count > 0)
            throw new AggregateException($"Removing configured network state from '{iface.Name}' did not complete.", errors);
    }

    private static void SetDnsServers(NetworkInterface iface, string[] dnsServers, string[]? searchDomains = null)
    {
        var v4 = dnsServers
            .Where(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
            .ToArray();
        var v6 = dnsServers
            .Where(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            .ToArray();

        ApplyDnsServers(iface, v4, v6);

        if (searchDomains is { Length: > 0 })
        {
            // IMPORTANT: do not touch global suffix search list.
            // Only set per-interface ConnectionSpecificSuffix.
            SetDnsDomain(GetInterfaceGuid(iface), searchDomains[0]);
        }
    }

    /// <summary>写入网卡的静态 DNS 服务器；某个地址族没有服务器时清空静态设置，交回 DHCP。</summary>
    private static void ApplyDnsServers(NetworkInterface iface, string[] v4, string[] v6)
    {
        var interfaceGuid = GetInterfaceGuid(iface);
        SetNameServers(interfaceGuid, v4, ipv6: false);
        SetNameServers(interfaceGuid, v6, ipv6: true);
    }

    private static void RestoreDnsServers(NetworkInterface iface, string[]? v4, string[]? v6)
    {
        ApplyDnsServers(iface, v4 ?? Array.Empty<string>(), v6 ?? Array.Empty<string>());
    }

    private static void RestoreDnsSuffix(NetworkInterface iface, string? suffix)
    {
        // Empty string clears.
        SetDnsDomain(GetInterfaceGuid(iface), suffix ?? string.Empty);
    }

    private const int MinIpv6Mtu = 1280;

    /// <summary>设置 IPv4 或 IPv6 子接口的 MTU（读-改-写 MIB_IPINTERFACE_ROW）。</summary>
    private static void SetMtu(NetworkInterface iface, ushort mtu, bool ipv6)
    {
        var ipProps = iface.GetIPProperties();
        var index = ipv6 ? ipProps.GetIPv6Properties()?.Index : ipProps.GetIPv4Properties()?.Index;
        if (index is null)
            throw new InvalidOperationException($"{(ipv6 ? "IPv6" : "IPv4")} interface index not available.");

        var row = new MIB_IPINTERFACE_ROW();
        InitializeIpInterfaceEntry(ref row);
        row.Family = ipv6 ? AfInet6 : AfInet;
        row.InterfaceIndex = (uint)index.Value;

        var err = GetIpInterfaceEntry(ref row);
        if (err != 0)
            throw new InvalidOperationException($"GetIpInterfaceEntry failed with error {err}.");

        row.NlMtu = mtu;
        // IPv4 接口必须把 SitePrefixLength 置 0，否则 SetIpInterfaceEntry 返回 ERROR_INVALID_PARAMETER(87)。
        if (!ipv6)
            row.SitePrefixLength = 0;

        err = SetIpInterfaceEntry(ref row);
        if (err != 0)
            throw new InvalidOperationException($"SetIpInterfaceEntry failed with error {err}.");
    }

    private static NetworkInterface? WaitForInterface(string adapterName, ulong adapterLuid, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;

        while (Environment.TickCount64 < deadline)
        {
            var iface = FindInterface(adapterName, adapterLuid);
            if (iface is not null)
                return iface;

            Thread.Sleep(100);
        }

        return FindInterface(adapterName, adapterLuid);
    }

    /// <summary>
    /// 定位 WireGuard 网卡：有 LUID 时按 LUID→接口 GUID 精确匹配，否则只接受名称完全相同的接口。
    /// 不做 Contains 模糊匹配，避免 "Office" 命中 "Office 2"，进而误删其它网卡的路由或重置其 DNS。
    /// </summary>
    private static NetworkInterface? FindInterface(string adapterName, ulong adapterLuid = 0)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces();

        if (adapterLuid != 0)
        {
            if (ConvertInterfaceLuidToGuid(ref adapterLuid, out var interfaceGuid) != 0)
                return null;

            return all.FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == interfaceGuid);
        }

        return all.FirstOrDefault(n => string.Equals(n.Name, adapterName, StringComparison.OrdinalIgnoreCase));
    }

    private static Guid GetInterfaceGuid(NetworkInterface iface)
        => Guid.TryParse(iface.Id, out var guid)
            ? guid
            : throw new InvalidOperationException($"Network interface '{iface.Name}' has no GUID.");

    private static void AddAddress(int? ipv4Index, int? ipv6Index, string cidr)
    {
        var (ip, prefix) = ParseCidr(cidr);
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (!ipv4Index.HasValue)
                throw new InvalidOperationException("IPv4 interface index not available.");
            AddUnicastAddress((uint)ipv4Index.Value, ip, prefix);
        }
        else
        {
            if (!ipv6Index.HasValue)
                throw new InvalidOperationException("IPv6 interface index not available.");
            AddUnicastAddress((uint)ipv6Index.Value, ip, prefix);
        }
    }

    private static void DeleteAddress(int? ipv4Index, int? ipv6Index, string cidr)
    {
        var (ip, prefix) = ParseCidr(cidr);
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (!ipv4Index.HasValue)
                return;
            DeleteUnicastAddress((uint)ipv4Index.Value, ip, prefix);
        }
        else
        {
            if (!ipv6Index.HasValue)
                return;
            DeleteUnicastAddress((uint)ipv6Index.Value, ip, prefix);
        }
    }

    private static void AddRoute(int? ipv4Index, int? ipv6Index, string cidr)
    {
        var (ip, prefix) = ParseCidr(cidr);
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (!ipv4Index.HasValue)
                throw new InvalidOperationException("IPv4 interface index not available.");
            var network = ToNetworkAddress(ip, prefix);
            AddRoute((uint)ipv4Index.Value, network, prefix, IPAddress.Any);
        }
        else
        {
            if (!ipv6Index.HasValue)
                throw new InvalidOperationException("IPv6 interface index not available.");
            var network = ToNetworkAddress(ip, prefix);
            AddRoute((uint)ipv6Index.Value, network, prefix, IPAddress.IPv6Any);
        }
    }

    private static void DeleteRoute(int? ipv4Index, int? ipv6Index, string cidr)
    {
        var (ip, prefix) = ParseCidr(cidr);
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (!ipv4Index.HasValue)
                return;
            var network = ToNetworkAddress(ip, prefix);
            DeleteRoute((uint)ipv4Index.Value, network, prefix, IPAddress.Any);
        }
        else
        {
            if (!ipv6Index.HasValue)
                return;
            var network = ToNetworkAddress(ip, prefix);
            DeleteRoute((uint)ipv6Index.Value, network, prefix, IPAddress.IPv6Any);
        }
    }

    private static (IPAddress ip, int prefix) ParseCidr(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length != 2) throw new ArgumentException("CIDR format required", nameof(cidr));
        var ip = IPAddress.Parse(parts[0]);
        if (!int.TryParse(parts[1], out var prefix))
            throw new ArgumentException("Invalid CIDR prefix", nameof(cidr));
        return (ip, prefix);
    }

    private static IPAddress ToNetworkAddress(IPAddress address, int prefixLength)
    {
        var bytes = address.GetAddressBytes();
        var fullBytes = prefixLength / 8;
        var remainingBits = prefixLength % 8;
        if (remainingBits > 0 && fullBytes < bytes.Length)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            bytes[fullBytes] = (byte)(bytes[fullBytes] & mask);
            for (var i = fullBytes + 1; i < bytes.Length; i++) bytes[i] = 0;
        }
        else
        {
            for (var i = fullBytes; i < bytes.Length; i++) bytes[i] = 0;
        }
        return new IPAddress(bytes);
    }

    private static void AddUnicastAddress(uint interfaceIndex, IPAddress ip, int prefixLength)
    {
        var luid = ConvertInterfaceIndexToLuidChecked(interfaceIndex);

        var row = new MIB_UNICASTIPADDRESS_ROW();
        InitializeUnicastIpAddressEntry(ref row);
        row.InterfaceLuid = luid;
        row.InterfaceIndex = interfaceIndex;
        row.Address = CreateSockaddr(ip);
        row.OnLinkPrefixLength = (byte)prefixLength;
        row.PrefixOrigin = PrefixOrigin.Manual;
        row.SuffixOrigin = SuffixOrigin.Manual;
        row.ValidLifetime = 0xFFFFFFFF;
        row.PreferredLifetime = 0xFFFFFFFF;

        var err = CreateUnicastIpAddressEntry(ref row);
        if (err != 0 && !IsAlreadyExists(err))
            throw new InvalidOperationException($"CreateUnicastIpAddressEntry failed with error {err}.");
    }

    private static void DeleteUnicastAddress(uint interfaceIndex, IPAddress ip, int prefixLength)
    {
        var luid = ConvertInterfaceIndexToLuidChecked(interfaceIndex);

        var row = new MIB_UNICASTIPADDRESS_ROW();
        InitializeUnicastIpAddressEntry(ref row);
        row.InterfaceLuid = luid;
        row.InterfaceIndex = interfaceIndex;
        row.Address = CreateSockaddr(ip);
        row.OnLinkPrefixLength = (byte)prefixLength;

        var err = DeleteUnicastIpAddressEntry(ref row);
        if (err != 0 && !IsNotFound(err))
            throw new InvalidOperationException($"DeleteUnicastIpAddressEntry failed with error {err}.");
    }

    private static void AddRoute(uint interfaceIndex, IPAddress network, int prefixLength, IPAddress nextHop)
    {
        var luid = ConvertInterfaceIndexToLuidChecked(interfaceIndex);

        var row = new MIB_IPFORWARD_ROW2();
        InitializeIpForwardEntry(ref row);
        row.InterfaceLuid = luid;
        row.InterfaceIndex = interfaceIndex;
        row.DestinationPrefix = CreatePrefix(network, prefixLength);
        row.NextHop = CreateSockaddr(nextHop);
        row.Metric = 0;
        row.Protocol = RouteProtocol.NTStatic;
        row.Origin = RouteOrigin.Manual;
        row.ValidLifetime = 0xFFFFFFFF;
        row.PreferredLifetime = 0xFFFFFFFF;

        var err = CreateIpForwardEntry2(ref row);
        if (err != 0 && !IsAlreadyExists(err))
            throw new InvalidOperationException($"CreateIpForwardEntry2 failed with error {err}.");
    }

    private static void DeleteRoute(uint interfaceIndex, IPAddress network, int prefixLength, IPAddress nextHop)
    {
        var luid = ConvertInterfaceIndexToLuidChecked(interfaceIndex);

        var row = new MIB_IPFORWARD_ROW2();
        InitializeIpForwardEntry(ref row);
        row.InterfaceLuid = luid;
        row.InterfaceIndex = interfaceIndex;
        row.DestinationPrefix = CreatePrefix(network, prefixLength);
        row.NextHop = CreateSockaddr(nextHop);

        var err = DeleteIpForwardEntry2(ref row);
        if (err != 0 && !IsNotFound(err))
            throw new InvalidOperationException($"DeleteIpForwardEntry2 failed with error {err}.");
    }

    private static LUID ConvertInterfaceIndexToLuidChecked(uint interfaceIndex)
    {
        var err = ConvertInterfaceIndexToLuid(interfaceIndex, out var luid);
        if (err != 0)
            throw new InvalidOperationException($"ConvertInterfaceIndexToLuid failed with error {err}.");
        return luid;
    }

    private static bool IsAlreadyExists(uint errorCode)
        => errorCode == ErrorAlreadyExists || errorCode == ErrorObjectAlreadyExists;

    private static bool IsNotFound(uint errorCode)
        => errorCode == ErrorFileNotFound || errorCode == ErrorNotFound;

    private static unsafe RawSockaddrInet CreateSockaddr(IPAddress ip)
    {
        var addr = new RawSockaddrInet();
        addr.Family = ip.AddressFamily == AddressFamily.InterNetwork ? (ushort)AddressFamily.InterNetwork : (ushort)AddressFamily.InterNetworkV6;

        var bytes = ip.GetAddressBytes();
        for (var i = 0; i < 26; i++)
            addr.Data[i] = 0;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            // sockaddr_in: family(2) + port(2) + addr(4) + zero(8)
            addr.Data[0] = 0;
            addr.Data[1] = 0;
            addr.Data[2] = bytes[0];
            addr.Data[3] = bytes[1];
            addr.Data[4] = bytes[2];
            addr.Data[5] = bytes[3];
        }
        else
        {
            // sockaddr_in6: family(2) + port(2) + flowinfo(4) + addr(16) + scope_id(4)
            addr.Data[0] = 0;
            addr.Data[1] = 0;
            addr.Data[2] = 0;
            addr.Data[3] = 0;
            addr.Data[4] = 0;
            addr.Data[5] = 0;
            for (var i = 0; i < 16; i++)
                addr.Data[6 + i] = bytes[i];

            var scope = BitConverter.GetBytes((uint)ip.ScopeId);
            addr.Data[22] = scope[0];
            addr.Data[23] = scope[1];
            addr.Data[24] = scope[2];
            addr.Data[25] = scope[3];
        }

        return addr;
    }

    private static IPAddressPrefix CreatePrefix(IPAddress network, int prefixLength)
    {
        var prefix = new IPAddressPrefix
        {
            RawPrefix = CreateSockaddr(network),
            PrefixLength = (byte)prefixLength
        };
        return prefix;
    }

    private enum PrefixOrigin : uint
    {
        Other = 0,
        Manual = 1
    }

    private enum SuffixOrigin : uint
    {
        Other = 0,
        Manual = 1
    }

    private enum RouteOrigin : uint
    {
        Manual = 0
    }

    private enum RouteProtocol : uint
    {
        NTStatic = 10006
    }

    private const uint ErrorAlreadyExists = 183;
    private const uint ErrorObjectAlreadyExists = 5010;
    private const uint ErrorFileNotFound = 2;
    private const uint ErrorNotFound = 1168;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private unsafe struct RawSockaddrInet
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(2)] public fixed byte Data[26];
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private unsafe struct IPAddressPrefix
    {
        [FieldOffset(0)] public RawSockaddrInet RawPrefix;
        [FieldOffset(28)] public byte PrefixLength;
        [FieldOffset(29)] public fixed byte _pad[3];
    }

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private unsafe struct MIB_UNICASTIPADDRESS_ROW
    {
        [FieldOffset(0)] public RawSockaddrInet Address;
        [FieldOffset(32)] public LUID InterfaceLuid;
        [FieldOffset(40)] public uint InterfaceIndex;
        [FieldOffset(44)] public PrefixOrigin PrefixOrigin;
        [FieldOffset(48)] public SuffixOrigin SuffixOrigin;
        [FieldOffset(52)] public uint ValidLifetime;
        [FieldOffset(56)] public uint PreferredLifetime;
        [FieldOffset(60)] public byte OnLinkPrefixLength;
        [FieldOffset(61)] public byte SkipAsSource;
        [FieldOffset(64)] public uint DadState;
        [FieldOffset(68)] public uint ScopeId;
        [FieldOffset(72)] public long CreationTimeStamp;
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private unsafe struct MIB_IPFORWARD_ROW2
    {
        [FieldOffset(0)] public LUID InterfaceLuid;
        [FieldOffset(8)] public uint InterfaceIndex;
        [FieldOffset(12)] public IPAddressPrefix DestinationPrefix;
        [FieldOffset(44)] public RawSockaddrInet NextHop;
        [FieldOffset(72)] public byte SitePrefixLength;
        [FieldOffset(73)] public fixed byte _pad1[3];
        [FieldOffset(76)] public uint ValidLifetime;
        [FieldOffset(80)] public uint PreferredLifetime;
        [FieldOffset(84)] public uint Metric;
        [FieldOffset(88)] public RouteProtocol Protocol;
        [FieldOffset(92)] public byte Loopback;
        [FieldOffset(93)] public byte AutoconfigureAddress;
        [FieldOffset(94)] public byte Publish;
        [FieldOffset(95)] public byte Immortal;
        [FieldOffset(96)] public uint Age;
        [FieldOffset(100)] public RouteOrigin Origin;
    }

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeUnicastIpAddressEntry(ref MIB_UNICASTIPADDRESS_ROW row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint CreateUnicastIpAddressEntry(ref MIB_UNICASTIPADDRESS_ROW row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint DeleteUnicastIpAddressEntry(ref MIB_UNICASTIPADDRESS_ROW row);

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpForwardEntry(ref MIB_IPFORWARD_ROW2 row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint CreateIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint DeleteIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out LUID luid);

    [DllImport("iphlpapi.dll")]
    private static extern uint ConvertInterfaceLuidToGuid(ref ulong interfaceLuid, out Guid interfaceGuid);

    #region DNS settings (iphlpapi, Windows 10 2004+)

    private const uint DnsInterfaceSettingsVersion1 = 1;
    private const ulong DnsSettingIpv6 = 0x0001;
    private const ulong DnsSettingNameServer = 0x0002;
    private const ulong DnsSettingDomain = 0x0020;

    private static readonly char[] NameServerSeparators = [',', ' ', ';'];

    private static string[]? SplitNameServers(string? nameServer)
    {
        var servers = (nameServer ?? string.Empty).Split(NameServerSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return servers.Length > 0 ? servers : null;
    }

    /// <summary>读取网卡的静态 DNS 服务器和连接专用后缀（Domain）。</summary>
    private static (string? NameServer, string? Domain) GetDnsSettings(Guid interfaceGuid, bool ipv6)
    {
        var settings = new DNS_INTERFACE_SETTINGS
        {
            Version = DnsInterfaceSettingsVersion1,
            Flags = ipv6 ? DnsSettingIpv6 : 0,
        };

        var err = CallDnsApi(() => GetInterfaceDnsSettings(interfaceGuid, ref settings));
        if (err != 0)
            throw new InvalidOperationException($"GetInterfaceDnsSettings failed with error {err}.");

        try
        {
            return (Marshal.PtrToStringUni(settings.NameServer), Marshal.PtrToStringUni(settings.Domain));
        }
        finally
        {
            FreeInterfaceDnsSettings(ref settings);
        }
    }

    /// <summary>设置网卡的静态 DNS 服务器；空数组表示清空静态设置。</summary>
    private static void SetNameServers(Guid interfaceGuid, string[] servers, bool ipv6)
        => SetDnsSettings(interfaceGuid, DnsSettingNameServer | (ipv6 ? DnsSettingIpv6 : 0), nameServer: string.Join(',', servers), domain: null);

    /// <summary>设置网卡的连接专用 DNS 后缀；空字符串表示清空。</summary>
    private static void SetDnsDomain(Guid interfaceGuid, string domain)
        => SetDnsSettings(interfaceGuid, DnsSettingDomain, nameServer: null, domain: domain);

    private static void SetDnsSettings(Guid interfaceGuid, ulong flags, string? nameServer, string? domain)
    {
        var nameServerPtr = nameServer is null ? 0 : Marshal.StringToHGlobalUni(nameServer);
        var domainPtr = domain is null ? 0 : Marshal.StringToHGlobalUni(domain);
        try
        {
            var settings = new DNS_INTERFACE_SETTINGS
            {
                Version = DnsInterfaceSettingsVersion1,
                Flags = flags,
                NameServer = nameServerPtr,
                Domain = domainPtr,
            };

            var err = CallDnsApi(() => SetInterfaceDnsSettings(interfaceGuid, ref settings));
            if (err != 0)
                throw new InvalidOperationException($"SetInterfaceDnsSettings failed with error {err}.");
        }
        finally
        {
            if (nameServerPtr != 0) Marshal.FreeHGlobal(nameServerPtr);
            if (domainPtr != 0) Marshal.FreeHGlobal(domainPtr);
        }
    }

    private static uint CallDnsApi(Func<uint> call)
    {
        try
        {
            return call();
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new PlatformNotSupportedException("设置网卡 DNS 需要 Windows 10 2004 (19041) 或更高版本。", ex);
        }
    }

    /// <summary>对应 netioapi.h 的 DNS_INTERFACE_SETTINGS（版本 1）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DNS_INTERFACE_SETTINGS
    {
        public uint Version;
        public ulong Flags;
        public nint Domain;
        public nint NameServer;
        public nint SearchList;
        public uint RegistrationEnabled;
        public uint RegisterAdapterName;
        public uint EnableLLMNR;
        public uint QueryAdapterName;
        public nint ProfileNameServer;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetInterfaceDnsSettings(Guid interfaceGuid, ref DNS_INTERFACE_SETTINGS settings);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetInterfaceDnsSettings(Guid interfaceGuid, ref DNS_INTERFACE_SETTINGS settings);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeInterfaceDnsSettings(ref DNS_INTERFACE_SETTINGS settings);

    #endregion

    #region IP interface (MTU)

    private const ushort AfInet = 2;
    private const ushort AfInet6 = 23;

    [InlineArray(16)]
    private struct ZoneIndexArray
    {
        private uint _element0;
    }

    /// <summary>
    /// 严格对应 netioapi.h 的 MIB_IPINTERFACE_ROW（x86/x64 均为 168 字节），与 SslVpn.Core 的 IpInterfaceManager 相同。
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
    private static extern uint GetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    #endregion
}
