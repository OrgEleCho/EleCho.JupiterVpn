using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// 虚拟网卡适配器 - 跨平台支持 (Windows WinTun / Linux TUN)
/// </summary>
public sealed class VirtualNetworkAdapter : IAsyncDisposable
{
    private const int ErrorAlreadyExists = 183;
    private const int ErrorFileExists = 80;
    private const int ErrorNotFound = 1168;
    private const int ErrorDeviceNotAvailable = 4319;
    private const string WintunTunnelType = "JupiterVpn";

    private static readonly SemaphoreSlim WintunLifecycleGate = new(1, 1);

    private string _adapterName;
    private readonly Guid? _profileGuid;
    private readonly Action<string>? _instanceDiagnosticsLog;
    private string? _ipAddress;
    private string? _netmask;
    private int _disposeState;

    // Windows (WinTun)
    private IntPtr _wintunHandle = IntPtr.Zero;
    private IDisposable? _wintunLoggerRegistration;

    // Track routes we add so we can best-effort remove them on dispose.
    private readonly List<(string network, string netmask, string gateway)> _addedRoutes = new();

    // Linux (TUN)
    private LinuxTunDevice? _linuxTun;

    // macOS (utun)
    private MacUtunDevice? _macUtun;
    // 指向 VPN 服务器的主机绕行路由（经由原默认网关），断开时删除。
    private string? _serverBypassHost;

    /// <summary>适配器名称</summary>
    public string Name => _adapterName;

    /// <summary>IP 地址</summary>
    public string? IpAddress => _ipAddress;

    /// <summary>是否可用</summary>
    public bool IsAvailable { get; private set; }

    /// <summary>网卡接口索引</summary>
    public int InterfaceIndex { get; private set; }

    /// <summary>WinTun 适配器句柄 (Windows)</summary>
    public IntPtr WintunHandle => _wintunHandle;

    /// <summary>Linux TUN 设备</summary>
    public LinuxTunDevice? LinuxTunDevice => _linuxTun;

    /// <summary>macOS utun 设备</summary>
    public MacUtunDevice? MacUtunDevice => _macUtun;

    /// <summary>创建失败错误码</summary>
    public static int LastError { get; private set; }

    /// <summary>诊断日志输出</summary>
    public static Action<string>? DiagnosticsLog { get; set; }

    /// <summary>是否运行在 Linux 上</summary>
    public static bool IsLinux => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    /// <summary>是否运行在 Windows 上</summary>
    public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    /// <summary>是否运行在 macOS 上</summary>
    public static bool IsMacOS => OperatingSystem.IsMacOS();

    /// <summary>创建虚拟网卡管理器</summary>
    public VirtualNetworkAdapter(
        string name = "JupiterVPN",
        Guid? profileGuid = null,
        Action<string>? diagnosticsLog = null)
    {
        _adapterName = name;
        _profileGuid = profileGuid;
        _instanceDiagnosticsLog = diagnosticsLog;
    }

    /// <summary>创建并配置虚拟网卡</summary>
    public async ValueTask<bool> CreateAsync(string ipAddress, string netmask, string? gateway = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        _ipAddress = ipAddress;
        _netmask = netmask;

        if (IsLinux)
        {
            return await CreateLinuxTunAsync(ipAddress, netmask, gateway, ct);
        }
        else if (IsWindows)
        {
            return await CreateWintunAsync(ipAddress, netmask, gateway, ct);
        }
        else if (IsMacOS)
        {
            return await CreateMacUtunAsync(ipAddress, netmask, ct);
        }
        else
        {
            DiagnosticsLog?.Invoke("VirtualNetworkAdapter: unsupported platform");
            return false;
        }
    }

    #region Windows (WinTun)

    /// <summary>创建并配置 WinTun 适配器</summary>
    private async ValueTask<bool> CreateWintunAsync(string ipAddress, string netmask, string? gateway, CancellationToken ct)
    {
        await WintunLifecycleGate.WaitAsync(ct);
        try
        {
            if (!WintunDevice.IsAvailable())
            {
                DiagnosticsLog?.Invoke("WinTun: not available (wintun.dll not found)");
                return false;
            }

            var version = WintunDevice.GetDriverVersion();
            if (version > 0)
            {
                DiagnosticsLog?.Invoke($"WinTun: driver v{(version >> 16) & 0xff}.{version & 0xff}");
            }

            // 1. 尝试打开现有适配器
            DiagnosticsLog?.Invoke($"WinTun: attempting to open '{_adapterName}'");
            _wintunHandle = WintunDevice.OpenAdapter(_adapterName);
            var openError = _wintunHandle == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;

            // 检查 Open 到的适配器是否健康
            if (_wintunHandle != IntPtr.Zero)
            {
                // 尝试获取 LUID 验证有效性（如果获取失败返回0或抛异常）
                ulong luid = 0;
                try { luid = WintunDevice.GetAdapterLUID(_wintunHandle); } catch { }
                
                if (luid == 0)
                {
                    DiagnosticsLog?.Invoke($"WinTun: existing adapter is stale/invalid, cleaning up...");
                    CloseCurrentWintunHandle();
                    
                    TryRemoveCurrentWintunAdapter(onlyProblemDevices: false);
                    await Task.Delay(1000, ct); // 等待 PnP 清理完成
                }
                else
                {
                    DiagnosticsLog?.Invoke($"WinTun: reusing existing adapter (LUID={luid})");
                }
            }
            else if (openError != ErrorNotFound)
            {
                DiagnosticsLog?.Invoke($"WinTun: open failed (error={openError})");
                if (openError == ErrorDeviceNotAvailable)
                {
                    var removed = TryRemoveCurrentWintunAdapter(onlyProblemDevices: false);
                    DiagnosticsLog?.Invoke($"WinTun: removed {removed} stale/problem adapter(s) after open failure");
                    await Task.Delay(1000, ct);
                }
            }

            // 2. 如果不存在（或已无效并清理），则创建
            if (_wintunHandle == IntPtr.Zero)
            {
                DiagnosticsLog?.Invoke($"WinTun: creating '{_adapterName}'");
                // WinTunCreateAdapter 内部已等待设备接口最多 15 秒；这里最多只做一次清理后重试，避免连接超时叠加出多个并发创建。
                for (int i = 0; i < 2; i++)
                {
                    _wintunHandle = WintunDevice.CreateAdapter(_adapterName, WintunTunnelType, _profileGuid);
                    if (_wintunHandle != IntPtr.Zero) break;

                    var err = Marshal.GetLastWin32Error();
                    DiagnosticsLog?.Invoke($"WinTun: create attempt {i + 1} failed (error={err})");
                    
                    if (err is ErrorAlreadyExists or ErrorFileExists or ErrorDeviceNotAvailable)
                    {
                        var removed = TryRemoveCurrentWintunAdapter(onlyProblemDevices: err == ErrorDeviceNotAvailable);
                        DiagnosticsLog?.Invoke($"WinTun: removed {removed} stale/problem adapter(s) after create failure");
                    }
                    else
                    {
                        break;
                    }

                    if (i == 1)
                        break;
                    
                    await Task.Delay(1500, ct);
                }
            }

            if (_wintunHandle == IntPtr.Zero)
            {
                LastError = Marshal.GetLastWin32Error();
                DiagnosticsLog?.Invoke($"WinTun: create/open failed, error={LastError}");
                return false;
            }

            DiagnosticsLog?.Invoke($"WinTun: adapter handle obtained={_wintunHandle}");
            EnsureWintunLoggerRegistration();

            // 3. 获取接口索引（轮询检测直到系统准备就绪）
            // 优先使用 LUID 映射（准确），辅以名称搜索（兼容）
            InterfaceIndex = 0;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            
            while (InterfaceIndex == 0 && DateTime.UtcNow < deadline)
            {
                InterfaceIndex = GetInterfaceIndexFromWintunHandle(_wintunHandle);
                if (InterfaceIndex == 0)
                {
                    // Wintun 可能还没准备好 LUID 映射，尝试系统 API
                    InterfaceIndex = TryGetWindowsInterfaceIndex(_adapterName);
                }
                
                if (InterfaceIndex == 0)
                {
                    await Task.Delay(100, ct);
                }
            }
            
            if (InterfaceIndex <= 0)
            {
                DiagnosticsLog?.Invoke("WinTun: timeout waiting for interface index");
                CloseCurrentWintunHandle();
                TryRemoveCurrentWintunAdapter(onlyProblemDevices: true);
                ReleaseWintunLoggerRegistration();
                return false;
            }

            DiagnosticsLog?.Invoke($"WinTun: ready (name='{_adapterName}', ifIndex={InterfaceIndex})");
            
            // 配置 IP

            // 保持配置的适配器名称，不使用系统自动生成的名称
            DiagnosticsLog?.Invoke($"WinTun: using configured adapter name='{_adapterName}' (ifIndex={InterfaceIndex})");

            await ConfigureWindowsIpAsync(_adapterName, InterfaceIndex, ipAddress, netmask, gateway, ct);
            DiagnosticsLog?.Invoke("WinTun: IP configuration completed");

            IsAvailable = true;
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticsLog?.Invoke($"WinTun: exception - {ex.Message}");
            CloseCurrentWintunHandle();
            ReleaseWintunLoggerRegistration();
            return false;
        }
        finally
        {
            WintunLifecycleGate.Release();
        }
    }

    /// <summary>尝试获取 Windows 网卡接口索引（单次查询）</summary>
    private static int TryGetWindowsInterfaceIndex(string adapterName)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => n.Name.Contains(adapterName, StringComparison.OrdinalIgnoreCase) ||
                                 n.Description.Contains(adapterName, StringComparison.OrdinalIgnoreCase));

        if (nic != null)
        {
            try
            {
                var props = nic.GetIPProperties();
                var idx = props.GetIPv4Properties()?.Index ?? 0;
                if (idx > 0) return idx;
            }
            catch { }
        }

        return 0;
    }

    /// <summary>配置 Windows 网卡 IP/掩码/网关</summary>
    private static async ValueTask ConfigureWindowsIpAsync(string adapterName, int interfaceIndex, string ipAddress, string netmask, string? gateway, CancellationToken ct)
    {
        if (interfaceIndex > 0)
        {
            var setOk = await UnicastAddressManager.SetIpv4AddressAsync(interfaceIndex, ipAddress, netmask, ct);
            if (!setOk)
                throw new InvalidOperationException("Failed to configure IP address via IP Helper API");
            return;
        }

        throw new InvalidOperationException($"Failed to configure IP address: interface index not available for '{adapterName}'");
    }

    #endregion

    #region Linux (TUN)

    /// <summary>创建并配置 Linux TUN 设备</summary>
    private async ValueTask<bool> CreateLinuxTunAsync(string ipAddress, string netmask, string? gateway, CancellationToken ct)
    {
        try
        {
            if (!LinuxTunDevice.IsAvailable())
            {
                DiagnosticsLog?.Invoke("LinuxTun: /dev/net/tun not available");
                return false;
            }

            // Linux TUN 名称最长 15 字符（IFNAMSIZ - 1）
            // 使用简短固定名称避免冲突
            var tunName = "jupitervpn0";

            DiagnosticsLog?.Invoke($"LinuxTun: creating device '{tunName}'");
            LinuxTunDevice.DiagnosticsLog = DiagnosticsLog;

            _linuxTun = LinuxTunDevice.Create(tunName);
            if (_linuxTun == null)
            {
                DiagnosticsLog?.Invoke("LinuxTun: failed to create device");
                return false;
            }

            _adapterName = _linuxTun.Name;
            DiagnosticsLog?.Invoke($"LinuxTun: device created as '{_adapterName}'");

            // 配置 IP
            if (!await _linuxTun.ConfigureIpAsync(ipAddress, netmask, ct))
            {
                DiagnosticsLog?.Invoke("LinuxTun: failed to configure IP");
                await _linuxTun.DisposeAsync();
                _linuxTun = null;
                return false;
            }

            // 获取接口索引
            InterfaceIndex = await GetLinuxInterfaceIndexAsync(_adapterName, ct);
            DiagnosticsLog?.Invoke($"LinuxTun: interface index={InterfaceIndex}");

            IsAvailable = true;
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticsLog?.Invoke($"LinuxTun: exception - {ex.Message}");
            if (_linuxTun != null)
            {
                await _linuxTun.DisposeAsync();
                _linuxTun = null;
            }
            return false;
        }
    }

    /// <summary>获取 Linux 网卡接口索引</summary>
    private static async ValueTask<int> GetLinuxInterfaceIndexAsync(string adapterName, CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => n.Name.Equals(adapterName, StringComparison.OrdinalIgnoreCase));

            if (nic != null)
            {
                try
                {
                    var props = nic.GetIPProperties();
                    var idx = props.GetIPv4Properties()?.Index ?? 0;
                    if (idx > 0) return idx;
                }
                catch { }
            }

            await Task.Delay(100, ct);
        }

        return 0;
    }

    #endregion

    #region macOS (utun)

    /// <summary>创建并配置 macOS utun 设备（接口名由内核分配，配置的适配器名称不适用）</summary>
    private async ValueTask<bool> CreateMacUtunAsync(string ipAddress, string netmask, CancellationToken ct)
    {
        try
        {
            MacUtunDevice.DiagnosticsLog = DiagnosticsLog;
            // 非 root 时会弹出系统管理员密码框以启动特权助手（每次程序运行只需一次）
            _macUtun = await MacUtunDevice.CreateAsync(ct);
            if (_macUtun is null)
                return false;

            _adapterName = _macUtun.Name;

            // MTU 由调用方随后通过 SetMtuAsync 设置
            if (!await _macUtun.ConfigureIpAsync(ipAddress, netmask, mtu: 0, ct))
            {
                DiagnosticsLog?.Invoke("MacUtun: failed to configure IP");
                await _macUtun.DisposeAsync();
                _macUtun = null;
                return false;
            }

            InterfaceIndex = TryGetInterfaceIndexByExactName(_adapterName);
            DiagnosticsLog?.Invoke($"MacUtun: ready (name='{_adapterName}', ifIndex={InterfaceIndex})");

            IsAvailable = true;
            return true;
        }
        catch (Exception ex)
        {
            DiagnosticsLog?.Invoke($"MacUtun: exception - {ex.Message}");
            if (_macUtun is not null)
            {
                await _macUtun.DisposeAsync();
                _macUtun = null;
            }
            return false;
        }
    }

    /// <summary>
    /// 为 VPN 服务器添加经由原默认网关的主机路由（仅 macOS）。
    /// 隧道路由（尤其是全隧道 0/1 + 128/1）覆盖服务器地址时，控制通道与 UDP 数据通道会被导入隧道自身形成回环。
    /// 必须在添加隧道路由之前调用。
    /// </summary>
    public async ValueTask AddServerBypassRouteAsync(string serverIp, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        if (!IsMacOS || _serverBypassHost is not null) return;

        var gateway = await MacUtunDevice.GetDefaultGatewayAsync(ct);
        if (string.IsNullOrWhiteSpace(gateway))
        {
            DiagnosticsLog?.Invoke($"MacUtun: 未找到默认网关，无法为服务器 {serverIp} 添加绕行路由");
            return;
        }

        if (await MacUtunDevice.AddHostRouteViaGatewayAsync(serverIp, gateway, ct))
        {
            _serverBypassHost = serverIp;
            DiagnosticsLog?.Invoke($"MacUtun: 服务器绕行路由 {serverIp} -> {gateway}");
        }
    }

    private static int TryGetInterfaceIndexByExactName(string name)
    {
        try
        {
            var nic = NetworkInterface.GetAllNetworkInterfaces()
                .FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.Ordinal));
            return nic?.GetIPProperties().GetIPv4Properties()?.Index ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    #endregion

    #region Routes

    /// <summary>批量配置 VPN 路由</summary>
    public async ValueTask ConfigureRoutesAsync(IEnumerable<VpnRoute> routes, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);

        var validRoutes = routes
            .Where(r => !string.IsNullOrWhiteSpace(r.Network) &&
                        !(string.Equals(r.Network, "0.0.0.0", StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(r.Mask, "0.0.0.0", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (validRoutes.Count == 0) return;

        // 并行添加路由以加速连接
        var tasks = validRoutes.Select(route => Task.Run(async () =>
        {
            try
            {
                await AddRouteAsync(route.Network, route.Mask, route.Gateway, ct);
            }
            catch (Exception ex)
            {
                DiagnosticsLog?.Invoke($"Route add failed: {route.Network}/{route.Mask} - {ex.Message}");
            }
        }, ct));

        await Task.WhenAll(tasks);
    }

    /// <summary>添加路由</summary>
    public async ValueTask AddRouteAsync(string network, string netmask, string? gateway = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        if (string.IsNullOrWhiteSpace(network) || string.IsNullOrWhiteSpace(netmask)) return;

        var gw = string.IsNullOrWhiteSpace(gateway) ? _ipAddress : gateway;
        if (string.IsNullOrWhiteSpace(gw)) return;

        var prefixLen = NetmaskToPrefixLength(netmask);
        bool success;

        if (IsLinux && _linuxTun != null)
        {
            success = await _linuxTun.AddRouteAsync(network, netmask, gw, ct);
            DiagnosticsLog?.Invoke($"Route: {network}/{prefixLen} via {gw} dev {_adapterName} -> {(success ? "OK" : "FAILED")}");
        }
        else if (IsMacOS && _macUtun != null)
        {
            // utun 是三层点对点接口，直接挂接口路由，不经过网关。
            if (!await _macUtun.AddRouteAsync(network, prefixLen, ct))
                throw new InvalidOperationException($"route add {network}/{prefixLen} -interface {_adapterName} failed");
        }
        else if (IsWindows)
        {
            if (InterfaceIndex <= 0)
                throw new InvalidOperationException("Cannot add route: interface index is not available");

            // WinTun 是三层 TUN 设备，不需要也不应该依赖 10.x 网关做 ARP/邻居解析。
            // 使用 on-link/direct route 能直接把目标网段导入 WinTun，避免 CreateIpForwardEntry 因 next-hop 不可达返回 160。
            const string windowsOnLinkGateway = "0.0.0.0";
            await RouteManager.AddRouteAsync(network, netmask, windowsOnLinkGateway, InterfaceIndex, ct);
            lock (_addedRoutes)
                _addedRoutes.Add((network, netmask, windowsOnLinkGateway));
            DiagnosticsLog?.Invoke($"Route: {network}/{prefixLen} on-link ifIndex={InterfaceIndex} -> OK");
        }
    }

    /// <summary>删除路由</summary>
    public async ValueTask RemoveRouteAsync(string network, string netmask, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        if (string.IsNullOrWhiteSpace(network) || string.IsNullOrWhiteSpace(netmask)) return;

        var prefixLen = NetmaskToPrefixLength(netmask);

        if (IsLinux)
        {
            await RunCommandAsync("ip", $"route del {network}/{prefixLen} dev {_adapterName}", ct);
        }
        else if (IsMacOS && _macUtun != null)
        {
            await _macUtun.DeleteRouteAsync(network, prefixLen, ct);
        }
        else if (IsWindows)
        {
            if (InterfaceIndex <= 0)
                throw new InvalidOperationException("Cannot remove route: interface index is not available");

            var matchingRoute = default((string network, string netmask, string gateway)?);
            lock (_addedRoutes)
            {
                matchingRoute = _addedRoutes.FirstOrDefault(r =>
                    string.Equals(r.network, network, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(r.netmask, netmask, StringComparison.OrdinalIgnoreCase));
            }

            await RouteManager.RemoveRouteAsync(network, netmask, matchingRoute?.gateway ?? "0.0.0.0", InterfaceIndex, ct);
        }
    }

    #endregion

    #region Configuration

    /// <summary>设置 MTU</summary>
    public async ValueTask SetMtuAsync(int mtu, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        if (mtu <= 0) return;

        if (IsLinux && _linuxTun != null)
        {
            await _linuxTun.SetMtuAsync(mtu, ct);
        }
        else if (IsMacOS && _macUtun != null)
        {
            if (!await _macUtun.SetMtuAsync(mtu, ct))
                throw new InvalidOperationException($"ifconfig {_adapterName} mtu {mtu} failed");
        }
        else if (IsWindows)
        {
            if (InterfaceIndex <= 0)
                throw new InvalidOperationException("Cannot set MTU: interface index is not available");

            await IpInterfaceManager.SetMtuAsync(InterfaceIndex, mtu, ct);
        }
    }

    /// <summary>读取系统当前生效的 IPv4 MTU（Windows / macOS，失败返回 null）</summary>
    public async ValueTask<int?> TryGetMtuAsync(CancellationToken ct = default)
    {
        if (_disposeState != 0) return null;
        if (IsWindows) return IpInterfaceManager.TryGetMtu(InterfaceIndex);
        if (IsMacOS && _macUtun != null) return await _macUtun.TryGetMtuAsync(ct);
        return null;
    }

    /// <summary>设置接口 Metric</summary>
    public async ValueTask SetInterfaceMetricAsync(int metric, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        if (metric <= 0) return;

        if (IsLinux)
        {
            // Linux 通过路由设置 metric
            DiagnosticsLog?.Invoke($"LinuxTun: metric set via routes");
        }
        else if (IsWindows)
        {
            if (InterfaceIndex <= 0)
                throw new InvalidOperationException("Cannot set interface metric: interface index is not available");

            await IpInterfaceManager.SetInterfaceMetricAsync(InterfaceIndex, metric, ct);
        }
    }

    /// <summary>设置 Windows 网络类别（私有/公有）</summary>
    public async ValueTask<bool> SetNetworkCategoryAsync(bool isPrivate, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposeState != 0, this);
        if (!IsWindows)
            return true;

        var error = await WindowsNetworkCategory.TrySetAsync(_adapterName, isPrivate, ct);
        if (error is not null)
            DiagnosticsLog?.Invoke($"WinTun: set network category failed - {error}");
        return error is null;
    }

    /// <summary>禁用卸载功能</summary>
    public ValueTask DisableOffloadsAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

    #endregion

    #region Dispose

    /// <summary>释放资源</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;

        DiagnosticsLog?.Invoke("VirtualNetworkAdapter: disposing...");

        if (IsLinux && _linuxTun != null)
        {
            await _linuxTun.DisposeAsync();
            _linuxTun = null;
            DiagnosticsLog?.Invoke("VirtualNetworkAdapter: Linux TUN closed");
        }

        if (IsMacOS)
        {
            // 关闭 utun 后内核删除接口及挂在其上的路由；服务器绕行路由挂在物理网卡上，需要单独删除。
            var macUtun = Interlocked.Exchange(ref _macUtun, null);
            if (macUtun is not null)
            {
                await macUtun.DisposeAsync();
                DiagnosticsLog?.Invoke("VirtualNetworkAdapter: macOS utun closed");
            }

            var bypassHost = Interlocked.Exchange(ref _serverBypassHost, null);
            if (bypassHost is not null)
            {
                try { await MacUtunDevice.DeleteHostRouteAsync(bypassHost, CancellationToken.None); }
                catch (Exception ex) { DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: remove server bypass route failed - {ex.Message}"); }
            }
        }

        var wintunHandle = IsWindows ? Interlocked.Exchange(ref _wintunHandle, IntPtr.Zero) : IntPtr.Zero;
        if (IsWindows && wintunHandle != IntPtr.Zero)
        {
            try
            {
                // Best-effort cleanup: remove routes and reset IPv4 config to DHCP.
                try
                {
                    List<(string network, string netmask, string gateway)> routes;
                    lock (_addedRoutes)
                        routes = _addedRoutes.ToList();
                    foreach (var (network, netmask, gateway) in routes)
                    {
                        try
                        {
                            if (InterfaceIndex > 0)
                                await RouteManager.RemoveRouteAsync(network, netmask, gateway, InterfaceIndex, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: cleanup route failed - {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: cleanup routes/ip failed - {ex.Message}");
                }

                try
                {
                    DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: closing WinTun (handle={wintunHandle})");
                    WintunDevice.CloseAdapter(wintunHandle);
                    DiagnosticsLog?.Invoke("VirtualNetworkAdapter: WinTun handle closed");
                }
                catch (Exception ex)
                {
                     DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: WinTun CloseAdapter failed - {ex.Message}");
                }

                DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: WinTun adapter '{_adapterName}' released");
            }
            catch (Exception ex)
            {
                DiagnosticsLog?.Invoke($"VirtualNetworkAdapter: close failed - {ex.Message}");
            }
        }

        DiagnosticsLog?.Invoke("VirtualNetworkAdapter: disposed");
        ReleaseWintunLoggerRegistration();
    }

    private void EnsureWintunLoggerRegistration()
    {
        if (_wintunLoggerRegistration is not null)
            return;

        var listener = _instanceDiagnosticsLog ?? DiagnosticsLog;
        if (listener is null)
            return;

        _wintunLoggerRegistration = WintunDevice.RegisterLogger(
            (level, message) => listener($"WinTun[{level}]: {message}"));
    }

    private void ReleaseWintunLoggerRegistration()
        => Interlocked.Exchange(ref _wintunLoggerRegistration, null)?.Dispose();

    private void CloseCurrentWintunHandle()
    {
        var handle = Interlocked.Exchange(ref _wintunHandle, IntPtr.Zero);
        if (handle != IntPtr.Zero)
        {
            WintunDevice.CloseAdapter(handle);
        }
    }

    private int TryRemoveCurrentWintunAdapter(bool onlyProblemDevices)
    {
        try
        {
            return WindowsNetAdapterManager.TryRemoveWintunAdapters(_adapterName, _profileGuid, onlyProblemDevices);
        }
        catch
        {
            return 0;
        }
    }

    #endregion

    #region Helpers

    /// <summary>执行系统命令（best-effort）</summary>
    private static async ValueTask<bool> RunCommandAsync(string command, string arguments, CancellationToken ct)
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
            return process.ExitCode == 0;
        }
        catch
        {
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

    #region Windows helpers

    /// <summary>从 WinTun 句柄获取接口索引</summary>
    private static int GetInterfaceIndexFromWintunHandle(IntPtr handle)
    {
        try
        {
            var luid = WintunDevice.GetAdapterLUID(handle);
            if (luid == 0)
                return 0;
            return ConvertLuidToIndex(luid);
        }
        catch
        {
            return 0;
        }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint ConvertInterfaceLuidToIndex(ref ulong interfaceLuid, out uint interfaceIndex);

    /// <summary>LUID 转接口索引</summary>
    private static int ConvertLuidToIndex(ulong luid)
    {
        var luidCopy = luid;
        if (ConvertInterfaceLuidToIndex(ref luidCopy, out var idx) != 0)
            return 0;
        return (int)idx;
    }

    #endregion
}
