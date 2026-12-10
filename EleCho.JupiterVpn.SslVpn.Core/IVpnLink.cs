using System.Buffers;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN 链路抽象接口，用于读写 TUN 设备数据。
/// </summary>
public interface IVpnLink : IAsyncDisposable
{
    /// <summary>设备名称或标识。</summary>
    string Name { get; }

    /// <summary>
    /// 在指定时间内从 TUN 读取 IP 包。
    /// 返回正数表示包长度，0 表示正常超时，负数表示设备已关闭或读取失败。
    /// </summary>
    int ReadPacket(byte[] buffer, int timeoutMs);

    /// <summary>写入 IP 包到 TUN。</summary>
    bool WriteIpPacket(ReadOnlySpan<byte> ipPacket);
}

/// <summary>
/// WinTun 链路实现（Windows），直接读写 IP 包。
/// </summary>
public sealed class WintunLink : IVpnLink
{
    private readonly WintunDevice _tun;

    /// <summary>创建 WinTun 链路适配器。</summary>
    public WintunLink(WintunDevice tun)
    {
        _tun = tun;
    }

    /// <inheritdoc />
    public string Name => _tun.Name;

    /// <inheritdoc />
    public int ReadPacket(byte[] buffer, int timeoutMs) => _tun.ReadPacket(buffer, timeoutMs);

    /// <inheritdoc />
    public bool WriteIpPacket(ReadOnlySpan<byte> ipPacket)
    {
        if (ipPacket.Length == 0) return false;
        var buffer = ArrayPool<byte>.Shared.Rent(ipPacket.Length);
        try
        {
            ipPacket.CopyTo(buffer);
            return _tun.WritePacket(buffer, 0, ipPacket.Length) > 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _tun.DisposeAsync();
}

/// <summary>
/// macOS utun 链路实现（4 字节协议族头由设备层处理）。
/// </summary>
public sealed class MacUtunLink : IVpnLink
{
    private readonly MacUtunDevice _tun;

    /// <summary>创建 macOS utun 链路适配器。</summary>
    public MacUtunLink(MacUtunDevice tun)
    {
        _tun = tun;
    }

    /// <inheritdoc />
    public string Name => _tun.Name;

    /// <inheritdoc />
    public int ReadPacket(byte[] buffer, int timeoutMs) => _tun.ReadPacket(buffer, timeoutMs);

    /// <inheritdoc />
    public bool WriteIpPacket(ReadOnlySpan<byte> ipPacket) => _tun.WritePacket(ipPacket) > 0;

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _tun.DisposeAsync();
}

/// <summary>
/// Linux TUN 链路实现，直接读写 IP 包。
/// </summary>
public sealed class LinuxTunLink : IVpnLink
{
    private readonly LinuxTunDevice _tun;

    /// <summary>创建 Linux TUN 链路适配器。</summary>
    public LinuxTunLink(LinuxTunDevice tun)
    {
        _tun = tun;
    }

    /// <inheritdoc />
    public string Name => _tun.Name;

    /// <inheritdoc />
    public int ReadPacket(byte[] buffer, int timeoutMs) => _tun.ReadPacket(buffer, timeoutMs);

    /// <inheritdoc />
    public bool WriteIpPacket(ReadOnlySpan<byte> ipPacket)
    {
        if (ipPacket.Length == 0) return false;
        var buffer = ArrayPool<byte>.Shared.Rent(ipPacket.Length);
        try
        {
            ipPacket.CopyTo(buffer);
            return _tun.WritePacket(buffer, 0, ipPacket.Length) > 0;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _tun.DisposeAsync();
}
