using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// WinTun 设备封装，用于低延迟 TUN 读写。
/// 基于 wintun.h API 定义，使用 DllImport 实现高性能 P/Invoke。
/// </summary>
public sealed class WintunDevice : IAsyncDisposable
{
    #region WinTun Native API (基于 wintun.h)

    // 所有 WinTun API 使用 WINAPI (StdCall) 调用约定
    // 参考: wintun\api\wintun.h

    /// <summary>创建新的 WinTun 适配器</summary>
    /// <remarks>
    /// 如果 RequestedGUID 为 NULL，系统会随机分配 GUID。
    /// 返回的适配器必须用 WintunCloseAdapter 释放，同时会删除适配器。
    /// </remarks>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WintunCreateAdapter(
        [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string tunnelType,
        in Guid requestedGuid);

    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "WintunCreateAdapter")]
    private static extern IntPtr WintunCreateAdapterNoGuid(
        [MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.LPWStr)] string tunnelType,
        IntPtr requestedGuid);

    /// <summary>打开现有的 WinTun 适配器</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr WintunOpenAdapter([MarshalAs(UnmanagedType.LPWStr)] string name);

    /// <summary>关闭适配器并释放资源（CreateAdapter 创建的会同时删除）</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern void WintunCloseAdapter(IntPtr adapter);

    /// <summary>删除 WinTun 驱动（当没有适配器在使用时）</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WintunDeleteDriver();

    /// <summary>获取适配器的 LUID</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void WintunGetAdapterLUID(IntPtr adapter, out ulong luid);

    /// <summary>获取正在运行的驱动版本</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern uint WintunGetRunningDriverVersion();

    /// <summary>设置日志回调</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void WintunSetLogger(IntPtr newLogger);

    /// <summary>启动会话</summary>
    /// <param name="adapter">适配器句柄</param>
    /// <param name="capacity">Ring 容量，必须在 WINTUN_MIN_RING_CAPACITY 和 WINTUN_MAX_RING_CAPACITY 之间，且为 2 的幂</param>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern IntPtr WintunStartSession(IntPtr adapter, uint capacity);

    /// <summary>结束会话</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void WintunEndSession(IntPtr session);

    /// <summary>获取读取等待事件句柄（不要 CloseHandle，由 session 管理）</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern IntPtr WintunGetReadWaitEvent(IntPtr session);

    /// <summary>接收数据包</summary>
    /// <remarks>
    /// 返回指向 IP 包的指针，处理完后必须调用 WintunReleaseReceivePacket。
    /// 错误码: ERROR_NO_MORE_ITEMS(259) 表示缓冲区空，ERROR_HANDLE_EOF(38) 表示适配器正在终止。
    /// </remarks>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern IntPtr WintunReceivePacket(IntPtr session, out uint packetSize);

    /// <summary>释放接收的数据包</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void WintunReleaseReceivePacket(IntPtr session, IntPtr packet);

    /// <summary>分配发送数据包内存</summary>
    /// <remarks>
    /// 返回指向可写内存的指针，填充数据后调用 WintunSendPacket 发送。
    /// 错误码: ERROR_BUFFER_OVERFLOW(111) 表示缓冲区满。
    /// </remarks>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall, SetLastError = true)]
    private static extern IntPtr WintunAllocateSendPacket(IntPtr session, uint packetSize);

    /// <summary>发送数据包并释放内存</summary>
    [DllImport("wintun.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern void WintunSendPacket(IntPtr session, IntPtr packet);

    // Kernel32 for WaitForSingleObject
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 258;
    private const uint WAIT_FAILED = 0xFFFFFFFF;
    private const int ERROR_NO_MORE_ITEMS = 259;
    private const int ERROR_HANDLE_EOF = 38;
    private const int ERROR_BUFFER_OVERFLOW = 111;

    #endregion

    #region Constants

    /// <summary>最小 Ring 容量 (128 KiB)</summary>
    /// <summary>最小 Ring 容量</summary>
    public const int MIN_RING_CAPACITY = 0x20000;

    /// <summary>最大 Ring 容量 (64 MiB)</summary>
    /// <summary>最大 Ring 容量</summary>
    public const int MAX_RING_CAPACITY = 0x4000000;

    /// <summary>默认 Ring 容量 (8 MiB)</summary>
    /// <summary>默认 Ring 容量</summary>
    public const int DEFAULT_RING_CAPACITY = 0x800000;

    /// <summary>最大 IP 包大小</summary>
    /// <summary>最大 IP 包大小</summary>
    public const int MAX_IP_PACKET_SIZE = 0xFFFF;

    #endregion

    #region Static Logger

    // 日志回调委托，参考 wintun.h 中的 WINTUN_LOGGER_CALLBACK
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    /// <summary>WinTun 日志回调委托</summary>
    private delegate void WintunLoggerCallback(int level, ulong timestamp, [MarshalAs(UnmanagedType.LPWStr)] string message);

    private static readonly object LoggerSync = new();
    private static readonly object NativeLoggerInstallSync = new();
    private static readonly object LegacyLoggerSync = new();
    private static readonly WintunLoggerCallback NativeLoggerDispatcher = DispatchNativeLog;
    private static readonly Dictionary<long, Action<int, string>> LoggerRegistrations = [];
    private static IDisposable? _legacyLoggerRegistration;
    private static long _nextLoggerRegistrationId;
    private static bool _nativeLoggerInstalled;

    /// <summary>诊断日志输出</summary>
    /// <summary>诊断日志输出</summary>
    public static Action<string>? DiagnosticsLog { get; set; }

    /// <summary>设置 WinTun 内部日志回调</summary>
    /// <summary>设置 WinTun 日志回调</summary>
    public static void SetLogger(Action<int, string>? logger)
    {
        // Compatibility API: replacing the legacy listener must not replace or
        // unroot the process-global native callback used by other VPN instances.
        lock (LegacyLoggerSync)
        {
            _legacyLoggerRegistration?.Dispose();
            _legacyLoggerRegistration = logger is null ? null : RegisterLogger(logger);
        }
    }

    /// <summary>注册一个 WinTun 日志监听器；释放返回值只移除当前监听器。</summary>
    public static IDisposable RegisterLogger(Action<int, string> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        EnsureNativeLoggerInstalled();

        lock (LoggerSync)
        {
            var id = ++_nextLoggerRegistrationId;
            LoggerRegistrations.Add(id, logger);
            return new LoggerRegistrationToken(id);
        }
    }

    private static void EnsureNativeLoggerInstalled()
    {
        lock (NativeLoggerInstallSync)
        {
            if (_nativeLoggerInstalled)
                return;

            // wintun.dll retains this process-global function pointer. The static
            // delegate remains rooted for the process lifetime and is never swapped
            // while native threads may still be executing it. Installation does not
            // hold LoggerSync, so a synchronous native callback cannot deadlock.
            var ptr = Marshal.GetFunctionPointerForDelegate(NativeLoggerDispatcher);
            WintunSetLogger(ptr);
            _nativeLoggerInstalled = true;
        }
    }

    private static void DispatchNativeLog(int level, ulong timestamp, string message)
    {
        try
        {
            Action<int, string>[] listeners;
            lock (LoggerSync)
                listeners = [.. LoggerRegistrations.Values];

            foreach (var listener in listeners)
            {
                try { listener(level, message); }
                catch { }
            }
        }
        catch
        {
            // Exceptions must never cross the unmanaged callback boundary.
        }
    }

    private static void UnregisterLogger(long id)
    {
        lock (LoggerSync)
            LoggerRegistrations.Remove(id);
    }

    private sealed class LoggerRegistrationToken(long id) : IDisposable
    {
        private long _id = id;

        public void Dispose()
        {
            var currentId = Interlocked.Exchange(ref _id, 0);
            if (currentId != 0)
                UnregisterLogger(currentId);
        }
    }

    #endregion

    #region Static API Wrappers

    /// <summary>检查 WinTun 是否可用</summary>
    /// <summary>检查 WinTun 是否可用</summary>
    public static bool IsAvailable()
    {
        try
        {
            // 尝试调用一个简单的函数来验证 DLL 可用
            var version = WintunGetRunningDriverVersion();
            return true; // 即使版本为 0 也说明 DLL 加载成功
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>获取驱动版本</summary>
    /// <summary>获取 WinTun 驱动版本</summary>
    public static uint GetDriverVersion()
    {
        try
        {
            return WintunGetRunningDriverVersion();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>创建适配器</summary>
    /// <summary>创建 WinTun 适配器</summary>
    public static IntPtr CreateAdapter(string name, string tunnelType, Guid? requestedGuid = null)
    {
        if (requestedGuid.HasValue)
        {
            return WintunCreateAdapter(name, tunnelType, requestedGuid.Value);
        }
        return WintunCreateAdapterNoGuid(name, tunnelType, IntPtr.Zero);
    }

    /// <summary>打开适配器</summary>
    /// <summary>打开已存在的 WinTun 适配器</summary>
    public static IntPtr OpenAdapter(string name) => WintunOpenAdapter(name);

    /// <summary>关闭适配器（CreateAdapter 创建的会同时删除）</summary>
    /// <summary>关闭适配器句柄</summary>
    public static void CloseAdapter(IntPtr adapter)
    {
        if (adapter != IntPtr.Zero)
            WintunCloseAdapter(adapter);
    }

    /// <summary>删除驱动（无适配器使用时）</summary>
    /// <summary>删除 WinTun 驱动</summary>
    public static bool DeleteDriver() => WintunDeleteDriver();

    /// <summary>获取适配器 LUID</summary>
    /// <summary>获取适配器 LUID</summary>
    public static ulong GetAdapterLUID(IntPtr adapter)
    {
        if (adapter == IntPtr.Zero) return 0;
        WintunGetAdapterLUID(adapter, out var luid);
        return luid;
    }

    #endregion

    #region Instance Fields

    private IntPtr _adapter;
    private IntPtr _session;
    private IntPtr _readWait;
    private readonly bool _ownsAdapter;
    private int _disposeState;

    /// <summary>设备名称</summary>
    /// <summary>适配器名称</summary>
    public string Name { get; }

    /// <summary>适配器句柄</summary>
    /// <summary>适配器句柄</summary>
    public IntPtr AdapterHandle => _adapter;

    /// <summary>会话句柄</summary>
    /// <summary>会话句柄</summary>
    public IntPtr SessionHandle => _session;

    #endregion

    #region Constructor

    /// <summary>内部构造：由 Open/创建方法生成实例</summary>
    private WintunDevice(string name, IntPtr adapter, IntPtr session, IntPtr readWait, bool ownsAdapter)
    {
        Name = name;
        _adapter = adapter;
        _session = session;
        _readWait = readWait;
        _ownsAdapter = ownsAdapter;
    }

    #endregion

    #region Factory Methods

    /// <summary>打开已存在的适配器并创建会话</summary>
    /// <summary>按名称打开适配器并启动会话</summary>
    public static WintunDevice? OpenByName(string name, int ringCapacity = DEFAULT_RING_CAPACITY)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var adapter = WintunOpenAdapter(name);
        if (adapter == IntPtr.Zero)
        {
            DiagnosticsLog?.Invoke($"WinTun: OpenAdapter '{name}' failed, error={Marshal.GetLastWin32Error()}");
            return null;
        }

        var session = WintunStartSession(adapter, (uint)ringCapacity);
        if (session == IntPtr.Zero)
        {
            DiagnosticsLog?.Invoke($"WinTun: StartSession failed, error={Marshal.GetLastWin32Error()}");
            WintunCloseAdapter(adapter);
            return null;
        }

        var readWait = WintunGetReadWaitEvent(session);
        return new WintunDevice(name, adapter, session, readWait, ownsAdapter: true);
    }

    /// <summary>使用已有适配器句柄创建会话</summary>
    /// <summary>从适配器句柄创建会话</summary>
    public static WintunDevice? OpenFromAdapterHandle(IntPtr adapterHandle, string name, int ringCapacity = DEFAULT_RING_CAPACITY)
    {
        if (adapterHandle == IntPtr.Zero) return null;

        var session = WintunStartSession(adapterHandle, (uint)ringCapacity);
        if (session == IntPtr.Zero)
        {
            DiagnosticsLog?.Invoke($"WinTun: StartSession failed, error={Marshal.GetLastWin32Error()}");
            return null;
        }

        var readWait = WintunGetReadWaitEvent(session);
        return new WintunDevice(name, adapterHandle, session, readWait, ownsAdapter: false);
    }

    #endregion

    #region Packet I/O

    /// <summary>读取一个数据包；默认最多等待 100ms。</summary>
    public int ReadPacket(byte[] buffer) => ReadPacket(buffer, 100);

    /// <summary>读取单个 IP 包（带超时）</summary>
    /// <summary>读取一个数据包（带超时）</summary>
    public int ReadPacket(byte[] buffer, int timeoutMs)
    {
        if (_disposeState != 0 || _session == IntPtr.Zero) return -1;

        var packet = WintunReceivePacket(_session, out var size);
        if (packet != IntPtr.Zero)
        {
            var length = (int)Math.Min(size, (uint)buffer.Length);
            Marshal.Copy(packet, buffer, 0, length);
            WintunReleaseReceivePacket(_session, packet);
            return length;
        }

        var error = Marshal.GetLastWin32Error();
        if (error != ERROR_NO_MORE_ITEMS)
        {
            if (error != ERROR_HANDLE_EOF)
                DiagnosticsLog?.Invoke($"WinTun: ReadPacket error {error}");
            return -1;
        }

        var waitResult = WaitForSingleObject(_readWait, (uint)Math.Max(0, timeoutMs));
        if (waitResult == WAIT_TIMEOUT)
            return 0;

        if (waitResult == WAIT_FAILED)
        {
            DiagnosticsLog?.Invoke($"WinTun: ReadPacket wait error {Marshal.GetLastWin32Error()}");
            return -1;
        }

        if (waitResult == WAIT_OBJECT_0)
        {
            packet = WintunReceivePacket(_session, out size);
            if (packet != IntPtr.Zero)
            {
                var length = (int)Math.Min(size, (uint)buffer.Length);
                Marshal.Copy(packet, buffer, 0, length);
                WintunReleaseReceivePacket(_session, packet);
                return length;
            }

            error = Marshal.GetLastWin32Error();
            if (error == ERROR_NO_MORE_ITEMS)
                return 0; // WinTun read event can be observed after another reader drained the ring.

            if (error != ERROR_HANDLE_EOF)
                DiagnosticsLog?.Invoke($"WinTun: ReadPacket error {error}");
            return -1;
        }

        DiagnosticsLog?.Invoke($"WinTun: unexpected wait result {waitResult}");
        return -1;
    }

    /// <summary>发送单个 IP 包</summary>
    /// <summary>写入一个数据包</summary>
    public int WritePacket(byte[] buffer, int offset, int length)
    {
        if (_disposeState != 0 || _session == IntPtr.Zero || length <= 0) return 0;

        var packet = WintunAllocateSendPacket(_session, (uint)length);
        if (packet == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            if (error != ERROR_BUFFER_OVERFLOW)
                DiagnosticsLog?.Invoke($"WinTun: WritePacket allocate error {error}");
            return 0;
        }

        Marshal.Copy(buffer, offset, packet, length);
        WintunSendPacket(_session, packet);
        return length;
    }

    /// <summary>发送单个 IP 包（从 Span）</summary>
    /// <summary>写入一个数据包（Span 版本）</summary>
    public unsafe int WritePacket(ReadOnlySpan<byte> data)
    {
        if (_disposeState != 0 || _session == IntPtr.Zero || data.Length <= 0) return 0;

        var packet = WintunAllocateSendPacket(_session, (uint)data.Length);
        if (packet == IntPtr.Zero) return 0;

        fixed (byte* src = data)
        {
            Buffer.MemoryCopy(src, (void*)packet, data.Length, data.Length);
        }

        WintunSendPacket(_session, packet);
        return data.Length;
    }

    #endregion

    #region Dispose

    /// <summary>释放会话与适配器资源</summary>
    /// <summary>释放适配器与会话资源</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return ValueTask.CompletedTask;

        DiagnosticsLog?.Invoke($"WintunDevice: disposing '{Name}'");

        var session = Interlocked.Exchange(ref _session, IntPtr.Zero);
        if (session != IntPtr.Zero)
        {
            WintunEndSession(session);
            DiagnosticsLog?.Invoke("WintunDevice: session ended");
        }

        var adapter = _ownsAdapter ? Interlocked.Exchange(ref _adapter, IntPtr.Zero) : IntPtr.Zero;
        if (adapter != IntPtr.Zero)
        {
            WintunCloseAdapter(adapter);
            DiagnosticsLog?.Invoke("WintunDevice: adapter closed and removed");
        }

        return ValueTask.CompletedTask;
    }

    #endregion
}
