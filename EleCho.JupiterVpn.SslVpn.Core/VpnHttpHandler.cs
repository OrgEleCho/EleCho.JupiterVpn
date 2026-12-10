// EleCho.JupiterVpn.SslVpn.Core - HTTP 客户端处理器
// 通过 VPN 隧道进行 HTTP 请求

using System.Net;
using System.Net.Http;
using System.Text;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN HTTP 处理器 - 通过 VPN 隧道进行 HTTP 请求
/// </summary>
public sealed class VpnHttpHandler : HttpMessageHandler
{
    // 创建 TCP 连接的回调。
    private readonly Func<string, int, ValueTask<VpnTcpConnection>> _createConnection;
    // 本地 IP。
    private readonly string _localIp;
    // 端口递增计数。
    private ushort _nextPort = 10000;
    // 端口锁。
    private readonly Lock _portLock = new();

    /// <summary>创建基于 VPN 隧道的 HTTP 处理器</summary>
    public VpnHttpHandler(string localIp, Func<string, int, ValueTask<VpnTcpConnection>> createConnection)
    {
        _localIp = localIp;
        _createConnection = createConnection;
    }

    /// <summary>通过 VPN 隧道发送 HTTP 请求</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri ?? throw new ArgumentException("RequestUri is null");
        var host = uri.Host;
        var port = uri.Port > 0 ? uri.Port : 80;

        // 解析主机名为 IP
        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        var ip = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            ?? throw new HttpRequestException($"Cannot resolve {host}");

        // 创建 TCP 连接
        await using var conn = await _createConnection(ip.ToString(), port);
        
        if (!await conn.ConnectAsync(10000, ct))
        {
            throw new HttpRequestException("Failed to establish TCP connection");
        }

        // 构建 HTTP 请求
        var requestText = await BuildHttpRequestAsync(request, host);
        await conn.SendAsync(Encoding.ASCII.GetBytes(requestText), ct);

        // 接收响应
        var responseBytes = await conn.ReceiveAsync(30000, ct);
        
        if (responseBytes.Length == 0)
        {
            throw new HttpRequestException("No response received");
        }

        // 解析 HTTP 响应
        return ParseHttpResponse(responseBytes);
    }

    /// <summary>获取下一个本地端口</summary>
    private ushort GetNextPort()
    {
        lock (_portLock)
        {
            var port = _nextPort++;
            if (_nextPort > 60000) _nextPort = 10000;
            return port;
        }
    }

    /// <summary>构建原始 HTTP 请求文本</summary>
    private static async Task<string> BuildHttpRequestAsync(HttpRequestMessage request, string host)
    {
        var sb = new StringBuilder();
        
        // 请求行
        sb.Append(request.Method.Method);
        sb.Append(' ');
        sb.Append(request.RequestUri?.PathAndQuery ?? "/");
        sb.AppendLine(" HTTP/1.1");

        // Host 头
        sb.AppendLine($"Host: {host}");

        // 其他头
        foreach (var header in request.Headers)
        {
            sb.AppendLine($"{header.Key}: {string.Join(", ", header.Value)}");
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                sb.AppendLine($"{header.Key}: {string.Join(", ", header.Value)}");
            }
        }

        // 默认头
        if (!request.Headers.Contains("Connection"))
        {
            sb.AppendLine("Connection: close");
        }
        if (!request.Headers.Contains("User-Agent"))
        {
            // 协议兼容字段：服务端按官方客户端的 User-Agent 识别请求，不要改成本项目的名字。
            sb.AppendLine("User-Agent: UniVPN/2.0");
        }

        sb.AppendLine();

        // Body
        if (request.Content is not null)
        {
            var content = await request.Content.ReadAsStringAsync();
            sb.Append(content);
        }

        return sb.ToString();
    }

    /// <summary>解析原始 HTTP 响应</summary>
    private static HttpResponseMessage ParseHttpResponse(byte[] data)
    {
        var text = Encoding.ASCII.GetString(data);
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);

        if (lines.Length == 0)
        {
            throw new HttpRequestException("Invalid HTTP response");
        }

        // 解析状态行
        var statusLine = lines[0].Split(' ', 3);
        if (statusLine.Length < 2)
        {
            throw new HttpRequestException("Invalid status line");
        }

        var statusCode = int.Parse(statusLine[1]);
        var response = new HttpResponseMessage((HttpStatusCode)statusCode);

        if (statusLine.Length >= 3)
        {
            response.ReasonPhrase = statusLine[2];
        }

        // 解析头部
        int bodyStart = 1;
        for (int i = 1; i < lines.Length; i++)
        {
            if (string.IsNullOrEmpty(lines[i]))
            {
                bodyStart = i + 1;
                break;
            }

            var colonIdx = lines[i].IndexOf(':');
            if (colonIdx > 0)
            {
                var name = lines[i][..colonIdx].Trim();
                var value = lines[i][(colonIdx + 1)..].Trim();
                
                try
                {
                    response.Headers.TryAddWithoutValidation(name, value);
                }
                catch
                {
                    // 某些头可能需要添加到 Content.Headers
                }
            }
        }

        // Body
        if (bodyStart < lines.Length)
        {
            var body = string.Join("\n", lines.Skip(bodyStart));
            response.Content = new StringContent(body);
        }
        else
        {
            response.Content = new StringContent("");
        }

        return response;
    }
}
