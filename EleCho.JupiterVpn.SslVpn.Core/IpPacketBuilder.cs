// EleCho.JupiterVpn.SslVpn.Core - IP 包构建器
// 高性能 ICMP/TCP/UDP 包构建

using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Runtime.CompilerServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// 高性能 IP 包构建器
/// </summary>
public static class IpPacketBuilder
{
    /// <summary>
    /// 构建 ICMP Echo Request 包
    /// </summary>
    public static byte[] BuildIcmpEchoRequest(string srcIp, string dstIp, ushort sequence, ushort identifier = 0x1234)
    {
        // IP Header (20) + ICMP Header (8) = 28 bytes
        var packet = new byte[28];
        var span = packet.AsSpan();

        // IP Header
        BuildIpHeader(span[..20], srcIp, dstIp, 1, 28); // Protocol 1 = ICMP

        // ICMP Header
        span[20] = 8;  // Type: Echo Request
        span[21] = 0;  // Code
        // [22-23] Checksum (calculate later)
        BinaryPrimitives.WriteUInt16BigEndian(span[24..], identifier);
        BinaryPrimitives.WriteUInt16BigEndian(span[26..], sequence);

        // Calculate ICMP Checksum
        ushort icmpChecksum = CalculateChecksum(span[20..]);
        BinaryPrimitives.WriteUInt16BigEndian(span[22..], icmpChecksum);

        return packet;
    }

    /// <summary>
    /// 构建 TCP SYN 包
    /// </summary>
    public static byte[] BuildTcpSyn(string srcIp, string dstIp, ushort srcPort, ushort dstPort, uint seqNum)
    {
        // IP Header (20) + TCP Header (20) = 40 bytes
        var packet = new byte[40];
        var span = packet.AsSpan();

        // IP Header
        BuildIpHeader(span[..20], srcIp, dstIp, 6, 40); // Protocol 6 = TCP

        // TCP Header
        BinaryPrimitives.WriteUInt16BigEndian(span[20..], srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(span[22..], dstPort);
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], seqNum);
        BinaryPrimitives.WriteUInt32BigEndian(span[28..], 0); // ACK = 0
        span[32] = 0x50; // Data offset = 5 (20 bytes)
        span[33] = 0x02; // Flags: SYN
        BinaryPrimitives.WriteUInt16BigEndian(span[34..], 65535); // Window
        // [36-37] Checksum
        // [38-39] Urgent pointer = 0

        // TCP Checksum (with pseudo header)
        ushort tcpChecksum = CalculateTcpChecksum(srcIp, dstIp, span[20..]);
        BinaryPrimitives.WriteUInt16BigEndian(span[36..], tcpChecksum);

        return packet;
    }

    /// <summary>
    /// 构建 TCP 数据包
    /// </summary>
    public static byte[] BuildTcpPacket(
        string srcIp, string dstIp,
        ushort srcPort, ushort dstPort,
        uint seqNum, uint ackNum,
        byte flags, ReadOnlySpan<byte> payload)
    {
        // IP Header (20) + TCP Header (20) + Payload
        int totalLen = 40 + payload.Length;
        var packet = new byte[totalLen];
        var span = packet.AsSpan();

        // IP Header
        BuildIpHeader(span[..20], srcIp, dstIp, 6, (ushort)totalLen);

        // TCP Header
        BinaryPrimitives.WriteUInt16BigEndian(span[20..], srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(span[22..], dstPort);
        BinaryPrimitives.WriteUInt32BigEndian(span[24..], seqNum);
        BinaryPrimitives.WriteUInt32BigEndian(span[28..], ackNum);
        span[32] = 0x50; // Data offset = 5
        span[33] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(span[34..], 65535); // Window

        // Payload
        if (!payload.IsEmpty)
        {
            payload.CopyTo(span[40..]);
        }

        // TCP Checksum
        ushort tcpChecksum = CalculateTcpChecksum(srcIp, dstIp, span[20..]);
        BinaryPrimitives.WriteUInt16BigEndian(span[36..], tcpChecksum);

        return packet;
    }

    /// <summary>
    /// 构建 UDP 数据包
    /// </summary>
    public static byte[] BuildUdpPacket(
        string srcIp, string dstIp,
        ushort srcPort, ushort dstPort,
        ReadOnlySpan<byte> payload)
    {
        // IP Header (20) + UDP Header (8) + Payload
        int totalLen = 28 + payload.Length;
        var packet = new byte[totalLen];
        var span = packet.AsSpan();

        // IP Header
        BuildIpHeader(span[..20], srcIp, dstIp, 17, (ushort)totalLen); // Protocol 17 = UDP

        // UDP Header
        BinaryPrimitives.WriteUInt16BigEndian(span[20..], srcPort);
        BinaryPrimitives.WriteUInt16BigEndian(span[22..], dstPort);
        BinaryPrimitives.WriteUInt16BigEndian(span[24..], (ushort)(8 + payload.Length));
        // [26-27] Checksum (optional, set to 0)

        // Payload
        if (!payload.IsEmpty)
        {
            payload.CopyTo(span[28..]);
        }

        return packet;
    }

    /// <summary>
    /// 构建 IP 头
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    /// <summary>构建 IPv4 头部</summary>
    private static void BuildIpHeader(Span<byte> header, string srcIp, string dstIp, byte protocol, ushort totalLength)
    {
        header[0] = 0x45; // Version 4, IHL 5
        header[1] = 0x00; // TOS
        BinaryPrimitives.WriteUInt16BigEndian(header[2..], totalLength);
        BinaryPrimitives.WriteUInt16BigEndian(header[4..], (ushort)(DateTime.Now.Ticks & 0xFFFF)); // ID
        header[6] = 0x40; // Flags: Don't Fragment
        header[7] = 0x00;
        header[8] = 0x80; // TTL = 128
        header[9] = protocol;
        // [10-11] Checksum (calculate later)

        IPAddress.Parse(srcIp).GetAddressBytes().CopyTo(header[12..]);
        IPAddress.Parse(dstIp).GetAddressBytes().CopyTo(header[16..]);

        // IP Checksum
        ushort checksum = CalculateChecksum(header);
        BinaryPrimitives.WriteUInt16BigEndian(header[10..], checksum);
    }

    /// <summary>
    /// 计算 Internet 校验和
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort CalculateChecksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;

        // 16-bit words
        for (; i + 1 < data.Length; i += 2)
        {
            sum += (uint)((data[i] << 8) | data[i + 1]);
        }

        // Odd byte
        if (i < data.Length)
        {
            sum += (uint)(data[i] << 8);
        }

        // Fold 32-bit sum to 16 bits
        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    /// <summary>
    /// 计算 TCP 校验和 (包含伪头)
    /// </summary>
    /// <summary>计算 TCP 校验和（含伪首部）</summary>
    private static ushort CalculateTcpChecksum(string srcIp, string dstIp, ReadOnlySpan<byte> tcpSegment)
    {
        var srcBytes = IPAddress.Parse(srcIp).GetAddressBytes();
        var dstBytes = IPAddress.Parse(dstIp).GetAddressBytes();

        // 伪头 + TCP 段
        int pseudoLen = 12 + tcpSegment.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(pseudoLen);
        try
        {
            var span = buffer.AsSpan(0, pseudoLen);
            
            srcBytes.CopyTo(span);
            dstBytes.CopyTo(span[4..]);
            span[8] = 0;
            span[9] = 6; // Protocol TCP
            BinaryPrimitives.WriteUInt16BigEndian(span[10..], (ushort)tcpSegment.Length);
            tcpSegment.CopyTo(span[12..]);

            return CalculateChecksum(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 解析 IP 头
    /// </summary>
    public static (string srcIp, string dstIp, byte protocol, int headerLen, int totalLen) ParseIpHeader(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 20) return default;

        int headerLen = (packet[0] & 0x0F) * 4;
        int totalLen = BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
        byte protocol = packet[9];
        
        var srcIp = new IPAddress(packet[12..16]).ToString();
        var dstIp = new IPAddress(packet[16..20]).ToString();

        return (srcIp, dstIp, protocol, headerLen, totalLen);
    }

    /// <summary>
    /// 解析 ICMP Echo Reply
    /// </summary>
    public static (byte type, byte code, ushort id, ushort seq) ParseIcmpHeader(ReadOnlySpan<byte> icmpData)
    {
        if (icmpData.Length < 8) return default;

        return (
            icmpData[0],
            icmpData[1],
            BinaryPrimitives.ReadUInt16BigEndian(icmpData[4..]),
            BinaryPrimitives.ReadUInt16BigEndian(icmpData[6..])
        );
    }

    /// <summary>
    /// 解析 TCP 头
    /// </summary>
    public static (ushort srcPort, ushort dstPort, uint seq, uint ack, byte flags) ParseTcpHeader(ReadOnlySpan<byte> tcpData)
    {
        if (tcpData.Length < 20) return default;

        return (
            BinaryPrimitives.ReadUInt16BigEndian(tcpData),
            BinaryPrimitives.ReadUInt16BigEndian(tcpData[2..]),
            BinaryPrimitives.ReadUInt32BigEndian(tcpData[4..]),
            BinaryPrimitives.ReadUInt32BigEndian(tcpData[8..]),
            tcpData[13]
        );
    }
}

/// <summary>
/// TCP 标志位
/// </summary>
public static class TcpFlags
{
    /// <summary>FIN</summary>
    public const byte FIN = 0x01;
    /// <summary>SYN</summary>
    public const byte SYN = 0x02;
    /// <summary>RST</summary>
    public const byte RST = 0x04;
    /// <summary>PSH</summary>
    public const byte PSH = 0x08;
    /// <summary>ACK</summary>
    public const byte ACK = 0x10;
    /// <summary>URG</summary>
    public const byte URG = 0x20;
    /// <summary>SYN+ACK</summary>
    public const byte SYN_ACK = SYN | ACK;
    /// <summary>FIN+ACK</summary>
    public const byte FIN_ACK = FIN | ACK;
    /// <summary>PSH+ACK</summary>
    public const byte PSH_ACK = PSH | ACK;
}
