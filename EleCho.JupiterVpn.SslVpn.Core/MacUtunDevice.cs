using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// macOS utun 设备封装（内核自带的三层 TUN，无需安装驱动）。创建与配置需要 root，由特权助手代办。
/// </summary>
/// <remarks>
/// 创建流程与 wireguard-go tun_darwin.go 一致：
/// socket(AF_SYSTEM, SOCK_DGRAM, SYSPROTO_CONTROL) → ioctl(CTLIOCGINFO, "com.apple.net.utun_control")
/// → connect(sockaddr_ctl{sc_unit=0 自动分配}) → getsockopt(SYSPROTO_CONTROL, UTUN_OPT_IFNAME) 取得 utunN。
/// 收发的每个包前面都有 4 字节大端协议族头（AF_INET=2 / AF_INET6=30）。
/// 常量取自 XNU 头文件：sys/kern_control.h、sys/sys_domain.h、net/if_utun.h、sys/socket.h、sys/ioccom.h。
/// 关闭 fd 后内核自动销毁 utunN，挂在其上的路由随之删除。
/// </remarks>
public sealed class MacUtunDevice : IAsyncDisposable
{
    #region Darwin Native API

    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    private const int AF_INET = 2;
    private const int AF_INET6 = 30;
    private const int AF_SYSTEM = 32;
    private const int SOCK_DGRAM = 2;
    private const int SYSPROTO_CONTROL = 2;
    private const ushort AF_SYS_CONTROL = 2;
    private const int UTUN_OPT_IFNAME = 2;
    private const string UTUN_CONTROL_NAME = "com.apple.net.utun_control";
    private const int MAX_KCTL_NAME = 96;

    // CTLIOCGINFO = _IOWR('N', 3, struct ctl_info)
    //             = IOC_INOUT(0xC0000000) | (sizeof(ctl_info)=100 & 0x1fff) << 16 | 'N' << 8 | 3
    private const ulong CTLIOCGINFO = 0xC0644E03;

    private const short POLLIN = 0x0001;
    private const short POLLERR = 0x0008;
    private const short POLLHUP = 0x0010;
    private const short POLLNVAL = 0x0020;

    private const int EINTR = 4;
    private const int EAGAIN = 35;
    private const int EPERM = 1;

    private const int PacketHeaderSize = 4;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CtlInfo
    {
        public uint ctl_id;
        public fixed byte ctl_name[MAX_KCTL_NAME];
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct SockaddrCtl
    {
        public byte sc_len;
        public byte sc_family;
        public ushort ss_sysaddr;
        public uint sc_id;
        public uint sc_unit;
        public fixed uint sc_reserved[5];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [DllImport(LibSystem, SetLastError = true)]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe int connect(int socket, SockaddrCtl* address, uint addressLen);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe int getsockopt(int socket, int level, int optionName, byte* optionValue, uint* optionLen);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern int close(int fd);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe nint read(int fd, byte* buffer, nuint count);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe nint write(int fd, byte* buffer, nuint count);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe int poll(PollFd* fds, uint nfds, int timeout);

    // ioctl(int, unsigned long, ...) 是变参函数。Apple arm64 ABI 把变参全部放在栈上（第一个变参位于 [sp+0]），
    // 而 P/Invoke 按普通函数传参（前 8 个整型参数走 x0-x7）。.NET 不支持变参 P/Invoke，
    // 运行时团队给出的变通方案是用 6 个占位参数填满 x2-x7，使真正的参数落到栈上。
    // x64 上变参与普通参数传法一致，直接声明即可。参见 https://github.com/dotnet/runtime/issues/48752
    [DllImport(LibSystem, EntryPoint = "ioctl", SetLastError = true)]
    private static extern unsafe int ioctl_x64(int fd, ulong request, CtlInfo* arg);

    [DllImport(LibSystem, EntryPoint = "ioctl", SetLastError = true)]
    private static extern unsafe int ioctl_arm64(int fd, ulong request,
        nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, CtlInfo* arg);

    private static unsafe int IoctlCtlInfo(int fd, CtlInfo* info)
        => RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? ioctl_arm64(fd, CTLIOCGINFO, 0, 0, 0, 0, 0, 0, info)
            : ioctl_x64(fd, CTLIOCGINFO, info);

    #endregion

    private int _fd;
    private int _disposeState;

    /// <summary>接口名称（utunN）</summary>
    public string Name { get; }

    /// <summary>诊断日志输出</summary>
    public static Action<string>? DiagnosticsLog { get; set; }

    /// <summary>是否运行在 macOS 上</summary>
    public static bool IsMacOS => OperatingSystem.IsMacOS();

    private MacUtunDevice(string name, int fd)
    {
        Name = name;
        _fd = fd;
    }

    /// <summary>utun 由内核提供，macOS 上总是可用。</summary>
    public static bool IsAvailable() => IsMacOS;

    /// <summary>
    /// 创建 utun 设备（由内核分配编号）。当前进程是 root 时直接创建；
    /// 否则通过特权助手创建并接收其转交的文件描述符（GUI 不以 root 运行，见 <see cref="MacPrivilegedHelper"/>）。
    /// </summary>
    public static async Task<MacUtunDevice?> CreateAsync(CancellationToken ct = default)
    {
        if (!IsMacOS)
        {
            DiagnosticsLog?.Invoke("MacUtun: not running on macOS");
            return null;
        }

        if (Environment.IsPrivilegedProcess)
        {
            if (!CreateLocal(out var name, out var fd, out var error))
            {
                DiagnosticsLog?.Invoke($"MacUtun: {error}");
                return null;
            }

            DiagnosticsLog?.Invoke($"MacUtun: created '{name}' (fd={fd})");
            return new MacUtunDevice(name, fd);
        }

        try
        {
            var (helperName, helperFd) = await MacPrivilegedHelper.Client.Shared.CreateUtunAsync(ct);
            DiagnosticsLog?.Invoke($"MacUtun: created '{helperName}' via privileged helper (fd={helperFd})");
            return new MacUtunDevice(helperName, helperFd);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticsLog?.Invoke($"MacUtun: {ex.Message}");
            return null;
        }
    }

    /// <summary>在当前（root）进程内创建 utun。成功时调用方负责关闭 <paramref name="fd"/>。</summary>
    internal static unsafe bool CreateLocal(out string name, out int fd, out string? error)
    {
        name = "";
        error = null;
        fd = socket(AF_SYSTEM, SOCK_DGRAM, SYSPROTO_CONTROL);
        if (fd < 0)
        {
            error = $"socket(AF_SYSTEM) failed, errno={Marshal.GetLastPInvokeError()}";
            return false;
        }

        try
        {
            var info = new CtlInfo();
            var nameBytes = Encoding.ASCII.GetBytes(UTUN_CONTROL_NAME);
            for (int i = 0; i < nameBytes.Length; i++)
                info.ctl_name[i] = nameBytes[i];

            if (IoctlCtlInfo(fd, &info) < 0)
            {
                error = $"ioctl(CTLIOCGINFO) failed, errno={Marshal.GetLastPInvokeError()}";
                return Fail(ref fd);
            }

            var addr = new SockaddrCtl
            {
                sc_len = (byte)sizeof(SockaddrCtl),
                sc_family = AF_SYSTEM,
                ss_sysaddr = AF_SYS_CONTROL,
                sc_id = info.ctl_id,
                sc_unit = 0, // 0 = 由内核选择下一个空闲的 utunN
            };

            if (connect(fd, &addr, (uint)sizeof(SockaddrCtl)) < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                error = errno == EPERM
                    ? "connect failed (EPERM)：创建 utun 需要 root 权限"
                    : $"connect failed, errno={errno}";
                return Fail(ref fd);
            }

            const int ifNameSize = 32; // IFNAMSIZ = 16，留足余量
            var nameBuffer = stackalloc byte[ifNameSize];
            uint nameLen = ifNameSize;
            if (getsockopt(fd, SYSPROTO_CONTROL, UTUN_OPT_IFNAME, nameBuffer, &nameLen) < 0)
            {
                error = $"getsockopt(UTUN_OPT_IFNAME) failed, errno={Marshal.GetLastPInvokeError()}";
                return Fail(ref fd);
            }

            name = Encoding.ASCII.GetString(nameBuffer, (int)Math.Min(nameLen, ifNameSize)).TrimEnd('\0');
            return true;
        }
        catch (Exception ex)
        {
            error = $"create exception - {ex.Message}";
            return Fail(ref fd);
        }

        static bool Fail(ref int fd)
        {
            close(fd);
            fd = -1;
            return false;
        }
    }

    #region Configuration

    /// <summary>
    /// 配置 IPv4 地址、MTU 并启用接口。utun 是点对点接口，目的地址填自身地址（与 OpenVPN 在 macOS 上的做法一致），
    /// 同时显式添加所在子网的路由（点对点接口不会自动生成子网路由）。
    /// </summary>
    public async Task<bool> ConfigureIpAsync(string ipAddress, string netmask, int mtu, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposeState) != 0) return false;

        string[] args = mtu > 0
            ? [Name, "inet", ipAddress, ipAddress, "netmask", netmask, "mtu", mtu.ToString(), "up"]
            : [Name, "inet", ipAddress, ipAddress, "netmask", netmask, "up"];
        if (!await RunCommandAsync("/sbin/ifconfig", args, ct))
            return false;

        var prefix = NetmaskToPrefixLength(netmask);
        if (prefix is > 0 and < 32 && TryGetNetworkAddress(ipAddress, netmask, out var network))
        {
            // 子网路由失败不影响主地址，记录即可
            await AddRouteAsync(network, prefix, ct);
        }

        DiagnosticsLog?.Invoke($"MacUtun: configured {Name} with {ipAddress}/{prefix}{(mtu > 0 ? $", mtu {mtu}" : "")}");
        return true;
    }

    /// <summary>设置 MTU</summary>
    public Task<bool> SetMtuAsync(int mtu, CancellationToken ct = default)
        => RunCommandAsync("/sbin/ifconfig", [Name, "mtu", mtu.ToString()], ct);

    /// <summary>读取接口当前 MTU（解析 ifconfig 输出，失败返回 null）</summary>
    public async Task<int?> TryGetMtuAsync(CancellationToken ct = default)
    {
        var output = await RunCommandCaptureAsync("/sbin/ifconfig", [Name], ct);
        if (output is null) return null;

        var index = output.IndexOf(" mtu ", StringComparison.Ordinal);
        if (index < 0) return null;

        var span = output.AsSpan(index + 5);
        var end = 0;
        while (end < span.Length && char.IsAsciiDigit(span[end])) end++;
        return int.TryParse(span[..end], out var mtu) ? mtu : null;
    }

    /// <summary>
    /// 添加经由本 utun 的路由。0.0.0.0/0 会拆成 0.0.0.0/1 + 128.0.0.0/1（与 wg-quick 相同），
    /// 这样无需删除系统原有默认路由，断开后关闭 utun 即自动恢复。
    /// </summary>
    public async Task<bool> AddRouteAsync(string network, int prefixLength, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposeState) != 0) return false;

        if (prefixLength == 0)
        {
            var low = await RunCommandAsync("/sbin/route", ["-q", "-n", "add", "-inet", "0.0.0.0/1", "-interface", Name], ct);
            var high = await RunCommandAsync("/sbin/route", ["-q", "-n", "add", "-inet", "128.0.0.0/1", "-interface", Name], ct);
            return low && high;
        }

        return await RunCommandAsync("/sbin/route", ["-q", "-n", "add", "-inet", $"{network}/{prefixLength}", "-interface", Name], ct);
    }

    /// <summary>删除经由本 utun 的路由</summary>
    public async Task<bool> DeleteRouteAsync(string network, int prefixLength, CancellationToken ct = default)
    {
        if (prefixLength == 0)
        {
            var low = await RunCommandAsync("/sbin/route", ["-q", "-n", "delete", "-inet", "0.0.0.0/1", "-interface", Name], ct);
            var high = await RunCommandAsync("/sbin/route", ["-q", "-n", "delete", "-inet", "128.0.0.0/1", "-interface", Name], ct);
            return low && high;
        }

        return await RunCommandAsync("/sbin/route", ["-q", "-n", "delete", "-inet", $"{network}/{prefixLength}", "-interface", Name], ct);
    }

    #endregion

    #region Server bypass route

    /// <summary>
    /// 读取系统当前 IPv4 默认网关（解析 netstat -nr -f inet，跳过 link# 形式，与 wg-quick collect_gateways 相同）。
    /// 必须在添加隧道路由之前调用。
    /// </summary>
    public static async Task<string?> GetDefaultGatewayAsync(CancellationToken ct = default)
    {
        var output = await RunCommandCaptureAsync("/usr/sbin/netstat", ["-nr", "-f", "inet"], ct);
        if (output is null) return null;

        foreach (var line in output.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[0] == "default" && !parts[1].StartsWith("link#", StringComparison.Ordinal))
                return parts[1];
        }

        return null;
    }

    /// <summary>添加经由原默认网关的主机路由（用于 VPN 服务器地址，防止被隧道路由覆盖形成回环）</summary>
    public static Task<bool> AddHostRouteViaGatewayAsync(string host, string gateway, CancellationToken ct = default)
        => RunCommandAsync("/sbin/route", ["-q", "-n", "add", "-inet", host, "-gateway", gateway], ct);

    /// <summary>删除主机路由</summary>
    public static Task<bool> DeleteHostRouteAsync(string host, CancellationToken ct = default)
        => RunCommandAsync("/sbin/route", ["-q", "-n", "delete", "-inet", host], ct);

    #endregion

    #region Packet I/O

    /// <summary>读取一个 IPv4 包（poll 超时）。返回包长度，0 表示超时/非 IPv4，负数表示设备异常。</summary>
    public unsafe int ReadPacket(byte[] buffer, int timeoutMs = 100)
    {
        var fd = Volatile.Read(ref _fd);
        if (Volatile.Read(ref _disposeState) != 0 || fd < 0) return -1;

        var pfd = new PollFd { fd = fd, events = POLLIN };
        int pollResult = poll(&pfd, 1, timeoutMs);
        if (pollResult == 0)
            return 0;

        if (pollResult < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == EINTR) return 0;
            DiagnosticsLog?.Invoke($"MacUtun: poll error, errno={errno}");
            return -1;
        }

        if ((pfd.revents & (POLLHUP | POLLERR | POLLNVAL)) != 0)
        {
            DiagnosticsLog?.Invoke($"MacUtun: poll reported device error, revents=0x{pfd.revents:X}");
            return -1;
        }

        if ((pfd.revents & POLLIN) == 0)
            return 0;

        var frame = ArrayPool<byte>.Shared.Rent(buffer.Length + PacketHeaderSize);
        try
        {
            nint n;
            fixed (byte* p = frame)
                n = read(fd, p, (nuint)(buffer.Length + PacketHeaderSize));

            if (n < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno is EINTR or EAGAIN) return 0;
                DiagnosticsLog?.Invoke($"MacUtun: read error, errno={errno}");
                return -1;
            }

            if (n == 0) return -1;
            if (n <= PacketHeaderSize) return 0;

            // 隧道只承载 IPv4；系统发往 utun 的 IPv6 包直接丢弃。
            var family = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(0, PacketHeaderSize));
            if (family != AF_INET) return 0;

            var length = (int)n - PacketHeaderSize;
            Buffer.BlockCopy(frame, PacketHeaderSize, buffer, 0, length);
            return length;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    /// <summary>写入一个 IP 包（自动添加 4 字节协议族头）</summary>
    public unsafe int WritePacket(ReadOnlySpan<byte> packet)
    {
        var fd = Volatile.Read(ref _fd);
        if (Volatile.Read(ref _disposeState) != 0 || fd < 0 || packet.Length == 0) return 0;

        uint family = (packet[0] >> 4) switch
        {
            4 => AF_INET,
            6 => AF_INET6,
            _ => 0,
        };
        if (family == 0) return 0;

        var frameLength = packet.Length + PacketHeaderSize;
        var frame = ArrayPool<byte>.Shared.Rent(frameLength);
        try
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, PacketHeaderSize), family);
            packet.CopyTo(frame.AsSpan(PacketHeaderSize));

            nint n;
            fixed (byte* p = frame)
                n = write(fd, p, (nuint)frameLength);

            if (n < 0)
            {
                DiagnosticsLog?.Invoke($"MacUtun: write error, errno={Marshal.GetLastPInvokeError()}");
                return 0;
            }

            return Math.Max(0, (int)n - PacketHeaderSize);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    #endregion

    #region Dispose

    /// <summary>关闭 utun（内核随之销毁接口及其路由）</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
            return ValueTask.CompletedTask;

        var fd = Interlocked.Exchange(ref _fd, -1);
        if (fd >= 0)
        {
            DiagnosticsLog?.Invoke($"MacUtun: closing '{Name}' (fd={fd})");
            close(fd);
        }

        return ValueTask.CompletedTask;
    }

    #endregion

    #region Helpers

    /// <summary>执行 ifconfig/route 等需要 root 的命令：root 进程直接执行，否则交给特权助手。</summary>
    private static async Task<bool> RunCommandAsync(string command, string[] args, CancellationToken ct)
    {
        var (exitCode, _, stderr) = Environment.IsPrivilegedProcess || command == "/usr/sbin/netstat"
            ? await RunProcessAsync(command, args, ct)
            : await MacPrivilegedHelper.Client.Shared.RunAsync(command, args, ct);

        var commandLine = $"{Path.GetFileName(command)} {string.Join(' ', args)}";
        if (exitCode == 0)
        {
            DiagnosticsLog?.Invoke($"MacUtun: {commandLine} -> OK");
            return true;
        }

        DiagnosticsLog?.Invoke($"MacUtun: {commandLine} failed (exit={exitCode}): {stderr?.Trim()}");
        return false;
    }

    /// <summary>执行只读查询命令（无需 root），失败返回 null。</summary>
    private static async Task<string?> RunCommandCaptureAsync(string command, string[] args, CancellationToken ct)
    {
        var (exitCode, stdout, _) = await RunProcessAsync(command, args, ct);
        return exitCode == 0 ? stdout : null;
    }

    private static async Task<(int exitCode, string? stdout, string? stderr)> RunProcessAsync(string command, string[] args, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return (-1, null, "Process.Start returned null");

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, null, ex.Message);
        }
    }

    internal static int NetmaskToPrefixLength(string netmask)
    {
        if (!System.Net.IPAddress.TryParse(netmask, out var mask)) return 32;
        var value = BinaryPrimitives.ReadUInt32BigEndian(mask.GetAddressBytes());
        return System.Numerics.BitOperations.PopCount(value);
    }

    private static bool TryGetNetworkAddress(string ipAddress, string netmask, out string network)
    {
        network = "";
        if (!System.Net.IPAddress.TryParse(ipAddress, out var ip) || !System.Net.IPAddress.TryParse(netmask, out var mask))
            return false;

        var ipBytes = ip.GetAddressBytes();
        var maskBytes = mask.GetAddressBytes();
        if (ipBytes.Length != 4 || maskBytes.Length != 4) return false;

        for (int i = 0; i < 4; i++)
            ipBytes[i] &= maskBytes[i];

        network = new System.Net.IPAddress(ipBytes).ToString();
        return true;
    }

    #endregion
}
