// EleCho.JupiterVpn.SslVpn.Core - 主客户端类
// 整合所有 VPN 功能的高级 API

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// SSL VPN 客户端（兼容华为 UniVPN 协议）- 面向对象的 VPN 连接管理
/// </summary>
public sealed class SslVpnClient : IAsyncDisposable
{
    // VPN 配置（服务器、端口、账号、虚拟网卡配置等）。
    private readonly VpnConfig _config;

    // 加密服务：UDPS(AES-CBC) 密钥、会话计数器、CHIV Nonce 等。
    private readonly VpnCryptoService _crypto = new();

    // TLS/TCP 控制通道连接（连接 #1/#2/#3 会反复 Disconnect/Connect 复用该字段）。
    private VpnSslConnection? _ssl;

    // UDP 隧道（数据面），连接成功后初始化并长期持有。
    private VpnUdpTunnel? _udpTunnel;

    // 虚拟网卡适配器（可选；EnableVirtualAdapter=true 时创建）。
    private VirtualNetworkAdapter? _virtualAdapter;

    // 系统通道抽象（WinTun/Linux TUN），由 VirtualNetworkAdapter 创建后提供。
    private IVpnLink? _link;

    // TUN <-> UDP 的数据泵。
    private VpnLinkPump? _linkPump;

    // 写入 TUN 的包数/字节（下行）。
    private long _linkWritePackets;
    private long _linkWriteBytes;

    // 网关 IP 的字节形式（用于构造心跳/探测内层 IP 等）。
    private byte[]? _gatewayIpBytes;

    // TCP 连接集合：用于在 UDP 隧道上复用/并发 TCP 流。
    private readonly ConcurrentDictionary<TcpKey, VpnTcpConnection> _tcpConnections = new();

    // ICMP 回包队列（PingAsync 使用）。
    private readonly ConcurrentQueue<IcmpReply> _icmpQueue = new();

    // ICMP 回包信号量：用于唤醒等待 Ping 的调用方。
    private readonly SemaphoreSlim _icmpSignal = new(0, int.MaxValue);

    // 控制通道接收缓冲（小块读取）。
    private readonly byte[] _controlReceiveBuffer = new byte[4096];

    // 控制通道流缓冲：TLS 是字节流，需要自行按 Magic+Len 做帧同步。
    private byte[] _controlStreamBuffer = new byte[8192];
    private int _controlStreamOffset;
    private int _controlStreamCount;


    // 控制通道接收锁：避免多个后台任务/调用同时读取同一条 SslStream。
    private readonly SemaphoreSlim _controlReceiveLock = new(1, 1);

    // 数据分发器取消源（负责 UDP/TUN 入站包分发到 TCP/ICMP 等）。
    private CancellationTokenSource? _dispatchCts;
    private Task? _dispatchTask;

    // 会话计数器（4 字节）：从认证响应提取；用于构造控制包/部分 Nonce。
    private byte[] _sessionCounter = new byte[4];

    // 健康检查任务：监控 UDP 下行活动与控制通道状态。
    private CancellationTokenSource? _healthCheckCts;
    private Task? _healthCheckTask;

    // 控制通道监听任务：用于接收并处理服务器下发的控制消息（例如 0x0008 心跳）。
    private CancellationTokenSource? _controlMonitorCts;
    private Task? _controlMonitorTask;

    // 统计：最后一次“下行活动”的时间（TickCount64，主要基于 UDP）。
    private long _lastDownlinkActivity;

    // 统计：最后一次收到控制面心跳的时间（UTC 毫秒）。
    private long _lastHeartbeatUtcMs;

    // 统计：最后一次从控制通道读取到字节的时间（TickCount64）。
    private long _lastControlReceiveTick;

    // 是否已释放。
    private bool _disposed;
    private readonly SemaphoreSlim _disposeLock = new(1, 1);

    /// <summary>连接状态</summary>
    public VpnConnectionState State { get; private set; } = VpnConnectionState.Disconnected;

    /// <summary>连接信息</summary>
    public VpnConnectionInfo? ConnectionInfo { get; private set; }

    /// <summary>虚拟网卡是否就绪</summary>
    public bool IsVirtualAdapterReady => _virtualAdapter is not null && _virtualAdapter.IsAvailable;

    /// <summary>TUN 设备是否打开</summary>
    public bool IsTunOpen => _link is not null;

    /// <summary>虚拟网卡名称</summary>
    public string? VirtualAdapterName => _virtualAdapter?.Name;

    /// <summary>TUN 读取包数</summary>
    public long TunReadPackets => _linkPump?.ReadPackets ?? 0;

    /// <summary>TUN 读取字节数（本机发往 VPN 的上行流量）</summary>
    public long TunReadBytes => _linkPump?.ReadBytes ?? 0;

    /// <summary>TUN 写入包数</summary>
    public long TunWritePackets => Interlocked.Read(ref _linkWritePackets);

    /// <summary>TUN 写入字节数（VPN 发往本机的下行流量）</summary>
    public long TunWriteBytes => Interlocked.Read(ref _linkWriteBytes);

    /// <summary>UDP 发送队列统计</summary>
    public (long enqueued, long dequeued, long depth, long maxDepth) UdpSendQueueStats =>
        _udpTunnel?.GetSendQueueStats() ?? default;

    /// <summary>UDP 隧道本地端口（0 表示未初始化）</summary>
    public int UdpLocalPort => _udpTunnel?.LocalPort ?? 0;

    /// <summary>最后一次下行活动时间（TickCount64）</summary>
    public long LastDownlinkActivityTick => Interlocked.Read(ref _lastDownlinkActivity);

    /// <summary>最后一次收到控制面心跳的时间（UTC 毫秒；0 表示未知/未收到）</summary>
    public long LastHeartbeatUtcMs => Interlocked.Read(ref _lastHeartbeatUtcMs);

    /// <summary>最后一次收到控制面心跳的本地时间</summary>
    public DateTimeOffset? LastHeartbeatAt
    {
        get
        {
            var ms = LastHeartbeatUtcMs;
            return ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime() : null;
        }
    }

    /// <summary>最后一次从控制通道读取到字节的时间（TickCount64）</summary>
    public long LastControlReceiveTick => Interlocked.Read(ref _lastControlReceiveTick);

    /// <summary>控制通道是否仍可用（基于 TCP/TLS 的 best-effort 状态）</summary>
    public bool IsControlChannelConnected => _ssl?.IsConnected == true;

    /// <summary>控制通道 TCP 是否 Connected（非实时断开检测）</summary>
    public bool IsControlTcpConnected => _ssl?.IsTcpConnected == true;

    /// <summary>最佳努力：控制通道 Socket 是否已被对端关闭</summary>
    public bool IsControlSocketClosed => _ssl?.IsSocketClosed == true;

    /// <summary>UDP 隧道健康统计（best-effort）</summary>
    public (long lastSendTick, long lastReceiveTick, long sendFailures, long receiveFailures, long lastSendErrorTick, long lastReceiveErrorTick) UdpHealthStats =>
        _udpTunnel is null
            ? default
            : (
                _udpTunnel.LastSendTick,
                _udpTunnel.LastReceiveTick,
                _udpTunnel.ConsecutiveSendFailures,
                _udpTunnel.ConsecutiveReceiveFailures,
                _udpTunnel.LastSendErrorTick,
                _udpTunnel.LastReceiveErrorTick);

    /// <summary>状态变更事件</summary>
    public event EventHandler<VpnConnectionState>? StateChanged;

    /// <summary>日志事件</summary>
    public event EventHandler<string>? Log;

    /// <summary>健康检查间隔（毫秒），默认 30 秒</summary>
    public int HealthCheckIntervalMs { get; set; } = 30000;

    /// <summary>UDP 诊断探测阈值（毫秒）；不作为断线判定，断线以 TCP 控制通道为准。</summary>
    public int InactivityTimeoutMs { get; set; } = 60000;

    /// <summary>创建客户端实例</summary>
    public SslVpnClient(VpnConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    /// <summary>
    /// 连接到 VPN 服务器
    /// </summary>
    public async ValueTask ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State == VpnConnectionState.Connected) return;

        // Auto-reconnect path: the control monitor may set State=Error without calling DisconnectAsync.
        // If we reconnect without cleanup, old dispatcher/link-pump/udp tunnel may keep running and break data-plane.
        if (State != VpnConnectionState.Disconnected)
        {
            try
            {
                await DisconnectAsync();
            }
            catch
            {
                // best-effort cleanup
            }
        }

        try
        {
            SetState(VpnConnectionState.Connecting);

            // 1. 建立第一个 SSL 连接并发送 VPN 握手
            LogMessage("建立 SSL 连接...");
            _ssl = new VpnSslConnection();
            _ssl.ValidateServerCertificate = _config.ValidateServerCertificate;
            _ssl.EnableTcpKeepAlive = _config.EnableTcpKeepAlive;
            _ssl.TcpKeepAliveTimeMs = _config.TcpKeepAliveTimeMs;
            _ssl.TcpKeepAliveIntervalMs = _config.TcpKeepAliveIntervalMs;
            _ssl.TcpKeepAliveRetryCount = _config.TcpKeepAliveRetryCount;
            await _ssl.ConnectAsync(_config.Server, _config.Port, _config.ConnectTimeout, ct);
            ResetControlStream();

            LogMessage("发送 VPN 握手...");
            await _ssl.SendHandshakeAsync(_config.Server, ct);

            // 关闭第一个连接（按原始流程）
            await _ssl.DisconnectAsync();

            // 2. 建立第二个 SSL 连接进行认证（不发送 VPN 握手）
            SetState(VpnConnectionState.Authenticating);
            LogMessage("重新建立 SSL 连接进行认证...");

            _ssl = new VpnSslConnection();
            _ssl.ValidateServerCertificate = _config.ValidateServerCertificate;
            _ssl.EnableTcpKeepAlive = _config.EnableTcpKeepAlive;
            _ssl.TcpKeepAliveTimeMs = _config.TcpKeepAliveTimeMs;
            _ssl.TcpKeepAliveIntervalMs = _config.TcpKeepAliveIntervalMs;
            _ssl.TcpKeepAliveRetryCount = _config.TcpKeepAliveRetryCount;
            await _ssl.ConnectAsync(_config.Server, _config.Port, _config.ConnectTimeout, ct);
            ResetControlStream();

            var mac = GetMacAddress();
            var (sessionId, key, authCounter, _) = await _ssl.AuthenticateAsync(_config.Server, _config.Username, _config.Password, mac, ct);

            if (string.IsNullOrEmpty(sessionId) && key.Length == 0)
            {
                throw new InvalidOperationException("认证失败: 无法获取 SessionId");
            }

            // 使用认证响应中的计数器
            if (authCounter.Length >= 4)
            {
                authCounter.CopyTo(_sessionCounter, 0);
                _crypto.SetSessionCounter(_sessionCounter);
                LogMessage("认证会话计数器已初始化");
            }

            LogMessage("认证成功");
            
            if (key.Length >= 16)
            {
                _crypto.SetCbcKey(key.AsSpan(0, 16));
                LogMessage($"密钥长度: {key.Length} 字节");
            }

            // 3. 建立主连接（第三次连接）并发送 VPN 握手
            LogMessage("建立主连接...");
            await _ssl.DisconnectAsync();
            _ssl = new VpnSslConnection();
            _ssl.ValidateServerCertificate = _config.ValidateServerCertificate;
            _ssl.EnableTcpKeepAlive = _config.EnableTcpKeepAlive;
            _ssl.TcpKeepAliveTimeMs = _config.TcpKeepAliveTimeMs;
            _ssl.TcpKeepAliveIntervalMs = _config.TcpKeepAliveIntervalMs;
            _ssl.TcpKeepAliveRetryCount = _config.TcpKeepAliveRetryCount;
            await _ssl.ConnectAsync(_config.Server, _config.Port, _config.ConnectTimeout, ct);
            ResetControlStream();

            var handshake3 = await _ssl.SendHandshakeAsync(_config.Server, ct);
            LogMessage($"握手响应: {handshake3.Length} 字节");

            // 5. 发送 ACK（与 Program.cs 保持一致：0x0006 与 0x0003 使用相同计数器）
            LogMessage("发送 ACK...");
            var ackPacket = BuildAckPacket(_sessionCounter);
            await _ssl.SendAsync(ackPacket, ct);

            // 接收 ACK 响应（raw/best-effort）
            // 说明：一些服务器会回非 framed 字节；为了不丢数据，这里读取后也会喂给控制流缓冲。
            byte[] ackRaw;
            await _controlReceiveLock.WaitAsync(ct);
            try
            {
                ackRaw = await _ssl.ReceiveAsync(256, 1500, ct);
                if (ackRaw.Length > 0)
                    AppendControlStream(ackRaw);
            }
            finally
            {
                _controlReceiveLock.Release();
            }

            if (ackRaw.Length == 0)
            {
                LogMessage("ACK 响应: 0 字节");
            }
            else if (TryDequeueControlFrame(out var ackFrame) && ackFrame.Length >= 16)
            {
                var (ackCmd, ackLen) = ReadCmdLenFromFrame(ackFrame);
                LogMessage($"ACK 响应: {ackRaw.Length} 字节 (framed cmd=0x{ackCmd:X4}, len={ackLen}, total={ackFrame.Length})");
            }
            else
            {
                if (ackRaw.Length >= 16)
                {
                    var (cmd0, len0) = ReadCmdLenFromFrame(ackRaw);
                    LogMessage($"ACK 响应: {ackRaw.Length} 字节 (non-framed cmd@12=0x{cmd0:X4}, len@14={len0})");
                }
                else
                {
                    LogMessage($"ACK 响应: {ackRaw.Length} 字节 (non-framed)");
                }
            }

            // 6. 请求配置
            LogMessage("请求配置...");
            var configRequest = BuildConfigRequest(_sessionCounter);
            await _ssl.SendAsync(configRequest, ct);

            // 接收配置 (处理心跳)
            var configData = await ReceiveConfigWithHeartbeatAsync(ct);

            // 兼容：部分服务器要求 0x0003 携带 32B payload（TunnelMode/RouteCoverType/GmAlgorithmSel）
            if (configData is null || configData.Length < 100)
            {
                var payload32 = BuildConfigRequest32Payload(_config);
                LogMessage($"获取配置未响应，重试 0x0003(len=32, TunnelMode={_config.TunnelMode}, RouteCoverType={_config.RouteCoverType}, GmAlgorithmSel={_config.GmAlgorithmSel})...");
                var configRequest32 = BuildConfigRequestWithPayload(_sessionCounter, payload32);
                await _ssl.SendAsync(configRequest32, ct);

                configData = await ReceiveConfigWithHeartbeatAsync(ct);
            }

            if (configData is null || configData.Length < 100)
                throw new InvalidOperationException("获取配置失败");

            // 解析配置
            ConnectionInfo = ParseConfig(configData);
            LogMessage($"虚拟 IP: {ConnectionInfo.VirtualIp}");
            LogMessage($"子网掩码: {ConnectionInfo.SubnetMask}");
            if (!string.IsNullOrWhiteSpace(ConnectionInfo.Gateway))
            {
                LogMessage($"网关: {ConnectionInfo.Gateway}");
            }

            var serverRouteCount = ConnectionInfo.Routes.Count;
            var selectedRoutes = ResolveConfiguredRoutes(ConnectionInfo);
            if (_config.ManualRoutes is not null)
            {
                ConnectionInfo.Routes.Clear();
                ConnectionInfo.Routes.AddRange(selectedRoutes);
                LogMessage($"手动路由模式已启用: 服务端下发 {serverRouteCount} 条，仅配置 {selectedRoutes.Count} 条");
            }
            LogMessage($"路由数量: {ConnectionInfo.Routes.Count}");

            if (TryParseIpv4(ConnectionInfo.Gateway, out var gwBytes))
            {
                _gatewayIpBytes = gwBytes;
            }

            // 7. 发送配置确认并获取 UDPS 密钥（不递增计数器）
            LogMessage("获取 UDPS 密钥...");
            var configAck = BuildConfigAckPacket(_sessionCounter);
            await _ssl.SendAsync(configAck, ct);

            var udpsResponse = await ReceiveControlUntilCmdAsync(VpnProtocol.CmdUdpsKey, minTotalLen: 36, timeoutMs: 3000, ct, allowHeartbeatEcho: true);
            var udpsKey = ParseUdpsKey(udpsResponse);
            if (udpsKey is not null)
            {
                _crypto.SetCbcKey(udpsKey);
                LogMessage("UDPS 密钥已更新");
            }

            // 8. 注册 UDP 隧道（不递增计数器）
            LogMessage("注册 UDP 隧道...");
            var udpRegister = BuildUdpRegisterRequest(_sessionCounter);
            await _ssl.SendAsync(udpRegister, ct);

            int udpPort = VpnProtocol.DefaultUdpPort;
            var tunnelResponse = await ReceiveControlUntilCmdAsync(VpnProtocol.CmdUdpTunnel, minTotalLen: 20, timeoutMs: 2000, ct, allowHeartbeatEcho: true);
            if (tunnelResponse.Length >= 20)
            {
                var (cmd, _) = ReadCmdLenFromFrame(tunnelResponse);
                if (cmd == VpnProtocol.CmdUdpTunnel)
                {
                    udpPort = BinaryHelper.ReadUInt16BigEndian(tunnelResponse.AsSpan(16));
                    if (udpPort == 0) udpPort = VpnProtocol.DefaultUdpPort;
                }
            }
            LogMessage($"UDP 端口: {udpPort}");

            // 9. 初始化 UDP 隧道
            LogMessage("初始化 UDP 隧道...");
            _udpTunnel = new VpnUdpTunnel(_crypto);
            _udpTunnel.SendWorkerCount = _config.UdpSendWorkers;
            _udpTunnel.Initialize(_config.Server, udpPort);
            LogMessage($"本地端口: {_udpTunnel.LocalPort}");

            // 发送 UDP 探测（CmdUdpProbe 0x000E）
            // - TLS 控制通道：发送 16B 控制头（按协议 cmd/len 布局）
            // - UDP 数据通道：发送 CHIV 封装的探测包（BuildProbePacket）
            // 说明：协议要求 SSL 与 UDP 两路同时探测，
            // 但不能把 CHIV/UDP 的探测包原样塞进 TLS 控制通道，否则服务端可能直接 RST。
            try
            {
                var probeControl = BuildUdpProbeControlPacket(_sessionCounter);
                await _ssl.SendAsync(probeControl, ct);
            }
            catch (Exception ex)
            {
                LogMessage($"[Control] 发送 UDP 探测控制包失败（忽略）: {ex.Message}");
            }

            var probePacket = _udpTunnel.BuildProbePacket(ConnectionInfo.VirtualIp, _config.Server);
            await _udpTunnel.SendRawAsync(probePacket, ct);
            
            // 启动数据分发器（支持并发连接）
            StartPacketDispatcher();

            // 创建虚拟网卡（可选）
            if (_config.EnableVirtualAdapter && ConnectionInfo is not null)
            {
                LogMessage("初始化虚拟网卡...");
                VirtualNetworkAdapter.DiagnosticsLog = LogMessage;
                WintunDevice.DiagnosticsLog = LogMessage;
                
                // 检查 TUN 可用性
                if (VirtualNetworkAdapter.IsLinux)
                {
                    var available = LinuxTunDevice.IsAvailable();
                    LogMessage($"Linux TUN 可用性: {available}");
                }
                else if (VirtualNetworkAdapter.IsMacOS)
                {
                    LogMessage($"macOS utun 可用性: {MacUtunDevice.IsAvailable()} ({(Environment.IsPrivilegedProcess ? "root 进程" : "经由特权助手")})");
                }
                else if (VirtualNetworkAdapter.IsWindows)
                {
                    var available = WintunDevice.IsAvailable();
                    LogMessage($"WinTun 可用性: {available}");
                    if (available)
                    {
                        var version = WintunDevice.GetDriverVersion();
                        if (version > 0)
                            LogMessage($"WinTun 驱动版本: v{(version >> 16) & 0xff}.{version & 0xff}");
                    }
                }
                
                _virtualAdapter = new VirtualNetworkAdapter(_config.AdapterName, _config.ProfileId, LogMessage);
                // 不在接口主地址上设置网关，避免 Windows NLA 因网关变化不断生成新的网络配置名称（SSLVPN 2/3/...）。
                // 默认网关走显式路由控制。
                var gateway = (string?)null;
                bool created;
                try
                {
                    created = await _virtualAdapter.CreateAsync(ConnectionInfo.VirtualIp, ConnectionInfo.SubnetMask, gateway, ct);
                }
                catch (Exception ex)
                {
                    LogMessage($"虚拟网卡初始化异常: {ex}");
                    created = false;
                }
                if (created)
                {
                    var tunType = VirtualNetworkAdapter.IsLinux ? "Linux TUN"
                        : VirtualNetworkAdapter.IsMacOS ? $"macOS utun ({_virtualAdapter.Name})"
                        : "WinTun";
                    LogMessage($"虚拟网卡类型: {tunType}");
                    if (!_config.UseDefaultGateway)
                    {
                        LogMessage("未设置 VPN 默认网关（分流模式）");
                    }
                    if (_config.AdapterMtu > 0)
                    {
                        try
                        {
                            await _virtualAdapter.SetMtuAsync(_config.AdapterMtu, ct);
                            var actualMtu = await _virtualAdapter.TryGetMtuAsync(ct);
                            if (actualMtu is null || actualMtu == _config.AdapterMtu)
                                LogMessage($"虚拟网卡 MTU: {_config.AdapterMtu}");
                            else
                                LogMessage($"[WARN] 虚拟网卡 MTU 未生效: 期望={_config.AdapterMtu}, 实际={actualMtu}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // WinTun 默认 MTU 为 65535，设置失败时依赖双向 MSS 钳制兜底 TCP。
                            LogMessage($"[WARN] 设置虚拟网卡 MTU 失败: {ex.Message}");
                        }
                    }

                    if (_config.DisableAdapterOffloads)
                    {
                        await _virtualAdapter.DisableOffloadsAsync(ct);
                        LogMessage("虚拟网卡 Offload 已禁用");
                    }

                    if (VirtualNetworkAdapter.IsWindows)
                    {
                        try
                        {
                            await _virtualAdapter.SetInterfaceMetricAsync(1, ct);
                        }
                        catch (Exception ex)
                        {
                            LogMessage($"[WARN] 设置网卡 Metric 失败: {ex.Message}");
                        }
                    }

                    // 路由配置与网络类别设置并行执行以加速连接。
                    // 默认路由单独处理：自动模式由 UseDefaultGateway 控制，手动模式只有显式写入
                    // 0.0.0.0/0 才会添加，避免手动选择时又被隐式切换成全隧道。
                    var explicitDefaultRoute = ConnectionInfo.Routes.FirstOrDefault(IsDefaultRoute);

                    // macOS：隧道路由覆盖服务器地址时（全隧道或下发网段包含服务器），
                    // 先为服务器加一条经原默认网关的主机路由，否则控制/数据通道会被导入隧道自身。
                    if (VirtualNetworkAdapter.IsMacOS)
                    {
                        var willRouteDefault =
                            (_config.ManualRoutes is not null && !string.IsNullOrWhiteSpace(explicitDefaultRoute.Network)) ||
                            (_config.ManualRoutes is null && _config.UseDefaultGateway);
                        if (willRouteDefault || RoutesCoverAddress(ConnectionInfo.Routes, _config.Server))
                        {
                            try
                            {
                                await _virtualAdapter.AddServerBypassRouteAsync(_config.Server, ct);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                LogMessage($"[WARN] 添加服务器绕行路由失败: {ex.Message}");
                            }
                        }
                    }
                    var routeTask = _virtualAdapter.ConfigureRoutesAsync(
                        ConnectionInfo.Routes.Where(route => !IsDefaultRoute(route)), ct);

                    // 网络类别设置是 best-effort，不阻塞连接流程
                    var categoryTask = Task.Run(async () =>
                    {
                        try
                        {
                            var applied = await _virtualAdapter.SetNetworkCategoryAsync(_config.UsePrivateNetworkProfile, ct);
                            if (applied)
                                LogMessage($"网卡网络类别: {(_config.UsePrivateNetworkProfile ? "Private" : "Public")}");
                            else
                                LogMessage($"[WARN] 网卡网络类别设置失败: 目标={(_config.UsePrivateNetworkProfile ? "Private" : "Public")}");
                        }
                        catch (OperationCanceledException) { }
                        catch (Exception ex)
                        {
                            LogMessage($"[WARN] 网卡网络类别设置异常: {ex.Message}");
                        }
                    }, ct);

                    await routeTask;

                    if (_config.ManualRoutes is not null && !string.IsNullOrWhiteSpace(explicitDefaultRoute.Network))
                    {
                        try
                        {
                            await _virtualAdapter.AddRouteAsync(
                                explicitDefaultRoute.Network,
                                explicitDefaultRoute.Mask,
                                explicitDefaultRoute.Gateway,
                                ct);
                            LogMessage("已添加手动默认路由: 0.0.0.0/0");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            LogMessage($"[ERROR] 添加手动默认路由失败: {ex.Message}");
                        }
                    }
                    // 若启用默认网关但服务端路由中未包含 0.0.0.0/0，则补一条默认路由。
                    else if (_config.ManualRoutes is null &&
                        _config.UseDefaultGateway &&
                        !string.IsNullOrWhiteSpace(ConnectionInfo.Gateway) &&
                        !ConnectionInfo.Routes.Any(r =>
                            string.Equals(r.Network, "0.0.0.0", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(r.Mask, "0.0.0.0", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            await _virtualAdapter.AddRouteAsync("0.0.0.0", "0.0.0.0", ConnectionInfo.Gateway, ct);
                            LogMessage($"已补充默认路由: 0.0.0.0/0 -> {ConnectionInfo.Gateway}");
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            LogMessage($"[ERROR] 补充默认路由失败: {ex.Message}");
                        }
                    }
                    else if (_config.ManualRoutes is not null && _config.UseDefaultGateway)
                    {
                        LogMessage("[INFO] 手动路由模式已忽略自动默认网关；如需全隧道，请手动添加 0.0.0.0/0");
                    }

                    LogMessage("虚拟网卡已配置");

                    // 打开 TUN 设备并启动数据泵
                    IVpnLink? link = null;
                    
                    // Windows: WinTun
                    if (_virtualAdapter.WintunHandle != IntPtr.Zero)
                    {
                        try
                        {
                            var wintun = WintunDevice.OpenFromAdapterHandle(
                                _virtualAdapter.WintunHandle, 
                                _virtualAdapter.Name);
                            if (wintun is not null)
                            {
                                link = new WintunLink(wintun);
                                LogMessage("WinTun 数据通道已启动");
                            }
                            else
                            {
                                LogMessage("[WARN] WinTun 会话创建失败 (OpenFromAdapterHandle 返回 null)");
                            }
                        }
                        catch (Exception ex)
                        {
                            LogMessage($"打开 WinTun 失败: {ex.Message}");
                        }
                    }
                    // macOS: utun
                    else if (_virtualAdapter.MacUtunDevice is not null)
                    {
                        link = new MacUtunLink(_virtualAdapter.MacUtunDevice);
                        LogMessage("macOS utun 数据通道已启动");
                    }
                    // Linux: TUN
                    else if (_virtualAdapter.LinuxTunDevice is not null)
                    {
                        link = new LinuxTunLink(_virtualAdapter.LinuxTunDevice);
                        LogMessage("Linux TUN 数据通道已启动");
                    }

                    if (link is not null && _udpTunnel is not null)
                    {
                        _link = link;
                        _linkPump = new VpnLinkPump(link, _udpTunnel, _config, _gatewayIpBytes, LogMessage);
                        _linkPump.AdapterError += (_, _) =>
                        {
                            LogMessage("网卡异常（可能被禁用或移除），标记连接异常");
                            SetState(VpnConnectionState.Error);
                        };
                        _linkPump.Start();
                    }

                    // 适配器配置成功不等于 VPN 数据通道已经建立。WinTun 的
                    // StartSession 可能因其他实例占用而失败；这种状态不能发布为 Connected。
                    if (_link is null || _linkPump is null)
                    {
                        var adapterName = _virtualAdapter.Name;
                        LogMessage($"[ERROR] {adapterName} 数据会话未建立，拒绝报告 VPN 连接成功");
                        throw new InvalidOperationException(
                            $"虚拟网卡数据通道初始化失败（{adapterName} 会话可能已被其他实例占用）");
                    }
                }
                else
                {
                    LogMessage("虚拟网卡初始化失败");
                    throw new InvalidOperationException("虚拟网卡初始化失败");
                }
            }

            SetState(VpnConnectionState.Connected);
            StartControlMonitor();
            StartHealthCheck();
            LogMessage("VPN 连接成功!");
        }
        catch (OperationCanceledException)
        {
            try { await DisconnectAsync(); } catch { }
            LogMessage("连接已取消");
            throw;
        }
        catch (Exception ex)
        {
            try { await DisconnectAsync(); } catch { }
            SetState(VpnConnectionState.Error);
            LogMessage($"连接失败: {ex.Message}");
            throw;
        }
    }

    private void ResetControlStream()
    {
        _controlStreamOffset = 0;
        _controlStreamCount = 0;
    }

    private static bool IsHeartbeatFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 16) return false;
        ushort cmd = BinaryHelper.ReadUInt16BigEndian(frame.Slice(12, 2));
        if (cmd != VpnProtocol.CmdHeartbeat) return false;
        ushort len = ReadLenFromTotalOrHeuristic(frame);
        return len == 0 && frame.Length == 16;
    }

    private static ushort ReadLenFromTotalOrHeuristic(ReadOnlySpan<byte> frame)
    {
        // Prefer the len encoding that matches total length.
        if (frame.Length < 16) return 0;
        int payloadLen = frame.Length - 16;
        if ((uint)payloadLen <= ushort.MaxValue)
        {
            ushort lenBE = BinaryHelper.ReadUInt16BigEndian(frame.Slice(14, 2));
            if (lenBE == (ushort)payloadLen) return lenBE;

            ushort lenLE = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(14, 2));
            if (lenLE == (ushort)payloadLen) return lenLE;
        }

        // Fallback: choose the smaller sane value.
        ushort be2 = BinaryHelper.ReadUInt16BigEndian(frame.Slice(14, 2));
        ushort le2 = BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(14, 2));
        if (be2 <= 0x3FF0 && le2 <= 0x3FF0)
            return Math.Min(be2, le2);
        if (le2 <= 0x3FF0) return le2;
        return be2;
    }

    private static (ushort cmd, ushort len) ReadCmdLenFromFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 16) return (0, 0);
        ushort cmd = BinaryHelper.ReadUInt16BigEndian(frame.Slice(12, 2));
        ushort len = ReadLenFromTotalOrHeuristic(frame);
        return (cmd, len);
    }

    private async ValueTask<byte[]> ReceiveControlUntilCmdAsync(ushort expectedCmd, int minTotalLen, int timeoutMs, CancellationToken ct, bool allowHeartbeatEcho)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            int remainingMs = (int)Math.Max(1, (deadline - DateTime.UtcNow).TotalMilliseconds);
            var frame = await ReceiveControlResponseAsync(remainingMs, ct);
            if (frame.Length < 16)
                continue;

            var (cmd, len) = ReadCmdLenFromFrame(frame);

            if (cmd == VpnProtocol.CmdKeepAliveAlt)
            {
                Interlocked.Exchange(ref _lastHeartbeatUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                continue;
            }

            if (cmd == VpnProtocol.CmdIpUnavailable)
            {
                throw new InvalidOperationException("控制通道返回 IP UNAVAILABLE (0x0009)");
            }

            if (cmd == VpnProtocol.CmdHeartbeat)
            {
                Interlocked.Exchange(ref _lastHeartbeatUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (!IsHeartbeatFrame(frame))
                    throw new InvalidOperationException($"控制通道收到非标准 0x0008 (len={len}, total={frame.Length})");

                // Standard 16B/len=0: treat as heartbeat and echo it.
                // Some servers only start sending 0x0008 *after* connected, so we must not gate on config-stage detection.
                if (allowHeartbeatEcho)
                    await ReplyHeartbeatAsync(frame, ct);
                continue;
            }

            if (cmd == expectedCmd && frame.Length >= minTotalLen)
                return frame;

            // 其它未知控制帧：忽略，继续等目标响应。
        }

        throw new TimeoutException($"等待控制通道命令 0x{expectedCmd:X4} 超时");
    }

    /// <summary>
    /// ICMP Ping 测试
    /// </summary>
    public async ValueTask<(bool success, double latencyMs)> PingAsync(string targetIp, int timeout = 3000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != VpnConnectionState.Connected || _udpTunnel is null || ConnectionInfo is null)
        {
            return (false, 0);
        }

        var sequence = (ushort)(DateTime.UtcNow.Ticks & 0xFFFF);
        var targetIpUInt = ReadIpUInt32(System.Net.IPAddress.Parse(targetIp).GetAddressBytes());
        var icmpPacket = IpPacketBuilder.BuildIcmpEchoRequest(ConnectionInfo.VirtualIp, targetIp, sequence);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await _udpTunnel.SendChivPacketAsync(icmpPacket, ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        while (!cts.IsCancellationRequested)
        {
            try
            {
                await _icmpSignal.WaitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            while (_icmpQueue.TryDequeue(out var reply))
            {
                if (reply.SourceIp == targetIpUInt && reply.Sequence == sequence)
                {
                    return (true, stopwatch.Elapsed.TotalMilliseconds);
                }
            }
        }

        return (false, 0);
    }

    /// <summary>
    /// 创建通过 VPN 的 TCP 连接
    /// </summary>
    public ValueTask<VpnTcpConnection> CreateTcpConnectionAsync(string remoteIp, int remotePort, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (State != VpnConnectionState.Connected || _udpTunnel is null || ConnectionInfo is null)
        {
            throw new InvalidOperationException("VPN not connected");
        }

        var localPort = (ushort)Random.Shared.Next(10000, 60000);
        var conn = new VpnTcpConnection(_udpTunnel, ConnectionInfo.VirtualIp, remoteIp, localPort, (ushort)remotePort);
        var remoteIpUInt = ReadIpUInt32(System.Net.IPAddress.Parse(remoteIp).GetAddressBytes());
        var localIpUInt = ReadIpUInt32(System.Net.IPAddress.Parse(ConnectionInfo.VirtualIp).GetAddressBytes());
        _tcpConnections.TryAdd(new TcpKey(remoteIpUInt, (ushort)remotePort, localIpUInt, localPort), conn);
        return ValueTask.FromResult(conn);
    }

    /// <summary>
    /// 创建通过 VPN 的 HttpClient
    /// </summary>
    public HttpClient CreateHttpClient()
    {
        if (State != VpnConnectionState.Connected || _udpTunnel is null || ConnectionInfo is null)
        {
            throw new InvalidOperationException("VPN not connected");
        }

        var handler = new VpnHttpHandler(
            ConnectionInfo.VirtualIp,
            async (ip, port) => await CreateTcpConnectionAsync(ip, port)
        );

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    /// <summary>
    /// 为虚拟网卡添加路由
    /// </summary>
    public async ValueTask<bool> AddRouteAsync(string network, string netmask, string? gateway = null, CancellationToken ct = default)
    {
        if (_virtualAdapter is null || !IsVirtualAdapterReady)
        {
            return false;
        }

        await _virtualAdapter.AddRouteAsync(network, netmask, gateway, ct);
        return true;
    }

    /// <summary>获取本机 MAC 地址（优先选择可用物理网卡）</summary>
    private static string GetMacAddress()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();

            foreach (var nic in interfaces)
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                var type = nic.NetworkInterfaceType;
                if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var name = nic.Name;
                var desc = nic.Description;
                if (name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VPN", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (type is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                {
                    var mac = nic.GetPhysicalAddress().ToString();
                    if (!string.IsNullOrEmpty(mac) && mac != "000000000000" && mac.Length == 12)
                    {
                        return $"{mac[..4]}-{mac[4..8]}-{mac[8..12]}";
                    }
                }
            }

            foreach (var nic in interfaces)
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                var type = nic.NetworkInterfaceType;
                if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var name = nic.Name;
                var desc = nic.Description;
                if (name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VPN", StringComparison.OrdinalIgnoreCase))
                    continue;

                var mac = nic.GetPhysicalAddress().ToString();
                if (!string.IsNullOrEmpty(mac) && mac != "000000000000" && mac.Length == 12)
                {
                    return $"{mac[..4]}-{mac[4..8]}-{mac[8..12]}";
                }
            }
        }
        catch { }

        return "0000-0000-0000";
    }

    /// <summary>
    /// 断开 VPN 连接
    /// </summary>
    public async ValueTask DisconnectAsync()
    {
        if (State == VpnConnectionState.Disconnected && !HasConnectionResources()) return;

        SetState(VpnConnectionState.Disconnecting);

        _controlMonitorCts?.Cancel();
        if (_controlMonitorTask is not null)
        {
            try { await _controlMonitorTask; } catch { }
        }
        _controlMonitorCts?.Dispose();
        _controlMonitorCts = null;
        _controlMonitorTask = null;

        _healthCheckCts?.Cancel();
        if (_healthCheckTask is not null)
        {
            try { await _healthCheckTask; } catch { }
        }
        _healthCheckCts?.Dispose();
        _healthCheckCts = null;
        _healthCheckTask = null;

        _dispatchCts?.Cancel();
        if (_dispatchTask is not null)
        {
            try { await _dispatchTask; } catch { }
        }
        _dispatchCts?.Dispose();
        _dispatchCts = null;
        _dispatchTask = null;

        if (_linkPump is not null)
        {
            await _linkPump.DisposeAsync();
            _linkPump = null;
        }

        _link = null;


        foreach (var conn in _tcpConnections.Values)
        {
            await conn.DisposeAsync();
        }
        _tcpConnections.Clear();

        if (_udpTunnel is not null)
        {
            await _udpTunnel.DisposeAsync();
            _udpTunnel = null;
        }

        if (_virtualAdapter is not null)
        {
            LogMessage("释放虚拟网卡...");
            await _virtualAdapter.DisposeAsync();
            _virtualAdapter = null;
            LogMessage("虚拟网卡已释放");
        }

        _linkWritePackets = 0;
        _linkWriteBytes = 0;

        if (_ssl is not null)
        {
            await _ssl.DisposeAsync();
            _ssl = null;
        }

        ResetControlStream();

        Interlocked.Exchange(ref _lastHeartbeatUtcMs, 0);
        Interlocked.Exchange(ref _lastControlReceiveTick, 0);

        ConnectionInfo = null;
        SetState(VpnConnectionState.Disconnected);
        LogMessage("已断开连接");
    }

    private bool HasConnectionResources() =>
        _ssl is not null ||
        _udpTunnel is not null ||
        _virtualAdapter is not null ||
        _link is not null ||
        _linkPump is not null ||
        _controlMonitorCts is not null ||
        _controlMonitorTask is not null ||
        _healthCheckCts is not null ||
        _healthCheckTask is not null ||
        _dispatchCts is not null ||
        _dispatchTask is not null ||
        !_tcpConnections.IsEmpty;

    /// <summary>接收一条控制通道响应（best-effort）</summary>
    private async ValueTask<byte[]> ReceiveControlResponseAsync(int timeout, CancellationToken ct)
    {
        if (_ssl is null) return [];

        await _controlReceiveLock.WaitAsync(ct);
        try
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeout);

            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (TryDequeueControlFrame(out var frame))
                    return frame;

                int remainingMs = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                if (remainingMs <= 0)
                    break;

                int read = await _ssl.ReceiveAsync(_controlReceiveBuffer.AsMemory(0, _controlReceiveBuffer.Length), remainingMs, ct);
                if (read <= 0)
                    break;

                Interlocked.Exchange(ref _lastControlReceiveTick, Environment.TickCount64);
                AppendControlStream(_controlReceiveBuffer.AsSpan(0, read));
            }

            // best-effort: timeout or no more bytes
            if (TryDequeueControlFrame(out var lastFrame))
                return lastFrame;
            return [];
        }
        finally
        {
            _controlReceiveLock.Release();
        }
    }

    private void AppendControlStream(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;

        // Compact if needed
        if (_controlStreamOffset > 0 && (_controlStreamOffset + _controlStreamCount + data.Length > _controlStreamBuffer.Length))
        {
            _controlStreamBuffer.AsSpan(_controlStreamOffset, _controlStreamCount)
                .CopyTo(_controlStreamBuffer.AsSpan(0));
            _controlStreamOffset = 0;
        }

        int required = _controlStreamOffset + _controlStreamCount + data.Length;
        if (required > _controlStreamBuffer.Length)
        {
            int newSize = _controlStreamBuffer.Length;
            while (newSize < required) newSize = Math.Max(newSize * 2, 8192);
            Array.Resize(ref _controlStreamBuffer, newSize);
        }

        data.CopyTo(_controlStreamBuffer.AsSpan(_controlStreamOffset + _controlStreamCount));
        _controlStreamCount += data.Length;
    }

    private bool TryDequeueControlFrame(out byte[] frame)
    {
        frame = [];
        var buffer = _controlStreamBuffer.AsSpan(_controlStreamOffset, _controlStreamCount);

        // Need at least a header
        if (buffer.Length < 16)
            return false;

        // Find Magic in the stream
        int magicPos = IndexOfMagic(buffer);
        if (magicPos < 0)
        {
            // Fallback: some servers reply with a control-frame-like header but without our Magic8.
            // Be conservative: only accept frames whose cmd is in a small known set and whose len is sane.
            if (buffer.Length >= 16)
            {
                ushort cmd0 = BinaryHelper.ReadUInt16BigEndian(buffer.Slice(12, 2));
                ushort lenBE0 = BinaryHelper.ReadUInt16BigEndian(buffer.Slice(14, 2));
                ushort lenLE0 = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(14, 2));
                ushort len0 = (16 + lenBE0 <= buffer.Length) ? lenBE0 : lenLE0;
                bool known = cmd0 == VpnProtocol.CmdAck
                             || cmd0 == VpnProtocol.CmdConfig
                             || cmd0 == VpnProtocol.CmdHeartbeat
                             || cmd0 == VpnProtocol.CmdKeepAliveAlt
                             || cmd0 == VpnProtocol.CmdUdpsKey
                             || cmd0 == VpnProtocol.CmdUdpTunnel
                             || cmd0 == VpnProtocol.CmdUdpProbe
                             || cmd0 == VpnProtocol.CmdIpUnavailable;

                if (known && len0 <= 0x3FF0)
                {
                    int frameLen0 = 16 + len0;
                    if (buffer.Length >= frameLen0)
                    {
                        frame = buffer.Slice(0, frameLen0).ToArray();
                        _controlStreamOffset += frameLen0;
                        _controlStreamCount -= frameLen0;
                        return true;
                    }
                }
            }

            // Keep last 7 bytes to allow cross-boundary magic match
            if (buffer.Length > 7)
            {
                _controlStreamOffset += buffer.Length - 7;
                _controlStreamCount = 7;
            }
            return false;
        }

        // Drop any bytes before magic
        if (magicPos > 0)
        {
            _controlStreamOffset += magicPos;
            _controlStreamCount -= magicPos;
            buffer = _controlStreamBuffer.AsSpan(_controlStreamOffset, _controlStreamCount);
            if (buffer.Length < 16)
                return false;
        }

        ushort cmd = BinaryHelper.ReadUInt16BigEndian(buffer.Slice(12, 2));
        ushort lenBE = BinaryHelper.ReadUInt16BigEndian(buffer.Slice(14, 2));
        ushort lenLE = BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(14, 2));

        // Choose the len encoding that fits what we already have.
        // Observed server responses often use little-endian len bytes (e.g. 0x14 0x00 for 20).
        ushort len;
        int frameLenBE = 16 + lenBE;
        int frameLenLE = 16 + lenLE;
        if (frameLenBE > buffer.Length && frameLenLE <= buffer.Length)
            len = lenLE;
        else if (frameLenLE > buffer.Length && frameLenBE <= buffer.Length)
            len = lenBE;
        else if (lenBE > 0x3FF0 && lenLE <= 0x3FF0)
            len = lenLE;
        else
            len = lenBE;

        // Official code uses <= 0x3FF0 as a sanity cap.
        // 某些实现里 cmd=0x0003 的 len 可能不可信（甚至为 0），因此对 0x0003 做特殊处理。
        if (len > 0x3FF0)
        {
            // Desync: shift by one byte and retry next time
            _controlStreamOffset += 1;
            _controlStreamCount -= 1;
            return false;
        }

        int frameLen;
        if (cmd == VpnProtocol.CmdConfig && len == 0)
        {
            // 尝试用“下一段 Magic8”作为边界（可处理粘包）
            int nextMagic = IndexOfMagic(buffer.Slice(8));
            if (nextMagic >= 0)
            {
                frameLen = 8 + nextMagic;
            }
            else
            {
                // 没看到下一段 Magic：如果已经累积到足够大，直接把当前缓冲当作配置帧返回。
                // 这样可兼容 len 不可信但服务端一次性吐出大块配置数据的情况。
                if (buffer.Length < 16 + 512)
                    return false;
                frameLen = buffer.Length;
            }
        }
        else
        {
            frameLen = 16 + len;
            if (buffer.Length < frameLen)
                return false;
        }

        frame = buffer.Slice(0, frameLen).ToArray();

        _controlStreamOffset += frameLen;
        _controlStreamCount -= frameLen;

        // Compact if offset grows
        if (_controlStreamOffset > 0 && (_controlStreamOffset > _controlStreamBuffer.Length / 2 || _controlStreamCount == 0))
        {
            if (_controlStreamCount > 0)
            {
                _controlStreamBuffer.AsSpan(_controlStreamOffset, _controlStreamCount)
                    .CopyTo(_controlStreamBuffer.AsSpan(0));
            }
            _controlStreamOffset = 0;
        }

        return true;
    }

    private static int IndexOfMagic(ReadOnlySpan<byte> buffer)
    {
        var magic = VpnProtocol.Magic;
        if (buffer.Length < magic.Length) return -1;

        for (int i = 0; i <= buffer.Length - magic.Length; i++)
        {
            if (buffer[i] != magic[0])
                continue;
            if (buffer.Slice(i, magic.Length).SequenceEqual(magic))
                return i;
        }

        return -1;
    }


    /// <summary>接收配置响应（自动处理心跳）</summary>
    private async ValueTask<byte[]?> ReceiveConfigWithHeartbeatAsync(CancellationToken ct)
    {
        if (_ssl is null) return null;

        for (int i = 0; i < 10; i++)
        {
            var response = await ReceiveControlResponseAsync(1500, ct);
            if (response.Length < 16) continue;

            var (cmd, len) = ReadCmdLenFromFrame(response);

            if (cmd == VpnProtocol.CmdKeepAliveAlt)
            {
                // 部分版本把保活定义为 0x0007：通常无需回包，但应视为“控制通道活跃”。
                Interlocked.Exchange(ref _lastHeartbeatUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                continue;
            }

            if (cmd == VpnProtocol.CmdHeartbeat)
            {
                Interlocked.Exchange(ref _lastHeartbeatUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                // 0x0008 心跳/保活：回复 16B header。
                // 为避免把“同 cmd 不同语义”的控制帧误当作心跳，这里只在标准形态下回包。
                if (IsHeartbeatFrame(response))
                {
                    await ReplyHeartbeatAsync(response, ct);
                }
                else
                {
                    // 如果 0x0008 不是 16B/len=0，则更可能是 kickout 或其它语义。
                    throw new InvalidOperationException($"控制通道收到非标准 0x0008 (len={len}, total={response.Length})");
                }
                continue;
            }

            if (cmd == VpnProtocol.CmdConfig && len > 100)
            {
                return response;
            }
        }

        return null;
    }

    /// <summary>回复心跳（原样回 16B header）</summary>
    private async ValueTask ReplyHeartbeatAsync(byte[] message, CancellationToken ct)
    {
        if (_ssl is null) return;
        if (message.Length < 16) return;

        // Reply exactly the 16-byte header.
        var hb = new byte[16];
        message.AsSpan(0, 16).CopyTo(hb);
        await _ssl.SendAsync(hb, ct);
    }

    /// <summary>启动控制通道监听</summary>
    private void StartControlMonitor()
    {
        _controlMonitorCts?.Cancel();
        _controlMonitorCts?.Dispose();

        _controlMonitorCts = new CancellationTokenSource();
        _controlMonitorTask = Task.Run(() => ControlMonitorLoopAsync(_controlMonitorCts.Token));
    }

    /// <summary>控制通道监听循环</summary>
    private async Task ControlMonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_ssl is null || State != VpnConnectionState.Connected)
                {
                    await Task.Delay(500, ct);
                    continue;
                }

                // 添加对 TCP 连接状态的严厉检查
                // IsSocketClosed 为真，或者 Windows 层面检测到 Disconnected
                if (_ssl.IsSocketClosed || !_ssl.IsConnected)
                {
                    LogMessage("[Control] TCP 连接已断开 (SocketClosed/Disconnected)");
                    
                    // 触发错误处理/重连
                    // 这里我们简单地设置为 Error 状态，VpnConnectionManager 会捕捉到 StateChanged 并处理
                    SetState(VpnConnectionState.Error);
                    break;
                }

                if (!_ssl.IsSslReadable)
                {
                     await Task.Delay(500, ct);
                     continue;
                }

                var msg = await ReceiveControlResponseAsync(1000, ct);
                if (msg.Length < 16)
                    continue;

                var (cmd, len) = ReadCmdLenFromFrame(msg);

                if (cmd == VpnProtocol.CmdKeepAliveAlt)
                {
                    Interlocked.Exchange(ref _lastHeartbeatUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    continue;
                }

                if (cmd == VpnProtocol.CmdIpUnavailable)
                {
                    LogMessage("[Control] 收到 IP UNAVAILABLE (0x0009)，连接不可用");
                    SetState(VpnConnectionState.Error);
                    break;
                }

                if (cmd == VpnProtocol.CmdHeartbeat)
                {
                    Interlocked.Exchange(ref _lastHeartbeatUtcMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    // Standard heartbeat: always echo; do NOT treat as kickout.
                    if (IsHeartbeatFrame(msg))
                    {
                        await ReplyHeartbeatAsync(msg, ct);
                        continue;
                    }

                    LogMessage($"[Control] 收到非标准 0x0008 (len={len}, total={msg.Length})，按 kickout/error 处理");
                    SetState(VpnConnectionState.Error);
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // 如果是IO异常，大概率连接已断
                if (ex is IOException || ex.InnerException is System.Net.Sockets.SocketException)
                {
                    LogMessage($"[Control] 监听异常: {ex.Message}");
                    SetState(VpnConnectionState.Error);
                    break;
                }
                try { await Task.Delay(500, ct); } catch { }
            }
        }
    }

    /// <summary>
    /// 选择本次连接实际要配置的路由。
    /// null 表示沿用服务端路由；非 null 表示只使用配置文件中的手动 CIDR 列表。
    /// </summary>
    private List<VpnRoute> ResolveConfiguredRoutes(VpnConnectionInfo info)
    {
        if (_config.ManualRoutes is null)
            return info.Routes.ToList();

        var selected = new List<VpnRoute>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawRoute in _config.ManualRoutes)
        {
            if (string.IsNullOrWhiteSpace(rawRoute))
                continue;

            if (!TryParseManualRoute(rawRoute, info.Gateway, out var route))
            {
                throw new FormatException(
                    $"手动路由格式无效: '{rawRoute}'；应使用 IPv4 CIDR，例如 192.0.2.0/24");
            }

            var key = $"{route.Network}/{route.Mask}";
            if (seen.Add(key))
                selected.Add(route);
        }

        return selected;
    }

    /// <summary>判断地址是否落在任一路由网段内</summary>
    private static bool RoutesCoverAddress(IEnumerable<VpnRoute> routes, string address)
    {
        if (!TryParseIpv4(address, out var ipBytes))
            return false;

        var ip = BinaryPrimitives.ReadUInt32BigEndian(ipBytes);
        foreach (var route in routes)
        {
            if (!TryParseIpv4(route.Network, out var netBytes) || !TryParseIpv4(route.Mask, out var maskBytes))
                continue;

            var mask = BinaryPrimitives.ReadUInt32BigEndian(maskBytes);
            if ((ip & mask) == (BinaryPrimitives.ReadUInt32BigEndian(netBytes) & mask))
                return true;
        }

        return false;
    }

    private static bool IsDefaultRoute(VpnRoute route) =>
        string.Equals(route.Network, "0.0.0.0", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(route.Mask, "0.0.0.0", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析 IPv4 CIDR，并将主机位归零为规范网段。</summary>
    private static bool TryParseManualRoute(string value, string gateway, out VpnRoute route)
    {
        route = default;
        var text = value.Trim();
        var slash = text.LastIndexOf('/');
        if (slash <= 0 || slash >= text.Length - 1)
            return false;

        var addressText = text[..slash].Trim();
        var prefixText = text[(slash + 1)..].Trim();
        if (!IPAddress.TryParse(addressText, out var address) || address.GetAddressBytes().Length != 4)
            return false;
        if (!int.TryParse(prefixText, out var prefix) || prefix is < 0 or > 32)
            return false;

        var ipBytes = address.GetAddressBytes();
        var ipValue = BinaryPrimitives.ReadUInt32BigEndian(ipBytes);
        var maskValue = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        var networkValue = ipValue & maskValue;

        Span<byte> networkBytes = stackalloc byte[4];
        Span<byte> maskBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(networkBytes, networkValue);
        BinaryPrimitives.WriteUInt32BigEndian(maskBytes, maskValue);

        route = new VpnRoute(
            new IPAddress(networkBytes.ToArray()).ToString(),
            new IPAddress(maskBytes.ToArray()).ToString(),
            gateway);
        return true;
    }

    /// <summary>解析配置响应（虚拟 IP、掩码、网关、路由等）</summary>
    private VpnConnectionInfo ParseConfig(ReadOnlySpan<byte> data)
    {
        var info = new VpnConnectionInfo
        {
            ConnectedAt = DateTime.Now
        };

        // 虚拟 IP 在偏移 0x10
        if (data.Length >= 0x14)
        {
            info.VirtualIp = $"{data[0x10]}.{data[0x11]}.{data[0x12]}.{data[0x13]}";
        }

        // 子网掩码在偏移 0x14
        if (data.Length >= 0x18)
        {
            info.SubnetMask = $"{data[0x14]}.{data[0x15]}.{data[0x16]}.{data[0x17]}";
        }

        // 网关与 DNS（常见布局：0x18 网关，0x1C DNS）
        if (data.Length >= 0x1C)
        {
            var gw = $"{data[0x18]}.{data[0x19]}.{data[0x1A]}.{data[0x1B]}";
            if (gw != "0.0.0.0")
            {
                info.Gateway = gw;
            }
        }

        if (data.Length >= 0x20)
        {
            var dns = $"{data[0x1C]}.{data[0x1D]}.{data[0x1E]}.{data[0x1F]}";
            if (dns != "0.0.0.0")
            {
                info.DnsServer = dns;
            }
        }

        // 新版网络配置布局：DNS servers 在 0xB0 开始，最多 3 个 IPv4
        if (string.IsNullOrWhiteSpace(info.DnsServer) && data.Length >= 0xB0 + 12)
        {
            for (int i = 0; i < 3; i++)
            {
                int o = 0xB0 + i * 4;
                var dns = $"{data[o]}.{data[o + 1]}.{data[o + 2]}.{data[o + 3]}";
                if (dns != "0.0.0.0")
                {
                    info.DnsServer = dns;
                    break;
                }
            }
        }

        // 兜底网关：如果未解析到有效网关，尝试使用子网 .1
        if (string.IsNullOrWhiteSpace(info.Gateway) || info.Gateway == "0.0.0.0" || info.Gateway == "0.0.0.2")
        {
            if (TryBuildDefaultGateway(info.VirtualIp, info.SubnetMask, out var fallbackGw))
            {
                info.Gateway = fallbackGw;
            }
        }

        // 新版网络配置布局：routeCount @ 0xC8 (u32 BE), routes @ 0xCC, 12B/entry (net/mask/gw)
        if (data.Length >= 0xCC + 12)
        {
            uint routeCount = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(0xC8, 4));
            if (routeCount > 0 && routeCount <= 1024)
            {
                int maxEntries = (int)Math.Min(routeCount, 256); // avoid pathological configs
                int needed = 0xCC + maxEntries * 12;
                if (data.Length >= needed)
                {
                    for (int n = 0; n < maxEntries; n++)
                    {
                        int i = 0xCC + n * 12;
                        var netBytes = data.Slice(i, 4);
                        var maskBytes = data.Slice(i + 4, 4);
                        var gwBytes = data.Slice(i + 8, 4);

                        if (netBytes.SequenceEqual("\0\0\0\0"u8) && maskBytes.SequenceEqual("\0\0\0\0"u8))
                            continue;

                        if (TryBuildRoute(netBytes, maskBytes, gwBytes, info.Gateway, out var route))
                            info.Routes.Add(route);
                    }
                }
            }
        }

        // 路由表（旧版布局）：0xA8 偏移，12 字节/条（network/mask/gateway）
        if (info.Routes.Count == 0 && data.Length >= 0xA8 + 12)
        {
            for (int i = 0xA8; i <= data.Length - 12; i += 12)
            {
                var netBytes = data.Slice(i, 4);
                var maskBytes = data.Slice(i + 4, 4);
                var gwBytes = data.Slice(i + 8, 4);

                if (netBytes.SequenceEqual("\0\0\0\0"u8) && maskBytes.SequenceEqual("\0\0\0\0"u8))
                    continue;

                if (TryBuildRoute(netBytes, maskBytes, gwBytes, info.Gateway, out var route))
                {
                    info.Routes.Add(route);
                }

                if (info.Routes.Count > 64) break;
            }
        }

        // 兼容旧布局：0x108 偏移，8 字节/条（network/mask）
        if (info.Routes.Count == 0 && data.Length >= 0x108 + 8)
        {
            for (int i = 0x108; i <= data.Length - 8; i += 8)
            {
                var netBytes = data.Slice(i, 4);
                var maskBytes = data.Slice(i + 4, 4);

                if (netBytes.SequenceEqual("\0\0\0\0"u8) && maskBytes.SequenceEqual("\0\0\0\0"u8))
                    continue;

                if (TryBuildRoute(netBytes, maskBytes, default, info.Gateway, out var route))
                {
                    info.Routes.Add(route);
                }

                if (info.Routes.Count > 64) break;
            }
        }

        return info;
    }

    /// <summary>根据网络/掩码/网关构造路由</summary>
    private static bool TryBuildRoute(ReadOnlySpan<byte> netBytes, ReadOnlySpan<byte> maskBytes, ReadOnlySpan<byte> gwBytes, string defaultGateway, out VpnRoute route)
    {
        route = default;

        // 尝试按原序
        if (IsValidNetmask(maskBytes))
        {
            var network = $"{netBytes[0]}.{netBytes[1]}.{netBytes[2]}.{netBytes[3]}";
            var mask = $"{maskBytes[0]}.{maskBytes[1]}.{maskBytes[2]}.{maskBytes[3]}";
            var gateway = gwBytes.Length == 4
                ? $"{gwBytes[0]}.{gwBytes[1]}.{gwBytes[2]}.{gwBytes[3]}"
                : defaultGateway;
            if (gateway == "0.0.0.0") gateway = defaultGateway;
            route = new VpnRoute(network, mask, gateway);
            return true;
        }

        // 尝试按反序（小端）
        Span<byte> revNet = stackalloc byte[4];
        Span<byte> revMask = stackalloc byte[4];
        revNet[0] = netBytes[3]; revNet[1] = netBytes[2]; revNet[2] = netBytes[1]; revNet[3] = netBytes[0];
        revMask[0] = maskBytes[3]; revMask[1] = maskBytes[2]; revMask[2] = maskBytes[1]; revMask[3] = maskBytes[0];

        if (IsValidNetmask(revMask))
        {
            var network = $"{revNet[0]}.{revNet[1]}.{revNet[2]}.{revNet[3]}";
            var mask = $"{revMask[0]}.{revMask[1]}.{revMask[2]}.{revMask[3]}";
            var gateway = defaultGateway;
            if (gwBytes.Length == 4)
            {
                Span<byte> revGw = stackalloc byte[4];
                revGw[0] = gwBytes[3]; revGw[1] = gwBytes[2]; revGw[2] = gwBytes[1]; revGw[3] = gwBytes[0];
                gateway = $"{revGw[0]}.{revGw[1]}.{revGw[2]}.{revGw[3]}";
            }
            if (gateway == "0.0.0.0") gateway = defaultGateway;
            route = new VpnRoute(network, mask, gateway);
            return true;
        }

        return false;
    }

    /// <summary>判断掩码是否合法（连续 1 后连续 0）</summary>
    private static bool IsValidNetmask(ReadOnlySpan<byte> mask)
    {
        if (mask.Length != 4) return false;

        uint value = (uint)(mask[0] << 24 | mask[1] << 16 | mask[2] << 8 | mask[3]);
        if (value == 0 || value == 0xFFFFFFFF) return false;

        // 连续 1 再连续 0 的形式
        uint inverted = ~value;
        return (inverted & (inverted + 1)) == 0;
    }

    /// <summary>尝试由 IP + 掩码推导默认网关（.1）</summary>
    private static bool TryBuildDefaultGateway(string ip, string mask, out string gateway)
    {
        gateway = string.Empty;
        if (!TryParseIpv4(ip, out var ipBytes) || !TryParseIpv4(mask, out var maskBytes))
        {
            return false;
        }

        // 计算网段并取 .1
        var gwBytes = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            gwBytes[i] = (byte)(ipBytes[i] & maskBytes[i]);
        }
        gwBytes[3] = 1;

        gateway = $"{gwBytes[0]}.{gwBytes[1]}.{gwBytes[2]}.{gwBytes[3]}";
        return true;
    }

    /// <summary>解析 IPv4 字符串</summary>
    private static bool TryParseIpv4(string ip, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(ip)) return false;

        var parts = ip.Split('.');
        if (parts.Length != 4) return false;

        var result = new byte[4];
        for (int i = 0; i < 4; i++)
        {
            if (!byte.TryParse(parts[i], out result[i])) return false;
        }

        bytes = result;
        return true;
    }

    /// <summary>解析 UDPS 密钥（返回 16 字节 key）</summary>
    private static byte[]? ParseUdpsKey(ReadOnlySpan<byte> data)
    {
        // 格式: [Header 16B] [TransMode 4B] [Key 16B]
        if (data.Length >= 36)
        {
            return data[20..36].ToArray();
        }
        return null;
    }

    /// <summary>构造 ACK 控制包</summary>
    private static byte[] BuildAckPacket(ReadOnlySpan<byte> counter)
    {
        var packet = new byte[20];
        var writer = new SpanWriter(packet);
        writer.WriteMagic();
        writer.WriteBytes(counter[..4]);
        writer.WriteUInt16BE(VpnProtocol.CmdAck);
        writer.WriteUInt16BE(0x0004);
        writer.WriteBytes(new byte[] { 0x7d, 0x03, 0x00, 0xb0 });
        return packet;
    }

    /// <summary>构造配置请求控制包</summary>
    private static byte[] BuildConfigRequest(ReadOnlySpan<byte> counter)
    {
        var packet = new byte[16];
        var writer = new SpanWriter(packet);
        writer.WriteMagic();
        writer.WriteBytes(counter[..4]);
        writer.WriteUInt16BE(VpnProtocol.CmdConfig);
        writer.WriteUInt16BE(0x0000);
        return packet;
    }

    private static byte[] BuildConfigRequestWithPayload(ReadOnlySpan<byte> counter, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[16 + payload.Length];
        var writer = new SpanWriter(packet);
        writer.WriteMagic();
        writer.WriteBytes(counter[..4]);
        writer.WriteUInt16BE(VpnProtocol.CmdConfig);
        writer.WriteUInt16BE((ushort)payload.Length);
        writer.WriteBytes(payload);
        return packet;
    }

    private static byte[] BuildConfigRequest32Payload(VpnConfig config)
    {
        var payload = new byte[32];
        // Big-endian 4B fields
        BinaryHelper.WriteUInt32BigEndian(payload.AsSpan(0, 4), (uint)config.TunnelMode);
        BinaryHelper.WriteUInt32BigEndian(payload.AsSpan(4, 4), (uint)config.RouteCoverType);
        BinaryHelper.WriteUInt32BigEndian(payload.AsSpan(8, 4), (uint)config.GmAlgorithmSel);
        return payload;
    }

    /// <summary>构造配置确认/UDPS key 请求包</summary>
    private static byte[] BuildConfigAckPacket(ReadOnlySpan<byte> counter)
    {
        var packet = new byte[20];
        var writer = new SpanWriter(packet);
        writer.WriteMagic();
        writer.WriteBytes(counter[..4]);
        writer.WriteUInt16BE(VpnProtocol.CmdUdpsKey);
        writer.WriteUInt16BE(0x0004);
        writer.WriteBytes(new byte[] { 0x00, 0x00, 0x00, 0x04 });
        return packet;
    }

    /// <summary>构造 UDP 隧道注册请求包</summary>
    private static byte[] BuildUdpRegisterRequest(ReadOnlySpan<byte> counter)
    {
        var packet = new byte[20];
        var writer = new SpanWriter(packet);
        writer.WriteMagic();
        writer.WriteBytes(counter[..4]);
        writer.WriteUInt16BE(VpnProtocol.CmdUdpTunnel);
        writer.WriteUInt16BE(0x0004);
        writer.WriteBytes(new byte[] { 0x00, 0x00, 0x00, 0x04 });
        return packet;
    }

    /// <summary>构造 UDP 探测控制包（TLS 控制通道，16B header）</summary>
    private static byte[] BuildUdpProbeControlPacket(ReadOnlySpan<byte> counter)
    {
        var packet = new byte[16];
        var writer = new SpanWriter(packet);
        writer.WriteMagic();
        writer.WriteBytes(counter[..4]);
        writer.WriteUInt16BE(VpnProtocol.CmdUdpProbe);
        writer.WriteUInt16BE(0x0000);
        return packet;
    }

    /// <summary>启动数据分发器（UDP/TUN 入站包处理）</summary>
    private void StartPacketDispatcher()
    {
        _dispatchCts = new CancellationTokenSource();
        _dispatchTask = Task.Factory.StartNew(
            () => DispatchLoopAsync(_dispatchCts.Token),
            _dispatchCts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    /// <summary>数据分发循环</summary>
    private async Task DispatchLoopAsync(CancellationToken ct)
    {
        if (_udpTunnel is null) return;
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var packet = await _udpTunnel.ReceivePacketAsync(100, ct);
                if (packet is null) continue;

                try
                {
                    var packetMemory = packet.Value.Memory;

                    byte protocol;
                    uint srcIp;
                    uint dstIp;
                    ushort icmpSeq = 0;
                    bool isIcmpReply = false;
                    TcpKey? tcpKey = null;

                    {
                        var span = packet.Value.Span;
                        if (span.Length < 20) continue;
                        int headerLen = (span[0] & 0x0F) * 4;
                        protocol = span[9];
                        srcIp = ReadIpUInt32(span.Slice(12, 4));
                        dstIp = ReadIpUInt32(span.Slice(16, 4));

                        // UDP 探测/控制消息可能会以“伪 UDP 负载”的形式走 UDP 数据通道返回。
                        // 这类 payload 不是合法的 UDP header，不应写入 TUN 交给系统协议栈。
                        if (protocol == 17)
                        {
                            var payload = span.Slice(headerLen);
                            if (TryHandleUdpControlPayload(payload))
                            {
                                Interlocked.Exchange(ref _lastDownlinkActivity, Environment.TickCount64);
                                continue;
                            }
                        }

                        if (protocol == 1)
                        {
                            var icmpData = span.Slice(headerLen);
                            var (type, _, _, seq) = IpPacketBuilder.ParseIcmpHeader(icmpData);
                            if (type == 0)
                            {
                                isIcmpReply = true;
                                icmpSeq = seq;
                            }
                        }
                        else if (protocol == 6)
                        {
                            // 入站 SYN-ACK 也要钳制，否则本机按服务端通告的 MSS(通常 1460) 发送大包，
                            // 封装后超过物理链路 MTU，表现为上传（git push 等）卡死而下载正常。
                            if (_config.TcpMssClamp > 0)
                                VpnLinkPump.TryClampTcpMss(packet.Value.Buffer.AsSpan(0, packet.Value.Length), (ushort)_config.TcpMssClamp);

                            var tcpData = span.Slice(headerLen);
                            var (srcPort, dstPort, _, _, _) = IpPacketBuilder.ParseTcpHeader(tcpData);
                            tcpKey = new TcpKey(srcIp, srcPort, dstIp, dstPort);
                        }
                    }

                    // 更新下行活动时间
                    Interlocked.Exchange(ref _lastDownlinkActivity, Environment.TickCount64);

                    if (isIcmpReply)
                    {
                        _icmpQueue.Enqueue(new IcmpReply(srcIp, icmpSeq));
                        _icmpSignal.Release();
                        if (_link is not null && _link.WriteIpPacket(packetMemory.Span))
                        {
                            Interlocked.Increment(ref _linkWritePackets);
                            Interlocked.Add(ref _linkWriteBytes, packetMemory.Length);
                        }
                        continue;
                    }

                    if (tcpKey.HasValue && _tcpConnections.TryGetValue(tcpKey.Value, out var conn))
                    {
                        _ = conn.HandlePacketAsync(packetMemory, ct);
                    }

                    // 写入 TAP 交给专用写线程，避免阻塞调度
                    if (_link is not null && _link.WriteIpPacket(packetMemory.Span))
                    {
                        Interlocked.Increment(ref _linkWritePackets);
                        Interlocked.Add(ref _linkWriteBytes, packetMemory.Length);
                    }
                }
                finally
                {
                    packet.Value.Return();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 忽略单包错误
            }
        }

    }

    /// <summary>TCP 连接键（用于字典索引）</summary>
    private readonly record struct TcpKey(uint RemoteIp, ushort RemotePort, uint LocalIp, ushort LocalPort);
    /// <summary>ICMP 回包记录</summary>
    private readonly record struct IcmpReply(uint SourceIp, ushort Sequence);

    /// <summary>读取 IPv4 地址为 UInt32（大端）</summary>
    private static uint ReadIpUInt32(ReadOnlySpan<byte> bytes) =>
        BinaryPrimitives.ReadUInt32BigEndian(bytes);


    /// <summary>启动健康检查</summary>
    private void StartHealthCheck()
    {
        // 初始化活动时间
        Interlocked.Exchange(ref _lastDownlinkActivity, Environment.TickCount64);
        
        _healthCheckCts = new CancellationTokenSource();
        _healthCheckTask = Task.Run(() => HealthCheckLoopAsync(_healthCheckCts.Token));
    }

    /// <summary>健康检查循环</summary>
    private async Task HealthCheckLoopAsync(CancellationToken ct)
    {
        long lastTunReadBytes = 0;
        long lastTunReadPackets = 0;
        long lastUdpDequeued = 0;
        long pendingProbeBytes = 0;
        long pendingProbePackets = 0;
        int probeFailStreak = 0;
        long lastUdpDiagnosticLogTick = 0;

        while (!ct.IsCancellationRequested && State == VpnConnectionState.Connected)
        {
            try
            {
                await Task.Delay(HealthCheckIntervalMs, ct);

                if (State != VpnConnectionState.Connected)
                    break;

                var lastActivity = Interlocked.Read(ref _lastDownlinkActivity);
                var now = Environment.TickCount64;
                var inactiveMs = now - lastActivity;

                // 上行（本机 -> VPN）是否有流量：从 TUN 读取计数判断。
                var tunReadBytes = _linkPump?.ReadBytes ?? 0;
                var tunReadPackets = _linkPump?.ReadPackets ?? 0;
                var uplinkBytesDelta = tunReadBytes - lastTunReadBytes;
                var uplinkPacketsDelta = tunReadPackets - lastTunReadPackets;
                if (uplinkBytesDelta > 0 || uplinkPacketsDelta > 0)
                {
                    pendingProbeBytes += Math.Max(0, uplinkBytesDelta);
                    pendingProbePackets += Math.Max(0, uplinkPacketsDelta);
                }

                // UDP 发送队列是否在消化、以及是否连续发送失败。
                var udpStats = _udpTunnel?.GetSendQueueStats() ?? default;
                var dequeuedDelta = udpStats.dequeued - lastUdpDequeued;
                var udpDepth = udpStats.depth;
                var udpQueueWarningDepth = Math.Max(1, (_udpTunnel?.SendQueueCapacity ?? 1024) * 3 / 4);
                var sendFailures = _udpTunnel?.ConsecutiveSendFailures ?? 0;

                // UDP 只作为诊断信号，不作为断线判定来源。
                // SSLVPN 会话存活以 TCP 控制通道为准，避免 UDP 空闲/NAT/策略导致误判重连。
                if (sendFailures >= 50)
                {
                    LogUdpDiagnosticOncePerMinute(ref lastUdpDiagnosticLogTick,
                        $"[Health] UDP 连续发送失败次数较多 ({sendFailures})，仅记录诊断，不断开连接");
                }

                if (udpDepth >= udpQueueWarningDepth && dequeuedDelta <= 0 && (uplinkBytesDelta > 0 || uplinkPacketsDelta > 0))
                {
                    LogUdpDiagnosticOncePerMinute(ref lastUdpDiagnosticLogTick,
                        $"[Health] UDP 发送队列堆积且未消化 (depth={udpDepth})，仅记录诊断，不断开连接");
                }

                if (inactiveMs > InactivityTimeoutMs)
                {
                    if (!_config.EnableActiveHealthProbe || (pendingProbeBytes <= 0 && pendingProbePackets <= 0))
                    {
                        lastTunReadBytes = tunReadBytes;
                        lastTunReadPackets = tunReadPackets;
                        lastUdpDequeued = udpStats.dequeued;
                        continue;
                    }

                    // UDP probe 主动探测已移除。保留显式配置的 ICMP ping 探测模式。
                    if (_config.ActiveHealthProbeMode == ActiveHealthProbeMode.IcmpPing && ConnectionInfo is not null)
                    {
                        bool ok;
                        try
                        {
                            ok = await ActiveIcmpPingProbeAsync(ct);
                        }
                        catch
                        {
                            ok = false;
                        }

                        if (ok)
                        {
                            probeFailStreak = 0;
                            pendingProbeBytes = 0;
                            pendingProbePackets = 0;
                            Interlocked.Exchange(ref _lastDownlinkActivity, Environment.TickCount64);
                            LogMessage("[Health] 主动探测成功 (ICMP ping)");
                        }
                        else
                        {
                            probeFailStreak++;
                            LogUdpDiagnosticOncePerMinute(ref lastUdpDiagnosticLogTick,
                                $"[Health] 主动探测失败 (ICMP ping) (streak={probeFailStreak})，仅记录诊断，不断开连接");
                        }
                    }
                    else
                    {
                        pendingProbeBytes = 0;
                        pendingProbePackets = 0;
                    }
                }

                lastTunReadBytes = tunReadBytes;
                lastTunReadPackets = tunReadPackets;
                lastUdpDequeued = udpStats.dequeued;
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogMessage($"健康检查异常: {ex.Message}");
            }
        }
    }

    private void LogUdpDiagnosticOncePerMinute(ref long lastLogTick, string message)
    {
        var now = Environment.TickCount64;
        if (now - lastLogTick < 60_000)
            return;

        lastLogTick = now;
        LogMessage(message);
    }

    private bool TryHandleUdpControlPayload(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 16) return false;
        if (!payload.Slice(0, 8).SequenceEqual(VpnProtocol.Magic)) return false;

        var (cmd, len) = ReadCmdLenFromFrame(payload);

        if (cmd == VpnProtocol.CmdUdpProbeAck || cmd == VpnProtocol.CmdUdpProbe)
            return true;

        return false;
    }

    private async ValueTask<bool> ActiveIcmpPingProbeAsync(CancellationToken ct)
    {
        // Legacy mode: kept for compatibility but not recommended.
        var targetIp = _config.ActiveHealthProbeTargetIp;
        if (string.IsNullOrWhiteSpace(targetIp) && ConnectionInfo is not null)
            targetIp = ConnectionInfo.Gateway;
        if (string.IsNullOrWhiteSpace(targetIp))
            return false;

        var (ok, _) = await PingAsync(targetIp!, _config.ActiveHealthProbeTimeoutMs, ct);
        return ok;
    }

    /// <summary>设置连接状态并触发事件</summary>
    private void SetState(VpnConnectionState state)
    {
        State = state;
        StateChanged?.Invoke(this, state);
    }

    /// <summary>输出日志并触发事件</summary>
    private void LogMessage(string message)
    {
        Log?.Invoke(this, message);
    }

    public async ValueTask DisposeAsync()
    {
        await _disposeLock.WaitAsync();
        try
        {
            if (_disposed)
                return;

            await DisconnectAsync();
            _crypto.Dispose();
            _disposed = true;
        }
        finally
        {
            _disposeLock.Release();
        }
    }
}
