// EleCho.JupiterVpn.SslVpn.Core - SSL 连接管理
// 使用 Memory<T> 和 ValueTask 优化异步操作

using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN SSL 连接管理器
/// </summary>
public sealed class VpnSslConnection : IAsyncDisposable
{
    /// <summary>是否使用平台默认规则验证服务器 TLS 证书。</summary>
    public bool ValidateServerCertificate { get; set; } = false;

    public bool EnableTcpKeepAlive { get; set; } = true;
    public int TcpKeepAliveTimeMs { get; set; } = 30000;
    public int TcpKeepAliveIntervalMs { get; set; } = 10000;
    public int TcpKeepAliveRetryCount { get; set; } = 3;

    // TCP 连接对象（底层 socket），承载 TLS。
    private TcpClient? _tcp;

    // TLS 流（SslStream），承载 SSL VPN 控制通道/HTTP 认证。
    private SslStream? _ssl;

    // 通用接收缓冲区（目前主要用于较小读取/辅助）。
    private readonly byte[] _receiveBuffer = new byte[8192];

    // 是否已释放。
    private bool _disposed;

    /// <summary>是否已连接（基于 TCP+SSL 的 best-effort 判断）</summary>
    public bool IsConnected => _ssl?.CanRead == true && _tcp?.Connected == true;

    /// <summary>TCP 是否仍处于 Connected（非实时断开检测）</summary>
    public bool IsTcpConnected => _tcp?.Connected == true;

    /// <summary>SSL 流是否可读</summary>
    public bool IsSslReadable => _ssl?.CanRead == true;

    /// <summary>最佳努力：检测底层 TCP Socket 是否已被对端关闭</summary>
    public bool IsSocketClosed
    {
        get
        {
            try
            {
                var socket = _tcp?.Client;
                if (socket is null) return false;

                // If Poll says readable and Available==0, remote side closed gracefully.
                return socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 建立 SSL 连接
    /// </summary>
    public async ValueTask ConnectAsync(string host, int port, int timeout = 30000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        
        // 避免复用旧连接导致状态污染。
        await DisconnectAsync();

        // 新建 TCP（NoDelay 降低交互延迟；超时用于部分同步 API，ReadAsync 超时由 token 控制）。
        _tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveTimeout = timeout,
            SendTimeout = timeout
        };

        // 统一超时：连接与 TLS 握手都用同一个 cancel-after。
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            await _tcp.ConnectAsync(host, port, cts.Token);

            // OS-level keepalive: helps detect dead TCP even when server sends no app heartbeats.
            TryConfigureTcpKeepAlive(_tcp.Client);

            // 未启用验证时保留旧行为，以兼容使用自签名证书的既有部署。
            // 启用时不提供回调，由 SslStream 执行平台默认的证书链和主机名验证。
            _ssl = ValidateServerCertificate
                ? new SslStream(_tcp.GetStream(), leaveInnerStreamOpen: false)
                : new SslStream(
                    _tcp.GetStream(),
                    leaveInnerStreamOpen: false,
                    userCertificateValidationCallback: static (_, _, _, _) => true);

            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 |
                                      System.Security.Authentication.SslProtocols.Tls13
            };

            await _ssl.AuthenticateAsClientAsync(options, cts.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            try { await DisconnectAsync(); } catch { }
            throw new TimeoutException($"TCP/TLS 连接 {host}:{port} 在 {timeout} 毫秒内未完成", ex);
        }
        catch
        {
            try { await DisconnectAsync(); } catch { }
            throw;
        }
    }

    private void TryConfigureTcpKeepAlive(Socket socket)
    {
        if (!EnableTcpKeepAlive)
            return;

        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        }
        catch
        {
            return;
        }

        // Best-effort per-platform tuning.
        try
        {
            // Available on many platforms in modern .NET.
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, Math.Max(1, TcpKeepAliveTimeMs / 1000));
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, Math.Max(1, TcpKeepAliveIntervalMs / 1000));
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, Math.Max(1, TcpKeepAliveRetryCount));
            return;
        }
        catch
        {
            // ignore and try Windows IOControl fallback below
        }

        // Windows fallback: SIO_KEEPALIVE_VALS
        try
        {
            const int SIO_KEEPALIVE_VALS = unchecked((int)0x98000004);
            var inOptionValues = new byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(inOptionValues.AsSpan(0, 4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(inOptionValues.AsSpan(4, 4), (uint)Math.Max(1000, TcpKeepAliveTimeMs));
            BinaryPrimitives.WriteUInt32LittleEndian(inOptionValues.AsSpan(8, 4), (uint)Math.Max(1000, TcpKeepAliveIntervalMs));
            socket.IOControl((IOControlCode)SIO_KEEPALIVE_VALS, inOptionValues, null);
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// 发送数据
    /// </summary>
    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ssl is null) throw new InvalidOperationException("Not connected");

        await _ssl.WriteAsync(data, ct);
        await _ssl.FlushAsync(ct);
    }

    /// <summary>
    /// 接收数据
    /// </summary>
    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, int timeout = 5000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ssl is null) return 0;

        if (timeout <= 100)
        {
            // 仅对极短超时做快速检查（避免 ReadAsync 开销）
            try
            {
                if (_tcp?.Client?.Available == 0)
                    return 0;
            }
            catch
            {
                return 0;
            }
        }

        // 关键：SslStream.ReadAsync 不受 Socket.ReceiveTimeout 影响，必须用 CancellationToken 做超时。
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            return await _ssl.ReadAsync(buffer, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// 接收数据到新数组
    /// </summary>
    public async ValueTask<byte[]> ReceiveAsync(int maxSize = 4096, int timeout = 5000, CancellationToken ct = default)
    {
        // 用 ArrayPool 降低频繁小包读取的 GC 压力。
        var buffer = ArrayPool<byte>.Shared.Rent(maxSize);
        try
        {
            int read = await ReceiveAsync(buffer.AsMemory(0, maxSize), timeout, ct);
            if (read <= 0) return [];
            
            var result = new byte[read];
            buffer.AsSpan(0, read).CopyTo(result);
            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// 发送 VPN 握手包 (340 字节)
    /// </summary>
    public async ValueTask<byte[]> SendHandshakeAsync(string serverIp, CancellationToken ct = default)
    {
        // 构造 340 字节的握手包
        var packet = new byte[340];
        var writer = new SpanWriter(packet);

        // Magic + Control
        writer.WriteMagic();
        writer.WriteUInt32BE(0x00000000);
        writer.WriteUInt16BE(VpnProtocol.CmdHandshake);
        writer.WriteUInt16BE(0x0144);

        // OS Type: "Windows64" at offset 16
        Encoding.ASCII.GetBytes("Windows64", packet.AsSpan(16));

        // Server IP at offset 80
        Encoding.ASCII.GetBytes(serverIp, packet.AsSpan(80));

        // Flags at offset 336 (00 01 00 00)
        packet[336] = 0x00;
        packet[337] = 0x01;
        packet[338] = 0x00;
        packet[339] = 0x00;

        await SendAsync(packet, ct);

        // 接收响应: 4 + 12 + 776 字节（确保读取完整）
        var response = new byte[792];
        int offset = 0;

        offset += await ReadExactAsync(response.AsMemory(offset, 4), 5000, ct);
        offset += await ReadExactAsync(response.AsMemory(offset, 12), 5000, ct);
        offset += await ReadExactAsync(response.AsMemory(offset, 776), 5000, ct);

        return response.AsSpan(0, offset).ToArray();
    }

    /// <summary>
    /// 尽力读取指定长度的数据（用于握手阶段的固定长度响应）。
    /// </summary>
    private async ValueTask<int> ReadExactAsync(Memory<byte> buffer, int timeout, CancellationToken ct)
    {
        int total = 0;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeout);

        while (total < buffer.Length && DateTime.UtcNow < deadline)
        {
            int read = await ReceiveAsync(buffer.Slice(total), timeout, ct);
            if (read <= 0) break;
            total += read;
        }

        return total;
    }

    /// <summary>
    /// 发送 HTTP 认证请求
    /// </summary>
    public async ValueTask<(string sessionId, byte[] key, byte[] sessionCounter, byte[] raw)> AuthenticateAsync(
        string host, string username, string password, string mac, CancellationToken ct = default)
    {
        // 认证流程：HTTP GET + 特定头部 + URL 参数。
        // 格式化 MAC 地址: XXXX-XXXX-XXXX
        var formattedMac = mac.Length == 12 
            ? $"{mac[..4]}-{mac[4..8]}-{mac[8..12]}"
            : mac;

        var url = $"/netextension/netextensionlogin.html?SelectLanguage=0&UserName={username}&Password={password}&MacAddress={formattedMac}&SVN_Seco_AaA=1";
        
        var sb = new StringBuilder();
        sb.Append($"GET {url} HTTP/1.1\r\n");
        sb.Append("Accept: image/gif, image/x-xbitmap, image/jpeg, image/pjpeg, application/msword, application/vnd.ms-excel, application/vnd.ms-powerpoint, */*\r\n");
        sb.Append("Accept-Language: zh-cn\r\n");
        sb.Append("Accept-Encoding: gzip, deflate\r\n");
        sb.Append("User-Agent: Mozilla/4.0 (compatible; MSIE 6.0; NT 5.1; SV1; .NET CLR 2.0.50727)\r\n");
        sb.Append("OS=Windows64\r\n");
        sb.Append($"Host: {host}\r\n");
        sb.Append("\r\n");

        var requestBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await SendAsync(requestBytes, ct);

        // 接收响应（允许多次读取，最长等待 5 秒）
        var responseBuffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            int totalRead = 0;
            var deadline = DateTime.UtcNow.AddSeconds(5);

            while (DateTime.UtcNow < deadline && totalRead < responseBuffer.Length && !ct.IsCancellationRequested)
            {
                int read = await ReceiveAsync(responseBuffer.AsMemory(totalRead, responseBuffer.Length - totalRead), 1500, ct);
                if (read > 0)
                {
                    totalRead += read;
                    if (totalRead >= 128) break; // 认证响应通常 ~166 字节
                }
                else
                {
                    if (totalRead > 0) break; // 已有部分数据且无更多数据 → 结束
                    await Task.Delay(50, ct);
                }
            }

            if (totalRead <= 0)
            {
                return ("", [], new byte[4], []);
            }

            var raw = responseBuffer.AsSpan(0, totalRead).ToArray();
            var (sessionId, key, counter) = ParseAuthResponseExtended(raw);
            return (sessionId, key, counter, raw);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(responseBuffer);
        }
    }

    /// <summary>解析认证响应（提取 SessionId/Key/SessionCounter）</summary>
    private static (string sessionId, byte[] key, byte[] sessionCounter) ParseAuthResponseExtended(ReadOnlySpan<byte> response)
    {
        string sessionId = "";
        byte[] key = [];
        byte[] sessionCounter = new byte[4];

        // 提取 Session Counter (偏移 4-7)
        if (response.Length >= 8)
        {
            response.Slice(4, 4).CopyTo(sessionCounter);
        }

        // 尝试从偏移 0x56 提取 Session ID (Base64)
        if (response.Length >= 0x56 + 48)
        {
            var sessionIdSpan = response.Slice(0x56, 48);
            sessionId = ExtractBase64(sessionIdSpan);
        }

        // 如果偏移提取失败，尝试全局搜索 Base64
        if (string.IsNullOrEmpty(sessionId))
        {
            sessionId = FindBase64InResponse(response);
        }

        if (!string.IsNullOrEmpty(sessionId))
        {
            // Session ID 的 Base64 解码就是 AES 密钥
            try
            {
                var fullKey = Convert.FromBase64String(sessionId);
                if (fullKey.Length >= 32)
                {
                    key = fullKey;
                }
                else if (fullKey.Length >= 16)
                {
                    key = fullKey[..16];
                }
            }
            catch
            {
                // Base64 解码失败
            }
        }

        return (sessionId, key, sessionCounter);
    }

    /// <summary>从字节片段中提取 Base64 字符串</summary>
    private static string ExtractBase64(ReadOnlySpan<byte> data)
    {
        var rawString = Encoding.ASCII.GetString(data);
        var filtered = new string(rawString
            .Where(c => char.IsLetterOrDigit(c) || c == '+' || c == '/' || c == '=')
            .ToArray());

        if (filtered.Length > 0 && filtered.Length % 4 != 0)
        {
            filtered += new string('=', 4 - (filtered.Length % 4));
        }

        return filtered;
    }

    /// <summary>在响应中扫描可疑 Base64 字符串</summary>
    private static string FindBase64InResponse(ReadOnlySpan<byte> response)
    {
        const int minLen = 44;
        for (int i = 0; i <= response.Length - minLen; i++)
        {
            var span = response.Slice(i, Math.Min(48, response.Length - i));
            var candidate = ExtractBase64(span);
            if (candidate.Length >= 44)
            {
                return candidate;
            }
        }

        return "";
    }

    /// <summary>
    /// 发送控制命令
    /// </summary>
    public async ValueTask SendControlCommandAsync(
        ReadOnlyMemory<byte> sessionCounter,
        ushort command,
        ReadOnlyMemory<byte> payload = default,
        CancellationToken ct = default)
    {
        int length = 16 + payload.Length;
        var packet = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var writer = new SpanWriter(packet);
            writer.WriteMagic();
            writer.WriteBytes(sessionCounter.Span);
            writer.WriteUInt16BE(command);
            writer.WriteUInt16BE((ushort)payload.Length);
            
            if (!payload.IsEmpty)
            {
                writer.WriteBytes(payload.Span);
            }

            await SendAsync(packet.AsMemory(0, length), ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(packet);
        }
    }

    /// <summary>
    /// 断开连接
    /// </summary>
    public async ValueTask DisconnectAsync()
    {
        if (_ssl is not null)
        {
            try { await _ssl.ShutdownAsync(); } catch { }
            await _ssl.DisposeAsync();
            _ssl = null;
        }

        _tcp?.Dispose();
        _tcp = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DisconnectAsync();
    }
}
