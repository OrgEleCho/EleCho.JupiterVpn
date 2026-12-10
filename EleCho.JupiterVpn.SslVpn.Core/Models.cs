// EleCho.JupiterVpn.SslVpn.Core - 配置和数据模型
// 使用 C# 14 语法和高性能 API

namespace EleCho.JupiterVpn.SslVpn;

/// <summary>
/// VPN 配置 (使用 record 类型实现不可变配置)
/// </summary>
public sealed record VpnConfig
{
    /// <summary>VPN 服务器地址（域名或 IP）。</summary>
    public required string Server { get; init; }
    /// <summary>VPN 服务器端口。</summary>
    public int Port { get; init; } = 10443;
    /// <summary>登录用户名。</summary>
    public required string Username { get; init; }
    /// <summary>登录密码。</summary>
    public required string Password { get; init; }
    /// <summary>SSL 连接超时时间（毫秒）。</summary>
    public int ConnectTimeout { get; init; } = 30000;
    /// <summary>
    /// 是否使用平台默认规则验证服务器 TLS 证书（包括证书链、有效期和主机名）。
    /// 默认为 false 以兼容现有使用自签名证书的部署；生产环境建议启用。
    /// </summary>
    public bool ValidateServerCertificate { get; init; } = false;
    /// <summary>心跳间隔（毫秒）。</summary>
    public int HeartbeatInterval { get; init; } = 15000;
    /// <summary>是否启用虚拟网卡（系统通道）。</summary>
    public bool EnableVirtualAdapter { get; init; } = false;
    /// <summary>虚拟网卡名称。</summary>
    public string AdapterName { get; init; } = "JupiterVPN";
    /// <summary>配置档唯一标识（用于稳定适配器 GUID）。</summary>
    public Guid? ProfileId { get; init; }
    /// <summary>虚拟网卡 MTU。</summary>
    public int AdapterMtu { get; init; } = 1400;
    /// <summary>TCP MSS 钳制值（用于避免分片）。</summary>
    public int TcpMssClamp { get; init; } = 1200;
    /// <summary>UDP 发送工作线程数量。</summary>
    public int UdpSendWorkers { get; init; } = 4;
    /// <summary>是否禁用网卡卸载功能（可能降低延迟抖动）。</summary>
    public bool DisableAdapterOffloads { get; init; } = false;
    /// <summary>是否设置 VPN 默认网关（全量代理）。</summary>
    public bool UseDefaultGateway { get; init; } = false;

    /// <summary>
    /// 手动指定要加入系统路由表的 IPv4 CIDR 列表。
    /// null 表示沿用服务端下发的路由；非 null 表示启用手动路由模式，空列表表示不添加任何服务端路由。
    /// </summary>
    public IReadOnlyList<string>? ManualRoutes { get; init; }

    /// <summary>是否将虚拟网卡设置为私有网络（Windows）。</summary>
    public bool UsePrivateNetworkProfile { get; init; } = true;

    /// <summary>
    /// UI/配置层隧道模式（用于某些服务器要求的 0x0003/REQVIP 32B payload；0 表示未指定）。
    /// 常见含义：0=SSL, 1=UDPS, 2=UDP。
    /// </summary>
    public int TunnelMode { get; init; } = 0;

    /// <summary>
    /// 路由覆盖类型（对应官方握手/启动参数中的 RouteCoverType；0 表示默认）。
    /// </summary>
    public int RouteCoverType { get; init; } = 0;

    /// <summary>
    /// 国密算法选择（对应官方握手/启动参数中的 GmAlgorithmSel；0 表示默认）。
    /// </summary>
    public int GmAlgorithmSel { get; init; } = 0;

    /// <summary>
    /// 是否启用“主动健康探测”（当服务端不发心跳/连接空闲时，用隧道内探测判断是否断线）。
    /// </summary>
    public bool EnableActiveHealthProbe { get; init; } = true;

    /// <summary>
    /// 主动健康探测模式。
    /// - IcmpPing：隧道内 ICMP ping（很多网关/策略会禁 ping，仅在明确需要时使用）
    /// </summary>
    public ActiveHealthProbeMode ActiveHealthProbeMode { get; init; } = ActiveHealthProbeMode.IcmpPing;

    /// <summary>
    /// 主动健康探测目标 IP。为空时默认使用下发的网关 IP。
    /// </summary>
    public string? ActiveHealthProbeTargetIp { get; init; }

    /// <summary>
    /// 主动健康探测超时时间（毫秒）。
    /// </summary>
    public int ActiveHealthProbeTimeoutMs { get; init; } = 1500;

    /// <summary>
    /// 连续探测失败次数达到该阈值后判定断线。
    /// </summary>
    public int ActiveHealthProbeFailThreshold { get; init; } = 3;

    /// <summary>
    /// 是否启用控制通道 TCP keepalive（不依赖服务端应用层心跳；由 OS 探测死连接）。
    /// </summary>
    public bool EnableTcpKeepAlive { get; init; } = true;

    /// <summary>TCP keepalive 空闲时间（毫秒）。</summary>
    public int TcpKeepAliveTimeMs { get; init; } = 30000;

    /// <summary>TCP keepalive 探测间隔（毫秒）。</summary>
    public int TcpKeepAliveIntervalMs { get; init; } = 10000;

    /// <summary>TCP keepalive 重试次数（不同平台可能不生效）。</summary>
    public int TcpKeepAliveRetryCount { get; init; } = 3;
}

public enum ActiveHealthProbeMode
{
    // 配置文件按数字保存这个枚举；1 是原来的取值，不要改。
    IcmpPing = 1
}

/// <summary>
/// VPN 连接状态
/// </summary>
public enum VpnConnectionState
{
    Disconnected,
    Connecting,
    Authenticating,
    Connected,
    Disconnecting,
    Error
}

/// <summary>
/// VPN 路由信息
/// </summary>
public readonly record struct VpnRoute(string Network, string Mask, string Gateway);

/// <summary>
/// VPN 连接信息
/// </summary>
public sealed class VpnConnectionInfo
{
    /// <summary>分配的虚拟 IP。</summary>
    public string VirtualIp { get; set; } = string.Empty;
    /// <summary>虚拟网卡子网掩码。</summary>
    public string SubnetMask { get; set; } = string.Empty;
    /// <summary>VPN 网关地址。</summary>
    public string Gateway { get; set; } = string.Empty;
    /// <summary>DNS 服务器地址。</summary>
    public string DnsServer { get; set; } = string.Empty;
    /// <summary>会话 ID。</summary>
    public string SessionId { get; set; } = string.Empty;
    /// <summary>连接建立时间。</summary>
    public DateTime ConnectedAt { get; set; }
    /// <summary>本次连接实际配置的路由列表；手动模式下为用户指定的列表。</summary>
    public List<VpnRoute> Routes { get; } = [];
    /// <summary>累计发送字节数。</summary>
    public long BytesSent { get; set; }
    /// <summary>累计接收字节数。</summary>
    public long BytesReceived { get; set; }
}

/// <summary>
/// VPN 协议常量
/// </summary>
public static class VpnProtocol
{
    /// <summary>魔术字节</summary>
    public static ReadOnlySpan<byte> Magic => [0xfe, 0xfc, 0xef, 0xbe, 0xc1, 0x92, 0xa4, 0xd6];
    
    /// <summary>命令: 握手</summary>
    public const ushort CmdHandshake = 0x001D;
    
    /// <summary>命令: ACK确认</summary>
    public const ushort CmdAck = 0x0006;
    
    /// <summary>命令: 配置请求/响应</summary>
    public const ushort CmdConfig = 0x0003;
    
    /// <summary>命令: UDPS密钥</summary>
    public const ushort CmdUdpsKey = 0x000D;
    
    /// <summary>命令: UDP隧道注册</summary>
    public const ushort CmdUdpTunnel = 0x001A;
    
    /// <summary>
    /// 命令: 心跳（部分服务端版本该值也可能表示 Kickout）
    /// </summary>
    public const ushort CmdHeartbeat = 0x0008;

    /// <summary>
    /// 命令: KeepAlive（部分版本将保活定义为 0x0007，而 0x0008 可能用于其它语义）
    /// </summary>
    public const ushort CmdKeepAliveAlt = 0x0007;

    /// <summary>
    /// 命令: IP UNAVAILABLE（官方实现中出现）
    /// </summary>
    public const ushort CmdIpUnavailable = 0x0009;
    
    /// <summary>命令: UDP探测</summary>
    public const ushort CmdUdpProbe = 0x000E;

    /// <summary>
    /// 命令: UDP探测响应/可用性确认（部分样本/实现中出现）
    /// </summary>
    public const ushort CmdUdpProbeAck = 0x000F;
    
    /// <summary>CHIV数据包类型</summary>
    public const ushort ChivType = 0x021C;
    
    /// <summary>默认UDP端口</summary>
    public const int DefaultUdpPort = 443;
}
