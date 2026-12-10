// EleCho.JupiterVpn.SslVpn.Core - UDP 隧道
// 高性能 CHIV 格式数据传输

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN UDP 隧道 - 处理 CHIV 格式的加密数据传输
/// </summary>
public sealed class VpnUdpTunnel : IAsyncDisposable
{
    private const int ReceiveQueueCapacity = 512;

    // 加密服务：用于 CHIV/UDPS 的 Nonce 生成与 AES-CBC 解密。
    private readonly VpnCryptoService _crypto;

    // UDP socket（已 Connect 到远端 serverEndpoint）。
    private UdpClient? _udp;

    // 服务器 UDP 端点（IP + Port），由控制通道注册响应决定。
    private IPEndPoint? _serverEndpoint;

    // 有界入站队列同时承载数据与唤醒语义，避免队列与 Semaphore 计数脱节。
    private Channel<PooledPacket>? _receiveChannel;

    // 解密临时 buffer 池：减少解密路径上的分配。
    private readonly ConcurrentQueue<byte[]> _decryptPacketPool = new();
    private int _decryptPacketPoolCount;
    // 解密明文临时缓冲（线程本地复用），避免频繁分配大数组。
    [ThreadStatic]
    private static byte[]? _decryptPlainBuffer;
    // 解密池大小上限。
    private const int DecryptPoolSize = 256;

    // IPv4/IPv6 包理论最大值（用于防御性检查/缓冲）。
    private const int MaxIpPacketSize = 65536;

    // 接收循环取消源与任务。
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveTask;

    // 发送循环取消源与任务集合（多 worker 并发发送）。
    private CancellationTokenSource? _sendCts;
    private readonly List<Task> _sendTasks = new();

    // 高优先级发送队列与任务（例如探测/心跳等需要更快发出）。
    private Channel<OutboundPacket>? _sendHighChannel;
    private Task? _highSendTask;

    // 普通发送队列。
    private Channel<OutboundPacket>? _sendChannel;
    /// <summary>发送 worker 数量（越大吞吐越高，但也增加 CPU 与乱序风险）</summary>
    public int SendWorkerCount { get; set; } = 4;
    
    /// <summary>普通发送队列容量；必须在 Initialize 前设置。</summary>
    public int SendQueueCapacity { get; set; } = 1024;

    /// <summary>高优先级发送队列容量；必须在 Initialize 前设置。</summary>
    public int HighPrioritySendQueueCapacity { get; set; } = 128;
    
    // 发送队列统计：当前深度/峰值/入队/出队。
    private long _sendQueueDepth;
    private long _sendQueueMaxDepth;
    private long _sendEnqueued;
    private long _sendDequeued;

    // 释放状态（0=活动，1=正在或已经释放）。
    private int _disposeState;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private bool IsDisposed => Volatile.Read(ref _disposeState) != 0;

    // 健康统计（TickCount64）：用于判断 UDP 是否有活性、是否连续失败。
    private long _lastSendTick;
    private long _lastReceiveTick;
    private long _consecutiveSendFailures;
    private long _consecutiveReceiveFailures;
    private long _lastSendErrorTick;
    private long _lastReceiveErrorTick;

    // 总体统计信息（累计值）。
    private long _bytesSent;
    private long _bytesReceived;
    private long _packetsSent;
    private long _packetsReceived;

    /// <summary>本地端口</summary>
    public int LocalPort => (_udp?.Client.LocalEndPoint as IPEndPoint)?.Port ?? 0;

    /// <summary>是否已连接</summary>
    public bool IsConnected => _udp is not null && _serverEndpoint is not null;

    /// <summary>发送字节数</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <summary>接收字节数</summary>
    public long BytesReceived => Interlocked.Read(ref _bytesReceived);

    /// <summary>最后一次成功发送（TickCount64）</summary>
    public long LastSendTick => Interlocked.Read(ref _lastSendTick);

    /// <summary>最后一次成功接收并解密入队（TickCount64）</summary>
    public long LastReceiveTick => Interlocked.Read(ref _lastReceiveTick);

    /// <summary>连续发送失败次数（发生成功发送会归零）</summary>
    public long ConsecutiveSendFailures => Interlocked.Read(ref _consecutiveSendFailures);

    /// <summary>连续接收异常次数（发生成功接收会归零）</summary>
    public long ConsecutiveReceiveFailures => Interlocked.Read(ref _consecutiveReceiveFailures);

    /// <summary>最后一次发送异常时间（TickCount64）</summary>
    public long LastSendErrorTick => Interlocked.Read(ref _lastSendErrorTick);

    /// <summary>最后一次接收异常时间（TickCount64）</summary>
    public long LastReceiveErrorTick => Interlocked.Read(ref _lastReceiveErrorTick);

    /// <summary>创建 UDP 隧道实例</summary>
    public VpnUdpTunnel(VpnCryptoService crypto)
    {
        _crypto = crypto;
    }

    /// <summary>
    /// 初始化 UDP 隧道
    /// </summary>
    public void Initialize(string serverIp, int port)
    {
        _lifecycleGate.Wait();
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            StopSessionAsync().AsTask().GetAwaiter().GetResult();

            var endpoint = new IPEndPoint(IPAddress.Parse(serverIp), port);
            var udp = new UdpClient(0);
            try
            {
                // 缓冲区大小是性能优化：macOS/Linux 受 kern.ipc.maxsockbuf / net.core.rmem_max 限制，
                // 超限时 setsockopt 会失败，不能因此中断连接。
                try { udp.Client.ReceiveBufferSize = 4 * 1024 * 1024; } catch (SocketException) { }
                try { udp.Client.SendBufferSize = 4 * 1024 * 1024; } catch (SocketException) { }
                TryDisableUdpConnReset(udp.Client);
                udp.Connect(endpoint);
            }
            catch
            {
                udp.Dispose();
                throw;
            }

            var receiveChannel = CreateReceiveChannel();
            var receiveCts = new CancellationTokenSource();
            var sendCts = new CancellationTokenSource();
            var sendChannel = CreateSendChannel(Math.Max(1, SendQueueCapacity), singleReader: false);
            var highChannel = CreateSendChannel(Math.Max(1, HighPrioritySendQueueCapacity), singleReader: true);

            _udp = udp;
            _serverEndpoint = endpoint;
            _receiveChannel = receiveChannel;
            _receiveCts = receiveCts;
            _sendCts = sendCts;
            _sendChannel = sendChannel;
            _sendHighChannel = highChannel;

            // 初始化健康统计
            var now = Environment.TickCount64;
            Interlocked.Exchange(ref _lastSendTick, now);
            Interlocked.Exchange(ref _lastReceiveTick, now);
            Interlocked.Exchange(ref _consecutiveSendFailures, 0);
            Interlocked.Exchange(ref _consecutiveReceiveFailures, 0);
            Interlocked.Exchange(ref _lastSendErrorTick, 0);
            Interlocked.Exchange(ref _lastReceiveErrorTick, 0);

            InitializeDecryptPacketPool();

            _receiveTask = Task.Factory.StartNew(
                () => ReceiveLoopAsync(udp, receiveChannel.Writer, receiveCts.Token),
                receiveCts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            int workers = Math.Max(1, SendWorkerCount);
            for (int i = 0; i < workers; i++)
            {
                _sendTasks.Add(Task.Factory.StartNew(
                    () => SendLoopAsync(udp, sendChannel.Reader, sendCts.Token),
                    sendCts.Token,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default).Unwrap());
            }

            _highSendTask = Task.Factory.StartNew(
                () => SendLoopAsync(udp, highChannel.Reader, sendCts.Token),
                sendCts.Token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>将 IP 包复制后入队发送</summary>
    public bool EnqueueIpPacket(ReadOnlySpan<byte> ipPacket)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var channel = Volatile.Read(ref _sendChannel);
        if (channel is null) return false;

        var copy = new byte[ipPacket.Length];
        ipPacket.CopyTo(copy);
        if (!channel.Writer.TryWrite(new OutboundPacket(copy, 0, copy.Length, null)))
        {
            return false;
        }

        Interlocked.Increment(ref _sendEnqueued);
        var depth = Interlocked.Increment(ref _sendQueueDepth);
        UpdateMaxDepth(depth);
        return true;
    }

    /// <summary>将已存在的池化包入队发送</summary>
    public bool EnqueueIpPacket(PooledPacket packet, int offset, int length, bool returnToPool)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var channel = Volatile.Read(ref _sendChannel);
        if (channel is null) return false;

        Action<byte[]>? release = returnToPool
            ? packet.Release ?? (static buffer => ArrayPool<byte>.Shared.Return(buffer))
            : null;

        if (!channel.Writer.TryWrite(new OutboundPacket(packet.Buffer, offset, length, release)))
        {
            return false;
        }

        Interlocked.Increment(ref _sendEnqueued);
        var depth = Interlocked.Increment(ref _sendQueueDepth);
        UpdateMaxDepth(depth);
        return true;
    }

    /// <summary>获取发送队列统计</summary>
    public (long enqueued, long dequeued, long depth, long maxDepth) GetSendQueueStats() =>
        (Interlocked.Read(ref _sendEnqueued), Interlocked.Read(ref _sendDequeued), Interlocked.Read(ref _sendQueueDepth), Interlocked.Read(ref _sendQueueMaxDepth));

    /// <summary>将外部缓冲区入队发送（可指定释放回调）</summary>
    public bool EnqueueIpPacket(byte[] buffer, int offset, int length, Action<byte[]>? release)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var channel = Volatile.Read(ref _sendChannel);
        if (channel is null) return false;

        if (!channel.Writer.TryWrite(new OutboundPacket(buffer, offset, length, release)))
        {
            return false;
        }

        Interlocked.Increment(ref _sendEnqueued);
        var depth = Interlocked.Increment(ref _sendQueueDepth);
        UpdateMaxDepth(depth);
        return true;
    }

    /// <summary>将高优先级包入队发送（用于心跳/探测等）</summary>
    public bool EnqueueHighPriorityPacket(byte[] buffer, int offset, int length, Action<byte[]>? release)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var channel = Volatile.Read(ref _sendHighChannel);
        if (channel is null) return false;

        if (!channel.Writer.TryWrite(new OutboundPacket(buffer, offset, length, release)))
        {
            return false;
        }

        Interlocked.Increment(ref _sendEnqueued);
        var depth = Interlocked.Increment(ref _sendQueueDepth);
        UpdateMaxDepth(depth);
        return true;
    }

    /// <summary>在队列为空时尝试直接发送（减少排队延迟）</summary>
    public async ValueTask<bool> TrySendFastAsync(byte[] buffer, int offset, int length, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var udp = Volatile.Read(ref _udp);
        if (udp is null) return false;

        if (Interlocked.Read(ref _sendQueueDepth) > 0)
        {
            return false;
        }

        return await SendChivPacketCoreAsync(udp, buffer.AsMemory(offset, length), ct);
    }

    /// <summary>
    /// 发送 CHIV 格式的 VPN 数据包
    /// [Magic 8B] + [Type 2B=0x021C] + [Len 2B=0x0010] + [Nonce 16B] + [IP Header] + [Encrypted Transport]
    /// </summary>
    public async ValueTask SendChivPacketAsync(ReadOnlyMemory<byte> ipPacket, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var udp = Volatile.Read(ref _udp) ?? throw new InvalidOperationException("UDP tunnel not initialized");
        _ = await SendChivPacketCoreAsync(udp, ipPacket, ct);
    }

    private async ValueTask<bool> SendChivPacketCoreAsync(UdpClient udp, ReadOnlyMemory<byte> ipPacket, CancellationToken ct)
    {
        byte[]? nonceArray = null;
        byte[]? cipherArray = null;
        byte[]? packetArray = null;
        try
        {
            var ipSpan = ipPacket.Span;
            if (ipSpan.Length < 20 || (ipSpan[0] >> 4) != 4)
            {
                MarkSendFailure();
                return false;
            }

            int ipHeaderLen = (ipSpan[0] & 0x0F) * 4;
            if (ipHeaderLen < 20 || ipPacket.Length < ipHeaderLen)
            {
                MarkSendFailure();
                return false;
            }

            // 每次发送独占缓冲区直到异步 socket 写完成，避免 ThreadStatic 缓冲在 await 期间被覆盖。
            var ipHeader = ipSpan[..ipHeaderLen];
            var transportData = ipSpan[ipHeaderLen..];
            int paddedLen = Math.Max(16, (transportData.Length + 15) & ~15);

            nonceArray = ArrayPool<byte>.Shared.Rent(16);
            cipherArray = ArrayPool<byte>.Shared.Rent(paddedLen);
            _crypto.GenerateChivNonce(nonceArray.AsSpan(0, 16));

            int cipherLen = _crypto.EncryptAesCbc(
                transportData,
                nonceArray.AsSpan(0, 16),
                cipherArray);
            if (cipherLen <= 0)
            {
                MarkSendFailure();
                return false;
            }

            int packetLen = 28 + ipHeaderLen + cipherLen;
            packetArray = ArrayPool<byte>.Shared.Rent(packetLen);

            var writer = new SpanWriter(packetArray);
            writer.WriteMagic();
            writer.WriteUInt16BE(VpnProtocol.ChivType);
            writer.WriteUInt16BE(0x0010);
            writer.WriteBytes(nonceArray.AsSpan(0, 16));
            writer.WriteBytes(ipHeader);
            writer.WriteBytes(cipherArray.AsSpan(0, cipherLen));

            await udp.SendAsync(packetArray.AsMemory(0, packetLen), ct);
            MarkSendSuccess();

            Interlocked.Add(ref _bytesSent, packetLen);
            Interlocked.Increment(ref _packetsSent);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown/cancel.
            return false;
        }
        catch
        {
            MarkSendFailure();
            return false;
        }
        finally
        {
            if (packetArray is not null)
                ArrayPool<byte>.Shared.Return(packetArray);
            if (cipherArray is not null)
                ArrayPool<byte>.Shared.Return(cipherArray);
            if (nonceArray is not null)
                ArrayPool<byte>.Shared.Return(nonceArray);
        }
    }

    /// <summary>
    /// 构建 UDP 探测包
    /// </summary>
    public byte[] BuildProbePacket(string virtualIp, string serverIp)
    {
        // 内层明文 (16字节): Magic + 0x00000000 + 0x000E + 0x0000
        Span<byte> inner = stackalloc byte[16];
        VpnProtocol.Magic.CopyTo(inner);
        inner[12] = 0x00; inner[13] = 0x0e; // CMD 0x000E

        // Nonce
        var nonce = new byte[16];
        _crypto.GenerateChivNonce(nonce);

        // 加密内层
        var cipher = new byte[16];
        int cipherLen = _crypto.EncryptAesCbc(inner, nonce, cipher);
        if (cipherLen <= 0) return [];

        // 构造完整包
        var packet = new byte[64];
        var writer = new SpanWriter(packet);
        
        // Magic
        writer.WriteMagic();
        
        // Type/Len
        writer.WriteUInt16BE(VpnProtocol.ChivType);
        writer.WriteUInt16BE(0x0010);
        
        // Nonce
        writer.WriteBytes(nonce);
        
        // IP Header (20 bytes)
        var srcIp = IPAddress.Parse(virtualIp).GetAddressBytes();
        var dstIp = IPAddress.Parse(serverIp).GetAddressBytes();
        
        packet[28] = 0x45; // Version + IHL
        packet[29] = 0x80; // TOS
        BinaryHelper.WriteUInt16BigEndian(packet[30..], 36); // Total length
        packet[32] = 0x12; packet[33] = 0x34; // ID
        packet[36] = 0x80; // TTL
        packet[37] = 0x11; // Protocol = UDP
        srcIp.AsSpan().CopyTo(packet.AsSpan(40));
        dstIp.AsSpan().CopyTo(packet.AsSpan(44));
        
        writer.Advance(20);
        
        // Cipher
        writer.WriteBytes(cipher.AsSpan(0, cipherLen));

        return packet;
    }

    /// <summary>
    /// 发送原始数据
    /// </summary>
    public async ValueTask SendRawAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var udp = Volatile.Read(ref _udp) ?? throw new InvalidOperationException("UDP tunnel not initialized");

        try
        {
            await udp.SendAsync(data, ct);
            MarkSendSuccess();
            Interlocked.Add(ref _bytesSent, data.Length);
        }
        catch
        {
            MarkSendFailure();
            throw;
        }
    }

    /// <summary>
    /// 接收解密后的 IP 包
    /// </summary>
    public ValueTask<PooledPacket?> ReceivePacketAsync(int timeout = 1000, CancellationToken ct = default)
    {
        var channel = Volatile.Read(ref _receiveChannel);
        if (channel is null)
            return ValueTask.FromResult<PooledPacket?>(null);

        if (channel.Reader.TryRead(out var packet))
        {
            return new ValueTask<PooledPacket?>(packet);
        }

        return ReceivePacketSlowAsync(channel.Reader, timeout, ct);
    }

    /// <summary>慢路径接收（等待 Channel 数据或本次调用超时）</summary>
    private static async ValueTask<PooledPacket?> ReceivePacketSlowAsync(ChannelReader<PooledPacket> reader, int timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (timeout == 0)
            return null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > 0)
            timeoutCts.CancelAfter(timeout);

        try
        {
            while (await reader.WaitToReadAsync(timeoutCts.Token))
            {
                if (reader.TryRead(out var packet))
                    return packet;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Per-call timeout.
        }

        return null;
    }

    /// <summary>
    /// 解析 CHIV 格式的数据包
    /// </summary>
    /// <summary>解密并解析 CHIV 数据包</summary>
    private PooledPacket? DecryptChivPacket(ReadOnlySpan<byte> data)
    {
        // 最小长度: 28 (header) + 20 (IP header)
        if (data.Length < 48) return null;

        // 检查 Magic
        if (!BinaryHelper.HasMagic(data)) return null;

        // 检查类型
        ushort type = BinaryHelper.ReadUInt16BigEndian(data[8..]);
        if (type != VpnProtocol.ChivType && type != 0x011C) return null;

        // 提取 Nonce
        var nonce = data[12..28];

        // IP 头偏移
        const int ipOffset = 28;
        int ipHeaderLen = (data[ipOffset] & 0x0F) * 4;
        
        if (ipHeaderLen < 20 || data.Length < ipOffset + ipHeaderLen)
            return null;

        // IP 总长度
        int ipTotalLen = BinaryHelper.ReadUInt16BigEndian(data[(ipOffset + 2)..]);
        int transportLen = ipTotalLen - ipHeaderLen;
        
        if (transportLen < 0) return null;

        // 密文
        int cipherOffset = ipOffset + ipHeaderLen;
        int cipherLen = data.Length - cipherOffset;
        
        if (cipherLen <= 0) return null;

        var cipher = data[cipherOffset..];
        
        EnsureDecryptPlainBuffer(cipherLen);
        var plainBuffer = _decryptPlainBuffer!;
        int plainLen = _crypto.DecryptAesCbc(cipher, nonce, plainBuffer);
        if (plainLen < transportLen) return null;

        int packetLen = ipHeaderLen + transportLen;
        var ipPacket = RentDecryptPacketBuffer(packetLen);
        data.Slice(ipOffset, ipHeaderLen).CopyTo(ipPacket.AsSpan(0, ipHeaderLen));
        plainBuffer.AsSpan(0, transportLen).CopyTo(ipPacket.AsSpan(ipHeaderLen, transportLen));

        return new PooledPacket(ipPacket, packetLen, ReturnDecryptPacketBuffer);
    }

    /// <summary>UDP 接收循环</summary>
    private async Task ReceiveLoopAsync(UdpClient udp, ChannelWriter<PooledPacket> writer, CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct);
                
                if (result.Buffer.Length > 0)
                {
                    Interlocked.Add(ref _bytesReceived, result.Buffer.Length);
                    Interlocked.Increment(ref _packetsReceived);

                    var decrypted = DecryptChivPacket(result.Buffer);
                    if (decrypted is not null)
                    {
                        MarkReceiveSuccess();
                        if (!writer.TryWrite(decrypted.Value))
                        {
                            // 队列已满或正在关闭；立即归还池化缓冲，避免流量突发导致无界增长。
                            decrypted.Value.Return();
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                MarkReceiveFailure();
                // 其他错误，继续
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopSessionAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async ValueTask StopSessionAsync()
    {
        var udp = _udp;
        var receiveChannel = _receiveChannel;
        var receiveCts = _receiveCts;
        var receiveTask = _receiveTask;
        var sendChannel = _sendChannel;
        var highChannel = _sendHighChannel;
        var sendCts = _sendCts;
        var sendTasks = new List<Task>(_sendTasks);
        if (_highSendTask is not null)
            sendTasks.Add(_highSendTask);

        // Detach the current session first. Concurrent producers now fail their
        // TryWrite call and retain ownership instead of entering a closing queue.
        _udp = null;
        _serverEndpoint = null;
        _receiveChannel = null;
        _receiveCts = null;
        _receiveTask = null;
        _sendChannel = null;
        _sendHighChannel = null;
        _sendCts = null;
        _highSendTask = null;
        _sendTasks.Clear();

        sendChannel?.Writer.TryComplete();
        highChannel?.Writer.TryComplete();
        receiveCts?.Cancel();
        sendCts?.Cancel();
        udp?.Dispose();

        if (receiveTask is not null)
        {
            try { await receiveTask.ConfigureAwait(false); } catch { }
        }

        receiveChannel?.Writer.TryComplete();

        if (sendTasks.Count > 0)
        {
            try { await Task.WhenAll(sendTasks).ConfigureAwait(false); } catch { }
        }

        DrainSendChannel(sendChannel);
        DrainSendChannel(highChannel);
        if (receiveChannel is not null)
        {
            while (receiveChannel.Reader.TryRead(out var receivedPacket))
                receivedPacket.Return();
        }

        receiveCts?.Dispose();
        sendCts?.Dispose();
        Interlocked.Exchange(ref _sendQueueDepth, 0);
    }

    /// <summary>普通发送队列循环</summary>
    private async Task SendLoopAsync(UdpClient udp, ChannelReader<OutboundPacket> reader, CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;

        while (await reader.WaitToReadAsync(ct))
        {
            while (reader.TryRead(out var packet))
            {
                try
                {
                    await SendChivPacketCoreAsync(udp, packet.Buffer.AsMemory(packet.Offset, packet.Length), ct);
                }
                catch
                {
                    MarkSendFailure();
                    // ignore single packet errors
                }
                finally
                {
                    CompleteOutboundPacket(packet);
                }
            }
        }
    }

    /// <summary>更新发送队列峰值深度</summary>
    private void UpdateMaxDepth(long depth)
    {
        long current;
        while (depth > (current = Interlocked.Read(ref _sendQueueMaxDepth)))
        {
            if (Interlocked.CompareExchange(ref _sendQueueMaxDepth, depth, current) == current)
            {
                break;
            }
        }
    }

    /// <summary>记录出队并归还由调用方移交的缓冲区。</summary>
    private void CompleteOutboundPacket(OutboundPacket packet)
    {
        Interlocked.Increment(ref _sendDequeued);
        Interlocked.Decrement(ref _sendQueueDepth);
        try
        {
            packet.Release?.Invoke(packet.Buffer);
        }
        catch
        {
            // 释放回调不应阻止 worker 继续清理后续数据包。
        }
    }

    /// <summary>释放关闭时仍滞留在发送队列中的数据包。</summary>
    private void DrainSendChannel(Channel<OutboundPacket>? channel)
    {
        if (channel is null) return;
        while (channel.Reader.TryRead(out var packet))
            CompleteOutboundPacket(packet);
    }

    private static Channel<PooledPacket> CreateReceiveChannel() =>
        Channel.CreateBounded<PooledPacket>(new BoundedChannelOptions(ReceiveQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });

    private static Channel<OutboundPacket> CreateSendChannel(int capacity, bool singleReader) =>
        Channel.CreateBounded<OutboundPacket>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = singleReader,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

    /// <summary>待发送的数据包描述</summary>
    private readonly record struct OutboundPacket(byte[] Buffer, int Offset, int Length, Action<byte[]>? Release);

    /// <summary>初始化解密包缓冲池</summary>
    private void InitializeDecryptPacketPool()
    {
        for (int i = 0; i < DecryptPoolSize; i++)
        {
            var count = Interlocked.Increment(ref _decryptPacketPoolCount);
            if (count > DecryptPoolSize)
            {
                Interlocked.Decrement(ref _decryptPacketPoolCount);
                break;
            }

            _decryptPacketPool.Enqueue(new byte[MaxIpPacketSize]);
        }
    }

    /// <summary>确保解密明文缓冲区足够大</summary>
    private static void EnsureDecryptPlainBuffer(int required)
    {
        _decryptPlainBuffer ??= new byte[Math.Max(required, 65536)];
        if (_decryptPlainBuffer.Length < required)
        {
            _decryptPlainBuffer = new byte[required];
        }
    }

    /// <summary>租借解密后包缓冲区</summary>
    private byte[] RentDecryptPacketBuffer(int required)
    {
        if (required > MaxIpPacketSize)
        {
            return new byte[required];
        }

        if (_decryptPacketPool.TryDequeue(out var buffer))
        {
            Interlocked.Decrement(ref _decryptPacketPoolCount);
            return buffer;
        }

        return new byte[MaxIpPacketSize];
    }

    /// <summary>归还解密包缓冲区</summary>
    private void ReturnDecryptPacketBuffer(byte[] buffer)
    {
        if (buffer.Length != MaxIpPacketSize) return;

        var count = Interlocked.Increment(ref _decryptPacketPoolCount);
        if (count > DecryptPoolSize)
        {
            Interlocked.Decrement(ref _decryptPacketPoolCount);
            return;
        }

        _decryptPacketPool.Enqueue(buffer);
    }

    /// <summary>尝试禁用 UDP 连接被重置错误</summary>
    private static void TryDisableUdpConnReset(Socket socket)
    {
        try
        {
            const int SIO_UDP_CONNRESET = -1744830452;
            socket.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>记录一次成功发送</summary>
    private void MarkSendSuccess()
    {
        Interlocked.Exchange(ref _lastSendTick, Environment.TickCount64);
        Interlocked.Exchange(ref _consecutiveSendFailures, 0);
    }

    /// <summary>记录一次成功接收</summary>
    private void MarkReceiveSuccess()
    {
        Interlocked.Exchange(ref _lastReceiveTick, Environment.TickCount64);
        Interlocked.Exchange(ref _consecutiveReceiveFailures, 0);
    }

    /// <summary>记录一次发送失败</summary>
    private void MarkSendFailure()
    {
        Interlocked.Exchange(ref _lastSendErrorTick, Environment.TickCount64);
        Interlocked.Increment(ref _consecutiveSendFailures);
    }

    /// <summary>记录一次接收失败</summary>
    private void MarkReceiveFailure()
    {
        Interlocked.Exchange(ref _lastReceiveErrorTick, Environment.TickCount64);
        Interlocked.Increment(ref _consecutiveReceiveFailures);
    }
}

/// <summary>
/// 池化的数据包
/// </summary>
public readonly record struct PooledPacket(byte[] Buffer, int Length, Action<byte[]>? Release = null)
{
    /// <summary>按长度视图获取只读 Span</summary>
    public ReadOnlySpan<byte> Span => Buffer.AsSpan(0, Length);
    /// <summary>按长度视图获取只读 Memory</summary>
    public ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, Length);

    /// <summary>归还缓冲区到池</summary>
    public void Return(bool clear = true)
    {
        if (Release is not null)
        {
            Release(Buffer);
            return;
        }

        ArrayPool<byte>.Shared.Return(Buffer, clear);
    }
}
