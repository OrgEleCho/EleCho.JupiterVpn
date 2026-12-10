using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// macOS 特权助手：GUI 以普通用户运行，只把需要 root 的操作交给一个无界面的 root 进程。
/// </summary>
/// <remarks>
/// Apple 不支持以 root 运行 GUI 程序（Ventura 起窗口可能无法显示），推荐把特权操作拆到单独进程。
/// 架构与 Tunnelblick（tunnelblickd + Unix 域套接字）相同，但助手按需启动、随 GUI 退出，不做常驻安装：
/// <list type="number">
/// <item>GUI 首次需要时通过 osascript「do shell script … with administrator privileges」以 root 启动
///       同一可执行文件的 <c>--mac-helper</c> 模式（系统标准管理员密码框）。</item>
/// <item>助手在用户私有临时目录（$TMPDIR，权限 0700）创建 Unix 套接字，chmod 0600 并 chown 给该用户，
///       只接受一个连接，并用 getpeereid 校验对端 uid。</item>
/// <item>助手创建 utun 后用 SCM_RIGHTS 把文件描述符交给 GUI，此后收发包无需 root；
///       ifconfig / route 由助手按白名单代为执行。</item>
/// <item>GUI 断开（含崩溃）后助手删除自己添加的网关主机路由并退出。</item>
/// </list>
/// 帧格式：4 字节大端长度 + UTF-8 JSON。
/// </remarks>
public static class MacPrivilegedHelper
{
    /// <summary>以助手模式启动可执行文件时的第一个参数。</summary>
    public const string HelperArgument = "--mac-helper";

    private const int MaxFrameSize = 1024 * 1024;
    private static readonly TimeSpan AcceptTimeout = TimeSpan.FromMinutes(2);

    #region Darwin Native API

    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const int SOL_SOCKET = 0xffff;
    private const int SCM_RIGHTS = 0x01;
    private const int MSG_CTRUNC = 0x20;
    private const short POLLIN = 0x0001;
    // CMSG 按 4 字节对齐（__DARWIN_ALIGN32）：CMSG_DATA 偏移 12，CMSG_SPACE(sizeof(int)) = CMSG_LEN(sizeof(int)) = 16
    private const int CmsgHeaderSize = 12;
    private const int CmsgFdSpace = 16;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct IoVec
    {
        public void* iov_base;
        public nuint iov_len;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MsgHdr
    {
        public void* msg_name;
        public uint msg_namelen;
        public IoVec* msg_iov;
        public int msg_iovlen;
        public void* msg_control;
        public uint msg_controllen;
        public int msg_flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int fd;
        public short events;
        public short revents;
    }

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe nint sendmsg(int socket, MsgHdr* message, int flags);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe nint recvmsg(int socket, MsgHdr* message, int flags);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe int poll(PollFd* fds, uint nfds, int timeout);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern unsafe int getpeereid(int socket, uint* euid, uint* egid);

    [DllImport(LibSystem)]
    private static extern uint getuid();

    [DllImport(LibSystem, SetLastError = true)]
    private static extern int chown([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint owner, uint group);

    [DllImport(LibSystem, SetLastError = true)]
    private static extern int close(int fd);

    #endregion

    #region Server (root)

    /// <summary>
    /// 助手进程入口：<c>&lt;exe&gt; --mac-helper &lt;socketPath&gt; &lt;ownerUid&gt;</c>。返回进程退出码。
    /// </summary>
    public static int RunServer(string[] args)
    {
        if (!OperatingSystem.IsMacOS())
            return 2;
        if (args.Length < 3 || args[0] != HelperArgument || !uint.TryParse(args[2], out var ownerUid))
        {
            Console.Error.WriteLine("usage: --mac-helper <socketPath> <ownerUid>");
            return 2;
        }
        if (!Environment.IsPrivilegedProcess)
        {
            Console.Error.WriteLine("helper must run as root");
            return 3;
        }

        var socketPath = args[1];
        if (!Path.IsPathFullyQualified(socketPath) || !socketPath.EndsWith(".sock", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("invalid socket path");
            return 2;
        }

        var addedGatewayRoutes = new List<string>();
        try
        {
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            if (File.Exists(socketPath))
                File.Delete(socketPath);
            listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.SetUnixFileMode(socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (chown(socketPath, ownerUid, uint.MaxValue) != 0)
                throw new IOException($"chown socket failed, errno={Marshal.GetLastPInvokeError()}");
            listener.Listen(1);
            Console.WriteLine($"helper listening on {socketPath} for uid {ownerUid}");

            if (!listener.Poll((int)AcceptTimeout.TotalMicroseconds, SelectMode.SelectRead))
            {
                Console.Error.WriteLine("no client connected, exiting");
                return 4;
            }

            using var connection = listener.Accept();
            // 只服务一个客户端：连上后立即删除套接字路径，其他进程无法再连接。
            TryDelete(socketPath);

            if (!IsPeerAllowed(connection, ownerUid, out var peerUid))
            {
                Console.Error.WriteLine($"rejected peer uid {peerUid}");
                return 5;
            }

            Console.WriteLine($"client connected (uid {peerUid})");
            ServeClient(connection, addedGatewayRoutes);
            Console.WriteLine("client disconnected");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"helper error: {ex}");
            return 1;
        }
        finally
        {
            TryDelete(socketPath);
            // GUI 断开（含崩溃）后清理挂在物理网卡上的服务器绕行路由；utun 上的路由随 utun 关闭自动消失。
            foreach (var host in addedGatewayRoutes)
            {
                var (exit, _, stderr) = RunProcess("/sbin/route", ["-q", "-n", "delete", "-inet", host]);
                Console.WriteLine($"cleanup route {host}: exit={exit} {stderr.Trim()}");
            }
        }
    }

    private static unsafe bool IsPeerAllowed(Socket connection, uint ownerUid, out uint peerUid)
    {
        uint uid, gid;
        peerUid = uint.MaxValue;
        if (getpeereid((int)connection.SafeHandle.DangerousGetHandle(), &uid, &gid) != 0)
            return false;

        peerUid = uid;
        return uid == ownerUid || uid == 0;
    }

    private static void ServeClient(Socket connection, List<string> addedGatewayRoutes)
    {
        while (true)
        {
            byte[]? request = ReadFrame(connection);
            if (request is null)
                return;

            using var doc = JsonDocument.Parse(request);
            var root = doc.RootElement;
            var op = root.TryGetProperty("op", out var opElement) ? opElement.GetString() : null;

            switch (op)
            {
                case "create-utun":
                    HandleCreateUtun(connection);
                    break;

                case "run":
                    HandleRun(connection, root, addedGatewayRoutes);
                    break;

                default:
                    WriteFrame(connection, BuildResponse(writer =>
                    {
                        writer.WriteBoolean("ok", false);
                        writer.WriteString("error", $"unknown op '{op}'");
                    }));
                    break;
            }
        }
    }

    private static void HandleCreateUtun(Socket connection)
    {
        var created = MacUtunDevice.CreateLocal(out var name, out var fd, out var error);
        // 先发 1 字节标记（成功时附带 SCM_RIGHTS），再发 JSON 响应。
        SendMarkerWithFd(connection, created ? fd : -1);
        if (created)
            close(fd); // 已复制给客户端，助手不再持有

        WriteFrame(connection, BuildResponse(writer =>
        {
            writer.WriteBoolean("ok", created);
            if (created)
                writer.WriteString("name", name);
            else
                writer.WriteString("error", error ?? "create utun failed");
        }));
    }

    private static void HandleRun(Socket connection, JsonElement request, List<string> addedGatewayRoutes)
    {
        var file = request.TryGetProperty("file", out var fileElement) ? fileElement.GetString() ?? "" : "";
        var args = request.TryGetProperty("args", out var argsElement) && argsElement.ValueKind == JsonValueKind.Array
            ? argsElement.EnumerateArray().Select(a => a.GetString() ?? "").ToArray()
            : [];

        if (!IsCommandAllowed(file, args, out var reason))
        {
            WriteFrame(connection, BuildResponse(writer =>
            {
                writer.WriteBoolean("ok", false);
                writer.WriteString("error", $"command rejected: {reason}");
            }));
            return;
        }

        var (exitCode, stdout, stderr) = RunProcess(file, args);
        if (exitCode == 0 && file == "/sbin/route" && args.Contains("add") && args.Contains("-gateway"))
        {
            var inetIndex = Array.IndexOf(args, "-inet");
            if (inetIndex >= 0 && inetIndex + 1 < args.Length)
                addedGatewayRoutes.Add(args[inetIndex + 1]);
        }

        WriteFrame(connection, BuildResponse(writer =>
        {
            writer.WriteBoolean("ok", true);
            writer.WriteNumber("exit", exitCode);
            writer.WriteString("stdout", stdout);
            writer.WriteString("stderr", stderr);
        }));
    }

    /// <summary>命令白名单：只允许配置 utun 接口与增删 IPv4 路由。</summary>
    private static bool IsCommandAllowed(string file, string[] args, out string reason)
    {
        reason = "";
        if (args.Any(string.IsNullOrEmpty))
        {
            reason = "empty argument";
            return false;
        }

        switch (file)
        {
            case "/sbin/ifconfig":
                if (args.Length >= 2 && args[0].StartsWith("utun", StringComparison.Ordinal) && args[0][4..].All(char.IsAsciiDigit))
                    return true;
                reason = "ifconfig may only configure utun interfaces";
                return false;

            case "/sbin/route":
                var verbs = args.Count(a => a is "add" or "delete");
                if (verbs == 1 && args.Contains("-inet") && !args.Any(a => a is "flush" or "change" or "monitor"))
                    return true;
                reason = "route may only add/delete a single IPv4 route";
                return false;

            default:
                reason = $"'{file}' is not allowed";
                return false;
        }
    }

    private static unsafe void SendMarkerWithFd(Socket connection, int fd)
    {
        var socketFd = (int)connection.SafeHandle.DangerousGetHandle();
        byte marker = fd >= 0 ? (byte)1 : (byte)0;
        var control = stackalloc byte[CmsgFdSpace];
        new Span<byte>(control, CmsgFdSpace).Clear();

        var iov = new IoVec { iov_base = &marker, iov_len = 1 };
        var msg = new MsgHdr { msg_iov = &iov, msg_iovlen = 1 };

        if (fd >= 0)
        {
            *(uint*)control = CmsgFdSpace;                 // cmsg_len = CMSG_LEN(sizeof(int)) = 16
            *(int*)(control + 4) = SOL_SOCKET;             // cmsg_level
            *(int*)(control + 8) = SCM_RIGHTS;             // cmsg_type
            *(int*)(control + CmsgHeaderSize) = fd;        // CMSG_DATA
            msg.msg_control = control;
            msg.msg_controllen = CmsgFdSpace;
        }

        if (sendmsg(socketFd, &msg, 0) != 1)
            throw new IOException($"sendmsg failed, errno={Marshal.GetLastPInvokeError()}");
    }

    private static (int exitCode, string stdout, string stderr) RunProcess(string file, IReadOnlyList<string> args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var process = System.Diagnostics.Process.Start(psi)!;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (-1, "", "timed out");
            }
            return (process.ExitCode, stdoutTask.GetAwaiter().GetResult(), stderrTask.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    #endregion

    #region Client (GUI, normal user)

    /// <summary>GUI 进程与助手之间的连接（进程内单例）。</summary>
    internal sealed class Client
    {
        public static Client Shared { get; } = new();

        private readonly SemaphoreSlim _gate = new(1, 1);
        private Socket? _socket;

        private static void Log(string message) => MacUtunDevice.DiagnosticsLog?.Invoke($"MacHelper: {message}");

        /// <summary>请求助手创建 utun，返回接口名和已转交给本进程的文件描述符。</summary>
        public async Task<(string name, int fd)> CreateUtunAsync(CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                var socket = await EnsureConnectedAsync(ct);
                return await Task.Run(() =>
                {
                    WriteFrame(socket, BuildRequest(writer => writer.WriteString("op", "create-utun")));
                    var fd = ReceiveMarkerWithFd(socket, timeoutMs: 15_000);
                    var response = ReadResponse(socket);
                    if (!response.RootElement.GetProperty("ok").GetBoolean())
                    {
                        if (fd >= 0) close(fd);
                        throw new InvalidOperationException(GetString(response.RootElement, "error") ?? "create utun failed");
                    }
                    if (fd < 0)
                        throw new InvalidOperationException("helper reported success but no file descriptor was received");

                    return (GetString(response.RootElement, "name") ?? "", fd);
                }, ct);
            }
            catch
            {
                DropConnection();
                throw;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>请求助手以 root 执行白名单命令。</summary>
        public async Task<(int exitCode, string stdout, string stderr)> RunAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                var socket = await EnsureConnectedAsync(ct);
                return await Task.Run(() =>
                {
                    WriteFrame(socket, BuildRequest(writer =>
                    {
                        writer.WriteString("op", "run");
                        writer.WriteString("file", file);
                        writer.WriteStartArray("args");
                        foreach (var arg in args)
                            writer.WriteStringValue(arg);
                        writer.WriteEndArray();
                    }));

                    using var response = ReadResponse(socket);
                    var root = response.RootElement;
                    if (!root.GetProperty("ok").GetBoolean())
                        return (-1, "", GetString(root, "error") ?? "rejected");

                    return (root.GetProperty("exit").GetInt32(), GetString(root, "stdout") ?? "", GetString(root, "stderr") ?? "");
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DropConnection();
                return (-1, "", $"helper unavailable: {ex.Message}");
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<Socket> EnsureConnectedAsync(CancellationToken ct)
        {
            if (_socket is { Connected: true } existing)
                return existing;

            DropConnection();

            var exePath = Environment.ProcessPath ?? throw new InvalidOperationException("cannot determine executable path");
            var id = RandomNumberGenerator.GetHexString(8, lowercase: true);
            // $TMPDIR 是当前用户私有目录（0700）；Unix 套接字路径上限 104 字节，文件名保持简短。
            var tempDir = Path.GetTempPath();
            var socketPath = Path.Combine(tempDir, $"jvpn-{id}.sock");
            var logPath = Path.Combine(tempDir, $"jvpn-{id}.log");
            if (Encoding.UTF8.GetByteCount(socketPath) >= 104)
                throw new InvalidOperationException($"socket path too long: {socketPath}");

            Log("requesting administrator privileges to start the privileged helper...");
            var (exitCode, _, stderr) = await RunOsaScriptAsync(exePath, socketPath, getuid(), logPath, ct);
            if (exitCode != 0)
            {
                // 用户在密码框点“取消”时 osascript 返回错误 -128
                var canceled = stderr.Contains("-128", StringComparison.Ordinal);
                throw new InvalidOperationException(canceled
                    ? "已取消管理员授权，无法创建虚拟网卡"
                    : $"启动特权助手失败: {stderr.Trim()}");
            }

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (File.Exists(socketPath))
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        socket.Connect(new UnixDomainSocketEndPoint(socketPath));
                        socket.ReceiveTimeout = 30_000;
                        socket.SendTimeout = 30_000;
                        _socket = socket;
                        Log($"connected to privileged helper ({socketPath})");
                        return socket;
                    }
                    catch (SocketException)
                    {
                        socket.Dispose();
                    }
                }

                if (DateTime.UtcNow > deadline)
                {
                    var helperLog = "";
                    try { helperLog = File.ReadAllText(logPath).Trim(); } catch { }
                    throw new TimeoutException($"等待特权助手启动超时 {(helperLog.Length > 0 ? $"({helperLog})" : "")}");
                }

                await Task.Delay(100, ct);
            }
        }

        private static async Task<(int exitCode, string stdout, string stderr)> RunOsaScriptAsync(
            string exePath, string socketPath, uint uid, string logPath, CancellationToken ct)
        {
            // 参数经 argv 传入并用 quoted form 转义，避免路径中的空格/引号破坏 shell 命令。
            // 末尾的 & 让助手在后台运行，do shell script 立即返回（TN2065）。
            var psi = new System.Diagnostics.ProcessStartInfo("/usr/bin/osascript")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("on run argv");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(
                "do shell script (quoted form of item 1 of argv) & \" " + HelperArgument + " \" & " +
                "(quoted form of item 2 of argv) & \" \" & (item 3 of argv) & " +
                "\" > \" & (quoted form of item 4 of argv) & \" 2>&1 &\" with administrator privileges");
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("end run");
            psi.ArgumentList.Add(exePath);
            psi.ArgumentList.Add(socketPath);
            psi.ArgumentList.Add(uid.ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(logPath);

            using var process = System.Diagnostics.Process.Start(psi)!;
            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }

        private void DropConnection()
        {
            var socket = Interlocked.Exchange(ref _socket, null);
            socket?.Dispose();
        }

        private static unsafe int ReceiveMarkerWithFd(Socket socket, int timeoutMs)
        {
            var socketFd = (int)socket.SafeHandle.DangerousGetHandle();
            var pfd = new PollFd { fd = socketFd, events = POLLIN };
            var ready = poll(&pfd, 1, timeoutMs);
            if (ready <= 0)
                throw new TimeoutException("helper did not answer create-utun in time");

            byte marker = 0;
            var control = stackalloc byte[64];
            new Span<byte>(control, 64).Clear();
            var iov = new IoVec { iov_base = &marker, iov_len = 1 };
            var msg = new MsgHdr { msg_iov = &iov, msg_iovlen = 1, msg_control = control, msg_controllen = 64 };

            var n = recvmsg(socketFd, &msg, 0);
            if (n != 1)
                throw new IOException($"recvmsg failed (n={n}, errno={Marshal.GetLastPInvokeError()})");
            if ((msg.msg_flags & MSG_CTRUNC) != 0)
                throw new IOException("control message truncated");
            if (marker != 1 || msg.msg_controllen < CmsgFdSpace)
                return -1;

            var cmsgLen = *(uint*)control;
            var level = *(int*)(control + 4);
            var type = *(int*)(control + 8);
            if (cmsgLen < CmsgFdSpace || level != SOL_SOCKET || type != SCM_RIGHTS)
                return -1;

            return *(int*)(control + CmsgHeaderSize);
        }

        private static JsonDocument ReadResponse(Socket socket)
        {
            var frame = ReadFrame(socket) ?? throw new IOException("helper closed the connection");
            return JsonDocument.Parse(frame);
        }

        private static string? GetString(JsonElement element, string name)
            => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    #endregion

    #region Framing

    private static byte[] BuildRequest(Action<Utf8JsonWriter> write) => BuildResponse(write);

    private static byte[] BuildResponse(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static void WriteFrame(Socket socket, byte[] payload)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);

        var sent = 0;
        while (sent < frame.Length)
            sent += socket.Send(frame, sent, frame.Length - sent, SocketFlags.None);
    }

    /// <summary>读取一帧；对端正常关闭时返回 null。</summary>
    private static byte[]? ReadFrame(Socket socket)
    {
        var header = new byte[4];
        if (!ReadExact(socket, header))
            return null;

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 0 || length > MaxFrameSize)
            throw new IOException($"invalid frame length {length}");

        var payload = new byte[length];
        if (!ReadExact(socket, payload))
            throw new IOException("connection closed mid-frame");
        return payload;
    }

    private static bool ReadExact(Socket socket, byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = socket.Receive(buffer, read, buffer.Length - read, SocketFlags.None);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new IOException("connection closed mid-frame");
            }
            read += n;
        }
        return true;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    #endregion
}
