// EleCho.JupiterVpn.SslVpn.Core - VPN TCP 连接管理
// 通过 VPN 隧道建立 TCP 连接

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN TCP 连接 - 通过 UDP 隧道实现 TCP 连接
/// </summary>
public sealed class VpnTcpConnection : IAsyncDisposable
{
    // UDP 隧道引用。
    private readonly VpnUdpTunnel _tunnel;
    // 本地 IP。
    private readonly string _localIp;
    // 远端 IP。
    private readonly string _remoteIp;
    // 本地端口。
    private readonly ushort _localPort;
    // 远端端口。
    private readonly ushort _remotePort;
    
    // 当前发送序号。
    private uint _seqNum;
    // 当前确认序号。
    private uint _ackNum;
    // TCP 状态。
    private TcpState _state = TcpState.Closed;
    // 接收缓冲队列。
    private readonly ConcurrentQueue<byte[]> _receiveBuffer = new();
    // 连接锁。
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    // 连接完成信号。
    private TaskCompletionSource<bool>? _connectTcs;
    // 是否已释放。
    private bool _disposed;

    /// <summary>连接状态</summary>
    public TcpState State => _state;

    /// <summary>是否已连接</summary>
    public bool IsConnected => _state == TcpState.Established;

    /// <summary>创建 VPN TCP 连接实例</summary>
    public VpnTcpConnection(VpnUdpTunnel tunnel, string localIp, string remoteIp, ushort localPort, ushort remotePort)
    {
        _tunnel = tunnel;
        _localIp = localIp;
        _remoteIp = remoteIp;
        _localPort = localPort;
        _remotePort = remotePort;
        _seqNum = (uint)Random.Shared.Next();
    }

    /// <summary>
    /// 建立 TCP 连接 (三次握手)
    /// </summary>
    public async ValueTask<bool> ConnectAsync(int timeout = 10000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        
        await _connectLock.WaitAsync(ct);
        try
        {
            if (_state != TcpState.Closed) return _state == TcpState.Established;

            // 发送 SYN
            _state = TcpState.SynSent;
            _connectTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var synPacket = IpPacketBuilder.BuildTcpSyn(_localIp, _remoteIp, _localPort, _remotePort, _seqNum);
            await _tunnel.SendChivPacketAsync(synPacket, ct);

            // 等待 SYN-ACK (由调度器触发)
            var completed = await Task.WhenAny(_connectTcs.Task, Task.Delay(timeout, ct));
            if (completed == _connectTcs.Task && _connectTcs.Task.Result)
            {
                _state = TcpState.Established;
                return true;
            }

            _state = TcpState.Closed;
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// 发送数据
    /// </summary>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_state != TcpState.Established) throw new InvalidOperationException("Not connected");

        // 分片发送 (MSS = 1400)
        const int mss = 1400;
        int offset = 0;
        
        while (offset < data.Length)
        {
            int chunkSize = Math.Min(mss, data.Length - offset);
            var chunk = data.Slice(offset, chunkSize);

            var packet = IpPacketBuilder.BuildTcpPacket(
                _localIp, _remoteIp, _localPort, _remotePort,
                _seqNum, _ackNum, TcpFlags.PSH_ACK, chunk.Span);

            await _tunnel.SendChivPacketAsync(packet, ct);
            
            _seqNum += (uint)chunkSize;
            offset += chunkSize;
        }
    }

    /// <summary>
    /// 接收数据
    /// </summary>
    public async ValueTask<byte[]> ReceiveAsync(int timeout = 5000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var deadline = DateTime.UtcNow.AddMilliseconds(timeout);
        var result = new List<byte>();

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (_receiveBuffer.TryDequeue(out var data))
            {
                result.AddRange(data);
                // 继续尝试读取更多
                while (_receiveBuffer.TryDequeue(out var more))
                {
                    result.AddRange(more);
                }
                if (result.Count > 0) break;
            }
            await Task.Delay(10, ct);
        }

        return [.. result];
    }

    /// <summary>
    /// 关闭连接
    /// </summary>
    public async ValueTask CloseAsync(CancellationToken ct = default)
    {
        if (_state != TcpState.Established) return;

        // 发送 FIN
        var finPacket = IpPacketBuilder.BuildTcpPacket(
            _localIp, _remoteIp, _localPort, _remotePort,
            _seqNum, _ackNum, TcpFlags.FIN_ACK, []);
        await _tunnel.SendChivPacketAsync(finPacket, ct);

        _state = TcpState.FinWait1;
        
        // 等待 FIN-ACK (简化处理)
        await Task.Delay(100, ct);
        _state = TcpState.Closed;
    }

    /// <summary>
    /// 由调度器调用，处理入站 TCP 包
    /// </summary>
    public async ValueTask<bool> HandlePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken ct = default)
    {
        if (_state is TcpState.Closed) return false;

        var span = packet.Span;
        if (span.Length < 20) return false;
        int headerLen = (span[0] & 0x0F) * 4;
        byte protocol = span[9];
        if (protocol != 6) return false;
        int totalLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));

        var tcpData = span.Slice(headerLen);
        var (srcPort, dstPort, seq, ack, flags) = IpPacketBuilder.ParseTcpHeader(tcpData);
        if (srcPort != _remotePort || dstPort != _localPort) return false;

        if ((flags & TcpFlags.SYN_ACK) == TcpFlags.SYN_ACK && _state == TcpState.SynSent)
        {
            _ackNum = seq + 1;
            _seqNum = ack;

            var ackPacket = IpPacketBuilder.BuildTcpPacket(
                _localIp, _remoteIp, _localPort, _remotePort,
                _seqNum, _ackNum, TcpFlags.ACK, []);
            await _tunnel.SendChivPacketAsync(ackPacket, ct);

            _state = TcpState.Established;
            _connectTcs?.TrySetResult(true);
            return true;
        }

        int tcpHeaderLen = ((tcpData[12] >> 4) & 0x0F) * 4;
        int payloadLen = totalLen - headerLen - tcpHeaderLen;

        if (payloadLen > 0)
        {
            var payload = tcpData.Slice(tcpHeaderLen, payloadLen).ToArray();
            _receiveBuffer.Enqueue(payload);

            _ackNum = seq + (uint)payloadLen;

            var ackPacket = IpPacketBuilder.BuildTcpPacket(
                _localIp, _remoteIp, _localPort, _remotePort,
                _seqNum, _ackNum, TcpFlags.ACK, []);
            await _tunnel.SendChivPacketAsync(ackPacket, ct);
        }

        if ((flags & TcpFlags.FIN) != 0)
        {
            _state = TcpState.CloseWait;
        }

        return true;
    }

    /// <summary>释放连接资源</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _connectLock.Dispose();
        _connectTcs?.TrySetCanceled();
    }
}

/// <summary>
/// TCP 连接状态
/// </summary>
public enum TcpState
{
    Closed,
    SynSent,
    SynReceived,
    Established,
    FinWait1,
    FinWait2,
    CloseWait,
    Closing,
    LastAck,
    TimeWait
}
