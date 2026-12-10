using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.WireGuard;

public static class WireGuardInterop
{
    public readonly record struct PeerStats(DateTimeOffset LastHandshake, ulong RxBytes, ulong TxBytes);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    public delegate void LoggerCallback(WIREGUARD_LOGGER_LEVEL level, ulong timestamp, [MarshalAs(UnmanagedType.LPWStr)] string message);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern IntPtr WireGuardCreateAdapter([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string tunnelType, IntPtr requestedGuid);

    // Available in official wireguard.dll API; if missing at runtime, callers should catch EntryPointNotFoundException.
    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr WireGuardOpenAdapter([MarshalAs(UnmanagedType.LPWStr)] string name);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern void WireGuardCloseAdapter(IntPtr adapter);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern void WireGuardSetLogger(LoggerCallback logger);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern bool WireGuardSetAdapterState(IntPtr adapter, WIREGUARD_ADAPTER_STATE state);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern bool WireGuardGetAdapterState(IntPtr adapter, out WIREGUARD_ADAPTER_STATE state);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern bool WireGuardSetAdapterLogging(IntPtr adapter, WIREGUARD_ADAPTER_LOG_STATE state);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern bool WireGuardSetConfiguration(IntPtr adapter, IntPtr config, uint bytes);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern bool WireGuardGetConfiguration(IntPtr adapter, IntPtr config, ref uint bytes);

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern uint WireGuardGetRunningDriverVersion();

    [DllImport("wireguard.dll", CallingConvention = CallingConvention.Winapi, SetLastError = true)]
    public static extern void WireGuardGetAdapterLUID(IntPtr adapter, out LUID luid);

    public enum WIREGUARD_LOGGER_LEVEL : int { WIREGUARD_LOG_INFO = 0, WIREGUARD_LOG_WARN = 1, WIREGUARD_LOG_ERR = 2 }
    public enum WIREGUARD_ADAPTER_STATE : int { WIREGUARD_ADAPTER_STATE_DOWN = 0, WIREGUARD_ADAPTER_STATE_UP = 1 }
    public enum ADDRESS_FAMILY : ushort { AF_INET = 2, AF_INET6 = 23 }

    public enum WIREGUARD_ADAPTER_LOG_STATE : int
    {
        WIREGUARD_ADAPTER_LOG_OFF = 0,
        WIREGUARD_ADAPTER_LOG_ON = 1,
        WIREGUARD_ADAPTER_LOG_ON_WITH_PREFIX = 2
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    public const uint WIREGUARD_INTERFACE_HAS_PRIVATE_KEY = 1u << 1;
    public const uint WIREGUARD_INTERFACE_HAS_LISTEN_PORT = 1u << 2;
    public const uint WIREGUARD_INTERFACE_REPLACE_PEERS = 1u << 3;

    public const uint WIREGUARD_PEER_HAS_PUBLIC_KEY = 1u << 0;
    public const uint WIREGUARD_PEER_HAS_PRESHARED_KEY = 1u << 1;
    public const uint WIREGUARD_PEER_HAS_PERSISTENT_KEEPALIVE = 1u << 2;
    public const uint WIREGUARD_PEER_HAS_ENDPOINT = 1u << 3;
    public const uint WIREGUARD_PEER_REPLACE_ALLOWED_IPS = 1u << 5;

    [StructLayout(LayoutKind.Sequential, Pack = 8, Size = 80)]
    public unsafe struct WIREGUARD_INTERFACE_NATIVE
    {
        public uint Flags;
        public ushort ListenPort;
        public fixed byte PrivateKey[32];
        public fixed byte PublicKey[32];
        public uint PeersCount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public unsafe struct SOCKADDR_IN
    {
        public short sin_family;
        public ushort sin_port;
        public fixed byte sin_addr[4];
        public fixed byte sin_zero[8];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public unsafe struct SOCKADDR_IN6
    {
        public short sin6_family;
        public ushort sin6_port;
        public uint sin6_flowinfo;
        public fixed byte sin6_addr[16];
        public uint sin6_scope_id;
    }

    [StructLayout(LayoutKind.Explicit, Pack = 1, Size = 28)]
    public struct SOCKADDR_INET
    {
        [FieldOffset(0)] public SOCKADDR_IN Ipv4;
        [FieldOffset(0)] public SOCKADDR_IN6 Ipv6;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8, Size = 24)]
    public unsafe struct WIREGUARD_ALLOWED_IP_NATIVE
    {
        public fixed byte Address[16];
        public ADDRESS_FAMILY AddressFamily;
        public byte Cidr;
        public fixed byte _pad[5];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8, Size = 136)]
    public unsafe struct WIREGUARD_PEER_NATIVE
    {
        public uint Flags;
        public uint Reserved;
        public fixed byte PublicKey[32];
        public fixed byte PresharedKey[32];
        public ushort PersistentKeepalive;
        public fixed byte _pad[2];
        public SOCKADDR_INET Endpoint;
        public ulong TxBytes;
        public ulong RxBytes;
        public ulong LastHandshake;
        public uint AllowedIPsCount;
    }

    private const int SizeInterface = 80;
    private const int SizePeer = 136;
    private const int SizeAllowedIp = 24;

    public static unsafe IntPtr BuildConfig(ClientConfig cfg)
    {
        var peersCount = cfg.Peers?.Length ?? 0;
        var total = SizeInterface;
        for (var i = 0; i < peersCount; ++i)
        {
            var allowed = cfg.Peers![i].AllowedIPs?.Length ?? 0;
            total += SizePeer + allowed * SizeAllowedIp;
        }

        var mem = (IntPtr)NativeMemory.AllocZeroed((nuint)total);

        var ifPtr = (WIREGUARD_INTERFACE_NATIVE*)mem;
        ifPtr->Flags = WIREGUARD_INTERFACE_REPLACE_PEERS;
        ifPtr->ListenPort = cfg.Interface?.ListenPort ?? 0;
        ifPtr->PeersCount = (uint)peersCount;

        var privateKey = DecodeKeyBase64(cfg.Interface!.PrivateKey!, 32);
        fixed (byte* pPrivate = privateKey)
        {
            Buffer.MemoryCopy(pPrivate, ifPtr->PrivateKey, 32, 32);
        }

        if (cfg.Interface?.PrivateKey != null)
            ifPtr->Flags |= WIREGUARD_INTERFACE_HAS_PRIVATE_KEY;
        if (cfg.Interface?.ListenPort != null)
            ifPtr->Flags |= WIREGUARD_INTERFACE_HAS_LISTEN_PORT;

        var peerPtr = (byte*)mem + SizeInterface;
        for (var i = 0; i < peersCount; ++i)
        {
            var item = cfg.Peers![i];
            var peer = (WIREGUARD_PEER_NATIVE*)peerPtr;

            peer->Flags = WIREGUARD_PEER_HAS_PUBLIC_KEY | WIREGUARD_PEER_REPLACE_ALLOWED_IPS;
            peer->Reserved = 0;
            peer->PersistentKeepalive = item.PersistentKeepalive ?? 0;
            peer->TxBytes = 0;
            peer->RxBytes = 0;
            peer->LastHandshake = 0;
            peer->AllowedIPsCount = (uint)(item.AllowedIPs?.Length ?? 0);

            var pubKey = DecodeKeyBase64(item.PublicKey ?? throw new Exception("Peer.PublicKey required"), 32);
            fixed (byte* pPub = pubKey)
            {
                Buffer.MemoryCopy(pPub, peer->PublicKey, 32, 32);
            }

            if (!string.IsNullOrWhiteSpace(item.PresharedKey))
            {
                peer->Flags |= WIREGUARD_PEER_HAS_PRESHARED_KEY;
                var psk = DecodeKeyBase64(item.PresharedKey, 32);
                fixed (byte* pPsk = psk)
                {
                    Buffer.MemoryCopy(pPsk, peer->PresharedKey, 32, 32);
                }
            }
            if (item.PersistentKeepalive.HasValue)
                peer->Flags |= WIREGUARD_PEER_HAS_PERSISTENT_KEEPALIVE;

            if (!string.IsNullOrWhiteSpace(item.Endpoint))
            {
                peer->Flags |= WIREGUARD_PEER_HAS_ENDPOINT;
                var (ip, port) = ParseEndpoint(item.Endpoint!);
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    peer->Endpoint.Ipv4.sin_family = (short)AddressFamily.InterNetwork;
                    peer->Endpoint.Ipv4.sin_port = htons(port);
                    var addrBytes = ip.GetAddressBytes();
                    fixed (byte* pAddr = addrBytes)
                    {
                        Buffer.MemoryCopy(pAddr, peer->Endpoint.Ipv4.sin_addr, 4, 4);
                    }
                }
                else
                {
                    peer->Endpoint.Ipv6.sin6_family = (short)AddressFamily.InterNetworkV6;
                    peer->Endpoint.Ipv6.sin6_port = htons(port);
                    peer->Endpoint.Ipv6.sin6_flowinfo = 0;
                    var addrBytes = ip.GetAddressBytes();
                    fixed (byte* pAddr = addrBytes)
                    {
                        Buffer.MemoryCopy(pAddr, peer->Endpoint.Ipv6.sin6_addr, 16, 16);
                    }
                    peer->Endpoint.Ipv6.sin6_scope_id = (uint)ip.ScopeId;
                }
            }

            var allowedIPsCount = item.AllowedIPs?.Length ?? 0;
            var ipPtr = peerPtr + SizePeer;
            for (var j = 0; j < allowedIPsCount; ++j)
            {
                var allowedIpPtr = (WIREGUARD_ALLOWED_IP_NATIVE*)(ipPtr + j * SizeAllowedIp);
                var cidr = item.AllowedIPs![j];
                var (ip, prefixLen) = ParseCidr(cidr);

                var addrBytes = ip.GetAddressBytes();
                fixed (byte* pAddr = addrBytes)
                {
                    Buffer.MemoryCopy(pAddr, allowedIpPtr->Address, addrBytes.Length, addrBytes.Length);
                }

                allowedIpPtr->AddressFamily = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ?
                    ADDRESS_FAMILY.AF_INET : ADDRESS_FAMILY.AF_INET6;
                allowedIpPtr->Cidr = (byte)prefixLen;
            }

            peerPtr += SizePeer + allowedIPsCount * SizeAllowedIp;
        }

        return mem;
    }

    public static unsafe void FreeConfig(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero)
            return;

        NativeMemory.Free((void*)ptr);
    }

    public static int TotalConfigSize(ClientConfig cfg)
    {
        var peersCount = cfg.Peers?.Length ?? 0;
        var total = SizeInterface;
        for (var i = 0; i < peersCount; ++i)
            total += SizePeer + (cfg.Peers![i].AllowedIPs?.Length ?? 0) * SizeAllowedIp;
        return total;
    }

    private static unsafe bool TryGetHandshake(IntPtr adapter, ClientConfig cfg, out DateTimeOffset lastHandshake, out ulong rx, out ulong tx)
    {
        lastHandshake = DateTimeOffset.MinValue;
        rx = tx = 0;
        uint bytes = (uint)TotalConfigSize(cfg);
        byte* mem = stackalloc byte[(int)bytes];
        var dataPtr = (IntPtr)mem;
        if (!WireGuardGetConfiguration(adapter, (IntPtr)mem, ref bytes))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == 234)
            {
                // bytes 已被 API 更新为所需大小，可能超出栈安全范围，使用堆分配
                var heapMem = Marshal.AllocHGlobal((int)bytes);
                try
                {
                    if (!WireGuardGetConfiguration(adapter, heapMem, ref bytes))
                        return false;
                    dataPtr = heapMem;

                    var peerPtr2 = (WIREGUARD_PEER_NATIVE*)(dataPtr + SizeInterface);
                    var raw2 = peerPtr2->LastHandshake;
                    if (raw2 == 0)
                        lastHandshake = DateTimeOffset.MinValue;
                    else
                    {
                        var dt2 = DateTime.FromFileTimeUtc((long)raw2);
                        lastHandshake = new DateTimeOffset(dt2);
                    }
                    rx = peerPtr2->RxBytes;
                    tx = peerPtr2->TxBytes;
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(heapMem);
                }
            }
            else
            {
                return false;
            }
        }

        var peerPtr = (WIREGUARD_PEER_NATIVE*)(dataPtr + SizeInterface);
        var raw = peerPtr->LastHandshake;
        if (raw == 0)
            lastHandshake = DateTimeOffset.MinValue;
        else
        {
            var dt = DateTime.FromFileTimeUtc((long)raw);
            lastHandshake = new DateTimeOffset(dt);
        }
        rx = peerPtr->RxBytes;
        tx = peerPtr->TxBytes;

        return true;
    }

    public static PeerStats GetPeerStats(IntPtr adapter, ClientConfig cfg)
    {
        if (!TryGetHandshake(adapter, cfg, out var lastHandshake, out var rx, out var tx))
            return new PeerStats(DateTimeOffset.MinValue, 0, 0);
        return new PeerStats(lastHandshake, rx, tx);
    }

    private static byte[] DecodeKeyBase64(string base64, int expectedLen)
    {
        var b = Convert.FromBase64String(base64);
        if (b.Length != expectedLen) throw new Exception($"Key must decode to {expectedLen} bytes");
        return b;
    }

    private static (IPAddress, int) ParseCidr(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length != 2) throw new Exception("AllowedIPs must be CIDR format");
        var ip = IPAddress.Parse(parts[0]);
        var plen = int.Parse(parts[1]);
        return (ip, plen);
    }

    private static (IPAddress ip, ushort port) ParseEndpoint(string endpoint)
    {
        string host;
        string portStr;

        if (endpoint.StartsWith('['))
        {
            var idx = endpoint.IndexOf(']');
            if (idx < 0 || idx + 2 > endpoint.Length || endpoint[idx + 1] != ':')
                throw new Exception("Endpoint format invalid. Use [v6]:port for IPv6.");
            host = endpoint[1..idx];
            portStr = endpoint[(idx + 2)..];
        }
        else
        {
            var idx = endpoint.LastIndexOf(':');
            if (idx <= 0) throw new Exception("Endpoint must be host:port");
            host = endpoint[..idx];
            portStr = endpoint[(idx + 1)..];
        }

        if (!ushort.TryParse(portStr, out var port))
            throw new Exception("Endpoint port invalid");

        if (!IPAddress.TryParse(host, out var ip))
        {
            var addrs = Dns.GetHostAddresses(host);
            if (addrs.Length == 0) throw new Exception("Unable to resolve endpoint host");
            // 优先 IPv4：系统常有 AAAA 记录但无 IPv6 默认路由，取 addrs[0] 可能拿到不可达的 IPv6。
            ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs[0];
        }

        return (ip, port);
    }

    private static ushort htons(ushort v) => (ushort)IPAddress.HostToNetworkOrder((short)v);
}
