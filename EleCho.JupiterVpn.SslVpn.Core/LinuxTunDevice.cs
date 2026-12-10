using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// Linux TUN 设备封装，通过 /dev/net/tun 创建虚拟网卡。
/// 需要 root 权限或 CAP_NET_ADMIN capability。
/// </summary>
public sealed class LinuxTunDevice : IAsyncDisposable
{
    #region Linux Native API

    private const string LIBC = "libc";

    // ioctl 请求码 (from linux/if_tun.h)
    // TUNSETIFF = _IOW('T', 202, int) = 0x400454ca
    private const uint TUNSETIFF = 0x400454ca;
    // TUNSETPERSIST = _IOW('T', 203, int) = 0x400454cb
    private const uint TUNSETPERSIST = 0x400454cb;
    // TUNSETOWNER = _IOW('T', 204, int) = 0x400454cc
    private const uint TUNSETOWNER = 0x400454cc;

    // IFF flags (from linux/if_tun.h)
    private const short IFF_TUN = 0x0001;
    private const short IFF_TAP = 0x0002;
    private const short IFF_NO_PI = 0x1000;  // 不包含包信息头
    private const short IFF_MULTI_QUEUE = 0x0100;

    // File open flags
    private const int O_RDWR = 2;
    private const int O_NONBLOCK = 0x800;
    private const int O_CLOEXEC = 0x80000;

    // Poll events
    private const short POLLIN = 0x0001;
    private const short POLLHUP = 0x0010;
    private const short POLLERR = 0x0008;
    private const short POLLNVAL = 0x0020;

    [DllImport(LIBC, SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPStr)] string pathname, int flags);

    [DllImport(LIBC, SetLastError = true)]
    private static extern int close(int fd);

    [DllImport(LIBC, SetLastError = true)]
    private static extern nint read(int fd, byte[] buf, nuint count);

    [DllImport(LIBC, SetLastError = true)]
    private static extern nint write(int fd, byte[] buf, nuint count);

    [DllImport(LIBC, SetLastError = true)]
    private static extern int ioctl(int fd, uint request, ref IfReq ifr);

    [DllImport(LIBC, SetLastError = true)]
    private static extern int poll(ref PollFd fds, uint nfds, int timeout);

    // pollfd 结构体
    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        /// <summary>文件描述符</summary>
        public int fd;
        /// <summary>监听事件</summary>
        public short events;
        /// <summary>返回事件</summary>
        public short revents;
    }

    // ifreq 结构体 (简化版，只包含需要的字段)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct IfReq
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        /// <summary>接口名称</summary>
        public string ifr_name;
        /// <summary>接口标志位</summary>
        public short ifr_flags;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 22)]
        /// <summary>填充字节</summary>
        public byte[] padding;
    }

    #endregion

    #region Constants

    /// <summary>TUN 设备路径</summary>
    private const string TUN_DEV_PATH = "/dev/net/tun";

    /// <summary>最大 IP 包大小</summary>
    public const int MAX_IP_PACKET_SIZE = 65535;

    /// <summary>默认 MTU</summary>
    public const int DEFAULT_MTU = 1500;

    #endregion

    #region Fields

    private int _fd = -1;
    private bool _disposed;

    /// <summary>设备名称</summary>
    public string Name { get; private set; }

    /// <summary>诊断日志输出</summary>
    public static Action<string>? DiagnosticsLog { get; set; }

    #endregion

    /// <summary>内部构造：由 Create 创建实例</summary>
    private LinuxTunDevice(string name, int fd)
    {
        Name = name;
        _fd = fd;
    }

    #region Static Methods

    /// <summary>检查是否在 Linux 上运行</summary>
    public static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    /// <summary>检查 TUN 设备是否可用</summary>
    public static bool IsAvailable()
    {
        if (!IsLinux) return false;
        return System.IO.File.Exists(TUN_DEV_PATH);
    }

    /// <summary>创建 TUN 设备</summary>
    /// <param name="name">设备名称（如 "tun0"），留空则自动分配</param>
    public static LinuxTunDevice? Create(string name = "")
    {
        if (!IsLinux)
        {
            DiagnosticsLog?.Invoke("LinuxTun: not running on Linux");
            return null;
        }

        // 打开 /dev/net/tun (使用非阻塞模式)
        int fd = open(TUN_DEV_PATH, O_RDWR | O_NONBLOCK | O_CLOEXEC);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            DiagnosticsLog?.Invoke($"LinuxTun: failed to open {TUN_DEV_PATH}, errno={errno}");
            return null;
        }

        // 配置 TUN 设备
        var ifr = new IfReq
        {
            ifr_name = string.IsNullOrEmpty(name) ? "" : name,
            ifr_flags = IFF_TUN | IFF_NO_PI,  // TUN 模式，不带包信息头
            padding = new byte[22]
        };

        int ret = ioctl(fd, TUNSETIFF, ref ifr);
        if (ret < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            DiagnosticsLog?.Invoke($"LinuxTun: ioctl TUNSETIFF failed, errno={errno}");
            close(fd);
            return null;
        }

        // 获取分配的设备名称
        string actualName = ifr.ifr_name.TrimEnd('\0');
        DiagnosticsLog?.Invoke($"LinuxTun: created device '{actualName}' (fd={fd})");

        return new LinuxTunDevice(actualName, fd);
    }

    #endregion

    #region Configuration

    /// <summary>配置 IP 地址</summary>
    public async Task<bool> ConfigureIpAsync(string ipAddress, string netmask, CancellationToken ct = default)
    {
        if (_disposed || _fd < 0) return false;

        // 使用 ip 命令配置
        // ip addr add {ip}/{prefix} dev {name}
        var prefix = NetmaskToPrefixLength(netmask);
        
        // 先启用接口
        var upResult = await RunCommandAsync("ip", $"link set {Name} up", ct);
        if (!upResult)
        {
            DiagnosticsLog?.Invoke($"LinuxTun: failed to bring up {Name}");
            return false;
        }

        // 添加 IP 地址
        var addResult = await RunCommandAsync("ip", $"addr add {ipAddress}/{prefix} dev {Name}", ct);
        if (!addResult)
        {
            DiagnosticsLog?.Invoke($"LinuxTun: failed to add IP {ipAddress}/{prefix}");
            return false;
        }

        DiagnosticsLog?.Invoke($"LinuxTun: configured {Name} with {ipAddress}/{prefix}");
        return true;
    }

    /// <summary>设置 MTU</summary>
    public async Task<bool> SetMtuAsync(int mtu, CancellationToken ct = default)
    {
        if (_disposed || _fd < 0) return false;
        return await RunCommandAsync("ip", $"link set {Name} mtu {mtu}", ct);
    }

    /// <summary>添加路由</summary>
    public async Task<bool> AddRouteAsync(string network, string netmask, string? gateway = null, CancellationToken ct = default)
    {
        if (_disposed || _fd < 0) return false;

        var prefix = NetmaskToPrefixLength(netmask);
        string cmd;
        if (string.IsNullOrEmpty(gateway))
        {
            cmd = $"route add {network}/{prefix} dev {Name}";
        }
        else
        {
            cmd = $"route add {network}/{prefix} via {gateway} dev {Name}";
        }

        return await RunCommandAsync("ip", cmd, ct);
    }

    #endregion

    #region Packet I/O

    /// <summary>读取 IP 包（使用 poll 实现超时，避免永久阻塞）</summary>
    /// <param name="buffer">接收缓冲区</param>
    /// <param name="timeoutMs">超时毫秒数，默认 100ms</param>
    public int ReadPacket(byte[] buffer, int timeoutMs = 100)
    {
        if (_disposed || _fd < 0) return -1;

        // 使用 poll 等待数据可读，避免永久阻塞
        var pfd = new PollFd
        {
            fd = _fd,
            events = POLLIN,
            revents = 0
        };

        int pollResult = poll(ref pfd, 1, timeoutMs);
        
        // poll 返回 0 是正常空闲超时，不代表设备异常。
        if (pollResult == 0)
            return 0;

        if (pollResult < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == 4) // EINTR
                return 0;

            DiagnosticsLog?.Invoke($"LinuxTun: poll error, errno={errno}");
            return -1;
        }

        // 检查是否有错误或挂起
        if ((pfd.revents & (POLLHUP | POLLERR | POLLNVAL)) != 0)
        {
            DiagnosticsLog?.Invoke($"LinuxTun: poll reported device error, revents=0x{pfd.revents:X}");
            return -1;
        }

        // 有数据可读
        if ((pfd.revents & POLLIN) == 0)
        {
            return 0;
        }

        nint bytesRead = read(_fd, buffer, (nuint)buffer.Length);
        if (bytesRead < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno != 4 && errno != 11) // EINTR, EAGAIN
            {
                DiagnosticsLog?.Invoke($"LinuxTun: read error, errno={errno}");
                return -1;
            }
            return 0;
        }

        return bytesRead == 0 ? -1 : (int)bytesRead;
    }

    /// <summary>写入 IP 包</summary>
    public int WritePacket(byte[] buffer, int offset, int length)
    {
        if (_disposed || _fd < 0 || length <= 0) return 0;

        byte[] writeBuffer;
        if (offset == 0)
        {
            writeBuffer = buffer;
        }
        else
        {
            writeBuffer = new byte[length];
            Array.Copy(buffer, offset, writeBuffer, 0, length);
        }

        nint bytesWritten = write(_fd, writeBuffer, (nuint)length);
        if (bytesWritten < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            DiagnosticsLog?.Invoke($"LinuxTun: write error, errno={errno}");
            return 0;
        }

        return (int)bytesWritten;
    }

    /// <summary>写入 IP 包（从 Span）</summary>
    public int WritePacket(ReadOnlySpan<byte> data)
    {
        if (_disposed || _fd < 0 || data.Length <= 0) return 0;

        var buffer = data.ToArray();
        return WritePacket(buffer, 0, buffer.Length);
    }

    #endregion

    #region Dispose

    /// <summary>释放 TUN 设备</summary>
    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;

        if (_fd >= 0)
        {
            DiagnosticsLog?.Invoke($"LinuxTun: closing device '{Name}' (fd={_fd})");
            close(_fd);
            _fd = -1;
        }

        return ValueTask.CompletedTask;
    }

    #endregion

    #region Helpers

    /// <summary>执行系统命令（best-effort）</summary>
    private static async Task<bool> RunCommandAsync(string command, string arguments, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = command,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = System.Diagnostics.Process.Start(psi);
            if (process == null) return false;

            await process.WaitForExitAsync(ct);
            
            if (process.ExitCode != 0)
            {
                var stderr = await process.StandardError.ReadToEndAsync(ct);
                if (!string.IsNullOrWhiteSpace(stderr))
                {
                    DiagnosticsLog?.Invoke($"LinuxTun: {command} {arguments} failed: {stderr.Trim()}");
                }
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            DiagnosticsLog?.Invoke($"LinuxTun: {command} exception: {ex.Message}");
            return false;
        }
    }

    /// <summary>子网掩码转换为前缀长度</summary>
    private static int NetmaskToPrefixLength(string netmask)
    {
        var parts = netmask.Split('.');
        if (parts.Length != 4) return 24;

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

    #endregion
}
