using System.Buffers;
using System.Buffers.Binary;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// 链路读写泵：从 TUN 读取数据并转发到 UDP 隧道。
/// </summary>
public sealed class VpnLinkPump : IAsyncDisposable
{
    private const int ReadPollTimeoutMs = 100;

    // TUN 设备链路。
    private readonly IVpnLink _link;
    // UDP 隧道。
    private readonly VpnUdpTunnel _udpTunnel;
    // 配置。
    private readonly VpnConfig _config;
    // 日志输出。
    private readonly Action<string>? _log;
    // 取消源。
    private CancellationTokenSource? _cts;
    // 后台任务。
    private Task? _task;
    // 读取包数。
    private long _readPackets;
    // 读取字节数。
    private long _readBytes;

    /// <summary>累计读取包数（用于统计/调试）。</summary>
    public long ReadPackets => Interlocked.Read(ref _readPackets);

    /// <summary>累计读取字节数。</summary>
    public long ReadBytes => Interlocked.Read(ref _readBytes);

    /// <summary>网卡异常事件（如网卡被禁用/移除导致持续读取失败）。</summary>
    public event EventHandler? AdapterError;

    /// <summary>创建链路泵。</summary>
    public VpnLinkPump(IVpnLink link, VpnUdpTunnel udpTunnel, VpnConfig config, byte[]? gatewayIp, Action<string>? log)
    {
        _link = link;
        _udpTunnel = udpTunnel;
        _config = config;
        _log = log;
        // gatewayIp 参数保留兼容性但不再使用（TAP ARP 已移除）
    }

    /// <summary>启动链路读写泵。</summary>
    public void Start()
    {
        _cts = new CancellationTokenSource();
        _task = Task.Factory.StartNew(
            () => PumpAsync(_cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>停止链路读写泵。</summary>
    public async ValueTask StopAsync()
    {
        _cts?.Cancel();
        if (_task is not null)
        {
            try { await _task; } catch { }
        }
        _cts?.Dispose();
        _cts = null;
        _task = null;
    }

    /// <summary>释放链路与后台任务。</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _link.DisposeAsync();
    }

    /// <summary>TUN 读取并转发到 UDP 的主循环</summary>
    private async Task PumpAsync(CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.Highest;

        while (!ct.IsCancellationRequested)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            bool returnToPool = true;
            try
            {
                int read = _link.ReadPacket(buffer, ReadPollTimeoutMs);
                if (read < 0)
                {
                    _log?.Invoke("TUN 读取失败，网卡可能已被禁用或移除");
                    AdapterError?.Invoke(this, EventArgs.Empty);
                    break;
                }

                if (read == 0)
                    continue;

                Interlocked.Increment(ref _readPackets);
                Interlocked.Add(ref _readBytes, read);
                if (_readPackets == 1 || _readPackets % 1000 == 0)
                {
                    _log?.Invoke($"TUN 读取包数: {_readPackets}");
                }

                var ipSpan = buffer.AsSpan(0, read);

                // TCP MSS Clamp
                if (_config.TcpMssClamp > 0)
                {
                    TryClampTcpMss(ipSpan, (ushort)_config.TcpMssClamp);
                }

                // ICMP 高优先级处理
                if (ipSpan.Length >= 20 && ipSpan[9] == 1)
                {
                    if (_udpTunnel.EnqueueHighPriorityPacket(buffer, 0, read, ReturnBuffer))
                    {
                        returnToPool = false;
                        continue;
                    }

                    await _udpTunnel.SendChivPacketAsync(new ReadOnlyMemory<byte>(buffer, 0, read), ct);
                    returnToPool = true;
                    continue;
                }

                // 尝试快速发送
                if (await _udpTunnel.TrySendFastAsync(buffer, 0, read, ct))
                {
                    returnToPool = true;
                    continue;
                }

                // 入队发送
                if (_udpTunnel.EnqueueIpPacket(buffer, 0, read, ReturnBuffer))
                {
                    returnToPool = false;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // ignore
            }
            finally
            {
                if (returnToPool)
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    /// <summary>归还缓冲区到池</summary>
    private static void ReturnBuffer(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);

    /// <summary>
    /// 尝试对 TCP SYN / SYN-ACK 包进行 MSS 钳制。
    /// 上下行都需要调用：出站 SYN 限制对端发来的段大小，入站 SYN-ACK 限制本机发出的段大小。
    /// </summary>
    internal static void TryClampTcpMss(Span<byte> ipPacket, ushort clampMss)
    {
        if (ipPacket.Length < 40) return;
        if ((ipPacket[0] >> 4) != 4) return;

        int ipHeaderLen = (ipPacket[0] & 0x0F) * 4;
        if (ipHeaderLen < 20 || ipPacket.Length < ipHeaderLen + 20) return;

        if (ipPacket[9] != 6) return;

        // 非首个 IP 分片不含 TCP 头。
        if ((BinaryPrimitives.ReadUInt16BigEndian(ipPacket.Slice(6, 2)) & 0x1FFF) != 0) return;

        var tcp = ipPacket.Slice(ipHeaderLen);
        int tcpHeaderLen = ((tcp[12] >> 4) & 0x0F) * 4;
        if (tcpHeaderLen < 20 || tcp.Length < tcpHeaderLen) return;

        byte flags = tcp[13];
        bool syn = (flags & 0x02) != 0;
        if (!syn) return;

        int i = 20;
        bool changed = false;
        while (i < tcpHeaderLen)
        {
            byte kind = tcp[i];
            if (kind == 0) break;
            if (kind == 1)
            {
                i++;
                continue;
            }

            if (i + 1 >= tcpHeaderLen) break;
            byte len = tcp[i + 1];
            if (len < 2 || i + len > tcpHeaderLen) break;

            if (kind == 2 && len == 4)
            {
                ushort mss = BinaryPrimitives.ReadUInt16BigEndian(tcp.Slice(i + 2, 2));
                if (mss > clampMss)
                {
                    BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(i + 2, 2), clampMss);
                    changed = true;
                }
                break;
            }

            i += len;
        }

        if (!changed) return;

        // 重新计算 TCP 校验和
        tcp[16] = 0;
        tcp[17] = 0;

        int tcpLen = ipPacket.Length - ipHeaderLen;
        Span<byte> pseudo = stackalloc byte[12];
        ipPacket.Slice(12, 4).CopyTo(pseudo);
        ipPacket.Slice(16, 4).CopyTo(pseudo.Slice(4));
        pseudo[8] = 0;
        pseudo[9] = 6;
        BinaryPrimitives.WriteUInt16BigEndian(pseudo.Slice(10, 2), (ushort)tcpLen);

        int totalLen = 12 + tcpLen;
        var checksumBuffer = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            var span = checksumBuffer.AsSpan(0, totalLen);
            pseudo.CopyTo(span);
            tcp.Slice(0, tcpLen).CopyTo(span.Slice(12));
            ushort checksum = IpPacketBuilder.CalculateChecksum(span);
            BinaryPrimitives.WriteUInt16BigEndian(tcp.Slice(16, 2), checksum);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(checksumBuffer);
        }
    }
}
