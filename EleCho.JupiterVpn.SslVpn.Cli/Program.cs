using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using EleCho.JupiterVpn.SslVpn;

// ═══════════════════════════════════════════════════════════════════
//  SSLVPN Client - 命令行版本
//  用法: sslvpn [配置文件路径]
//        sslvpn --help
// ═══════════════════════════════════════════════════════════════════

var version = typeof(Program).Assembly.GetName().Version!.ToString(3);
var configPath = args.Length > 0
    ? args[0]
    : (File.Exists("vpn_file.ini") ? "vpn_file.ini" : "vpn.json");

if (configPath is "--help" or "-h")
{
    PrintUsage();
    return 0;
}

if (configPath == "--version" || configPath == "-v")
{
    Console.WriteLine($"JupiterVPN SSL VPN CLI v{version}");
    return 0;
}

// 加载配置
VpnConfig config;
try
{
    config = LoadConfig(configPath);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[错误] 加载配置失败: {ex.Message}");
    Console.Error.WriteLine($"配置文件路径: {Path.GetFullPath(configPath)}");
    PrintUsage();
    return 1;
}

Console.WriteLine($"""
╔══════════════════════════════════════════════╗
║        JupiterVPN SSL VPN CLI v{version,-5}         ║
╚══════════════════════════════════════════════╝
服务器: {config.Server}:{config.Port}
用户名: {config.Username}
适配器: {config.AdapterName}
""");
if (config.ManualRoutes is not null)
    Console.WriteLine($"路由模式: 手动（{config.ManualRoutes.Count} 条）");

// 设置信号处理
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("\n[信号] 收到中断信号，正在断开连接...");
    cts.Cancel();
};

// Unix 信号处理 (SIGTERM)。必须持有注册对象，否则可能被 GC 提前注销。
using var sigtermRegistration = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
    ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        Console.WriteLine("\n[信号] 收到 SIGTERM，正在断开连接...");
        cts.Cancel();
    });

// 日志输出
VirtualNetworkAdapter.DiagnosticsLog = msg => Console.WriteLine($"  [TUN] {msg}");

await using var vpn = new SslVpnClient(config);

var reconnectRequested = 0;
var initialReconnectBackoff = TimeSpan.FromSeconds(5);
var reconnectBackoff = initialReconnectBackoff;
var maxReconnectBackoff = TimeSpan.FromMinutes(2);
var stableConnectionThreshold = TimeSpan.FromMinutes(1);

vpn.StateChanged += (_, state) =>
{
    Console.WriteLine($"[状态] {state}");
    if (state == VpnConnectionState.Error)
        Interlocked.Exchange(ref reconnectRequested, 1);
};
vpn.Log += (_, msg) => Console.WriteLine($"  {msg}");

static TimeSpan IncreaseBackoff(TimeSpan current, TimeSpan maximum)
{
    return TimeSpan.FromSeconds(Math.Min(maximum.TotalSeconds, current.TotalSeconds * 2));
}

try
{
    var statsInterval = TimeSpan.FromSeconds(30);
    var hasConnected = false;
    var failedAttempts = 0;

    while (!cts.Token.IsCancellationRequested)
    {
        // 每次尝试都从已完整清理的状态开始，且使用只链接应用退出的新令牌。
        try
        {
            await vpn.DisconnectAsync();
            Interlocked.Exchange(ref reconnectRequested, 0);
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

            Console.WriteLine(hasConnected || failedAttempts > 0 ? "\n[重连中...]" : "\n[连接中...]");
            await vpn.ConnectAsync(attemptCts.Token);

            if (vpn.State != VpnConnectionState.Connected || vpn.ConnectionInfo is null)
                throw new InvalidOperationException("连接流程结束，但 VPN 未进入 Connected 状态");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            break;
        }
        catch (Exception ex)
        {
            failedAttempts++;
            Console.Error.WriteLine($"[错误] 连接尝试失败: {ex.Message}");

            try
            {
                await vpn.DisconnectAsync();
            }
            catch (Exception cleanupEx)
            {
                Console.Error.WriteLine($"[错误] 清理失败连接时发生异常: {cleanupEx.Message}");
            }

            var delay = reconnectBackoff;
            reconnectBackoff = IncreaseBackoff(reconnectBackoff, maxReconnectBackoff);
            Console.WriteLine($"[重连] {delay.TotalSeconds:0} 秒后进行第 {failedAttempts + 1} 次连接尝试...");
            await Task.Delay(delay, cts.Token);
            continue;
        }

        hasConnected = true;
        failedAttempts = 0;

        var connectedAt = DateTime.UtcNow;
        var lastStats = connectedAt;
        var info = vpn.ConnectionInfo!;
        Console.WriteLine($"""

[已连接]
  虚拟 IP: {info.VirtualIp}
  子网掩码: {info.SubnetMask}
  网关: {info.Gateway}
  路由数量: {info.Routes.Count}
  适配器: {vpn.VirtualAdapterName}
  TUN 状态: {(vpn.IsTunOpen ? "已启动" : "未启动")}
""");
        Console.WriteLine("\n按 Ctrl+C 断开连接...\n");

        while (!cts.Token.IsCancellationRequested)
        {
            await Task.Delay(1000, cts.Token);

            if (Volatile.Read(ref reconnectRequested) != 0 ||
                vpn.State != VpnConnectionState.Connected ||
                vpn.IsControlSocketClosed)
            {
                break;
            }

            if (DateTime.UtcNow - lastStats >= statsInterval)
            {
                lastStats = DateTime.UtcNow;
                var (_, _, depth, maxDepth) = vpn.UdpSendQueueStats;
                Console.WriteLine($"[统计] 状态:{vpn.State} TUN读:{vpn.TunReadPackets} TUN写:{vpn.TunWritePackets} UDP队列深度:{depth}/{maxDepth}");
            }
        }

        if (cts.Token.IsCancellationRequested)
            break;

        var connectedDuration = DateTime.UtcNow - connectedAt;
        if (connectedDuration >= stableConnectionThreshold)
            reconnectBackoff = initialReconnectBackoff;

        Console.WriteLine($"[重连] 连接在 {connectedDuration.TotalSeconds:0} 秒后中断，正在清理并重新连接...");
        try
        {
            await vpn.DisconnectAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[错误] 重连前清理旧连接失败: {ex.Message}");
        }
    }
}
catch (OperationCanceledException)
{
    // 正常取消
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[错误] {ex.Message}");
    return 1;
}
finally
{
    Console.WriteLine("\n[断开连接中...]");
    try
    {
        await vpn.DisconnectAsync();
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[错误] 最终断开失败: {ex.Message}");
    }
    Console.WriteLine("[已断开]");
}

return 0;

// ═══════════════════════════════════════════════════════════════════
//  辅助函数
// ═══════════════════════════════════════════════════════════════════

static void PrintUsage()
{
    Console.WriteLine("""

用法: sslvpn [选项] [配置文件]

选项:
  -h, --help      显示帮助信息
  -v, --version   显示版本信息

配置文件:
  默认读取当前目录的 vpn.json

配置文件示例 (vpn.json):
{
  "server": "vpn.example.com",
  "port": 10443,
  "username": "user",
  "password": "pass",
  "adapterName": "sslvpn0",
  "adapterMtu": 1400
}

手动路由示例（仅演示格式，请替换为需要走 VPN 的网段）:
{
  "server": "vpn.example.com",
  "port": 10443,
  "username": "user",
  "password": "pass",
  "adapterName": "sslvpn0",
  "manualRoutes": ["192.0.2.0/24"]
}

完整配置选项:
  server              VPN 服务器地址 (必填)
  port                VPN 服务器端口 (默认: 10443)
  username            用户名 (必填)
  password            密码 (必填)
  connectTimeout      TCP/TLS 单次连接超时毫秒数 (默认: 30000)
  enableVirtualAdapter 启用虚拟网卡 (默认: true)
  adapterName         适配器名称 (默认: sslvpn0)
  adapterMtu          MTU 大小 (默认: 1400)
  heartbeatInterval   心跳间隔毫秒 (默认: 15000)
  tcpMssClamp         TCP MSS 钳制 (默认: 1200)
  useDefaultGateway   设置默认网关 (默认: false)
  manualRoutes        手动 IPv4 CIDR 数组；字段存在即只创建这些路由，[] 表示不创建服务端路由
""");
}

static VpnConfig LoadConfig(string path)
{
    if (!File.Exists(path))
    {
        throw new FileNotFoundException($"配置文件不存在: {path}");
    }

    // 兼容 ini (官方导出的 vpn_file.ini) 与 json
    if (path.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
    {
        var ini = LoadIniConfig(path);
        var (username, password) = LoadCredentials(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return new VpnConfig
        {
            Server = ini.server,
            Port = ini.port,
            Username = username,
            Password = password,
            EnableVirtualAdapter = true,
            AdapterName = "sslvpn0",
            AdapterMtu = 1400,
            HeartbeatInterval = 15000,
            TcpMssClamp = 1200,
            UdpSendWorkers = 1,
            DisableAdapterOffloads = false,
            UseDefaultGateway = false,
            TunnelMode = ini.tunnelMode,
            RouteCoverType = ini.routeCoverType,
            GmAlgorithmSel = ini.gmAlgorithmSel
        };
    }

    var json = File.ReadAllText(path);
    var config = JsonSerializer.Deserialize(json, VpnConfigJsonContext.Default.VpnConfigJson)
        ?? throw new InvalidOperationException("配置文件解析失败");

    // 若未提供账号密码，尝试从 account-password.txt / 环境变量获取（避免把密码写进 json）
    string? username2 = config.Username;
    string? password2 = config.Password;
    if (string.IsNullOrWhiteSpace(username2) || string.IsNullOrWhiteSpace(password2))
    {
        var (u, p) = LoadCredentials(Path.GetDirectoryName(Path.GetFullPath(path))!);
        username2 ??= u;
        password2 ??= p;
    }

    return new VpnConfig
    {
        Server = config.Server ?? throw new InvalidOperationException("缺少 server 配置"),
        Port = config.Port ?? 10443,
        Username = username2 ?? throw new InvalidOperationException("缺少 username 配置"),
        Password = password2 ?? throw new InvalidOperationException("缺少 password 配置"),
        ConnectTimeout = config.ConnectTimeout ?? 30000,
        EnableVirtualAdapter = config.EnableVirtualAdapter ?? true,
        AdapterName = config.AdapterName ?? "sslvpn0",
        AdapterMtu = config.AdapterMtu ?? 1400,
        HeartbeatInterval = config.HeartbeatInterval ?? 15000,
        TcpMssClamp = config.TcpMssClamp ?? 1200,
        UdpSendWorkers = config.UdpSendWorkers ?? 1,
        DisableAdapterOffloads = config.DisableAdapterOffloads ?? false,
        UseDefaultGateway = config.UseDefaultGateway ?? false,
        ManualRoutes = config.ManualRoutes,
        TunnelMode = config.TunnelMode ?? 0,
        RouteCoverType = config.RouteCoverType ?? 0,
        GmAlgorithmSel = config.GmAlgorithmSel ?? 0
    };
}

static (string server, int port, int tunnelMode, int routeCoverType, int gmAlgorithmSel) LoadIniConfig(string path)
{
    string? server = null;
    int? port = null;
    int tunnelMode = 0;
    int routeCoverType = 0;
    int gmAlgorithmSel = 0;

    foreach (var raw in File.ReadLines(path))
    {
        var line = raw.Trim();
        if (line.Length == 0) continue;
        if (line.StartsWith(";", StringComparison.Ordinal) || line.StartsWith("#", StringComparison.Ordinal)) continue;
        if (line.StartsWith("[", StringComparison.Ordinal)) continue;

        var eq = line.IndexOf('=');
        if (eq <= 0) continue;

        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();

        if (key.Equals("GatewayAddress", StringComparison.OrdinalIgnoreCase))
            server = value;
        else if (key.Equals("GatewayPort", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var p))
            port = p;
        else if (key.Equals("TunnelMode", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var tm))
            tunnelMode = tm;
        else if (key.Equals("iroutecoverEnable", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var rc))
            routeCoverType = rc;
        else if (key.Equals("igmalgorithmEnable", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out var gm))
            gmAlgorithmSel = gm;
    }

    if (string.IsNullOrWhiteSpace(server))
        throw new InvalidOperationException("ini 缺少 GatewayAddress");

    return (server, port ?? 10443, tunnelMode, routeCoverType, gmAlgorithmSel);
}

static (string username, string password) LoadCredentials(string startDir)
{
    // 环境变量优先（便于 CI/临时运行）
    var envUser = Environment.GetEnvironmentVariable("JUPITERVPN_USER");
    var envPass = Environment.GetEnvironmentVariable("JUPITERVPN_PASS");
    if (!string.IsNullOrWhiteSpace(envUser) && !string.IsNullOrWhiteSpace(envPass))
        return (envUser!, envPass!);

    var credPath = FindUpwards(startDir, "account-password.txt", maxDepth: 6)
        ?? Path.Combine(startDir, "account-password.txt");

    if (!File.Exists(credPath))
        throw new FileNotFoundException($"找不到账号密码文件: {credPath}（可使用环境变量 JUPITERVPN_USER/JUPITERVPN_PASS 覆盖）");

    string? user = null;
    string? pass = null;
    var free = new List<string>();

    foreach (var raw in File.ReadLines(credPath))
    {
        var line = raw.Trim();
        if (line.Length == 0) continue;
        if (line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal) || line.StartsWith("//", StringComparison.Ordinal))
            continue;

        var sep = line.IndexOf('=');
        if (sep < 0) sep = line.IndexOf(':');

        if (sep > 0)
        {
            var key = line[..sep].Trim().ToLowerInvariant();
            var value = line[(sep + 1)..].Trim();

            if (key is "username" or "user" or "account" or "login")
                user = value;
            else if (key is "password" or "pass" or "pwd")
                pass = value;
            else
                free.Add(line);
            continue;
        }

        free.Add(line);
    }

    if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
    {
        var tokens = free.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (string.IsNullOrWhiteSpace(user) && tokens.Count >= 1) user = tokens[0];
        if (string.IsNullOrWhiteSpace(pass) && tokens.Count >= 2) pass = tokens[1];
    }

    if (string.IsNullOrWhiteSpace(user) || string.IsNullOrWhiteSpace(pass))
        throw new InvalidOperationException("账号密码文件解析失败：需要 username/password 或前两行分别为用户名/密码");

    return (user!, pass!);
}

static string? FindUpwards(string startDir, string fileName, int maxDepth)
{
    var dir = new DirectoryInfo(startDir);
    for (int i = 0; i <= maxDepth && dir is not null; i++)
    {
        var candidate = Path.Combine(dir.FullName, fileName);
        if (File.Exists(candidate))
            return candidate;
        dir = dir.Parent;
    }
    return null;
}

/// <summary>JSON 配置模型（允许 null）</summary>
internal sealed record VpnConfigJson
{
    public string? Server { get; init; }
    public int? Port { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public int? ConnectTimeout { get; init; }
    public bool? EnableVirtualAdapter { get; init; }
    public string? AdapterName { get; init; }
    public int? AdapterMtu { get; init; }
    public int? HeartbeatInterval { get; init; }
    public int? TcpMssClamp { get; init; }
    public int? UdpSendWorkers { get; init; }
    public bool? DisableAdapterOffloads { get; init; }
    public bool? UseDefaultGateway { get; init; }
    public List<string>? ManualRoutes { get; init; }
    public int? TunnelMode { get; init; }
    public int? RouteCoverType { get; init; }
    public int? GmAlgorithmSel { get; init; }
}

/// <summary>JSON Source Generator（AOT/Trimming 兼容）</summary>
[JsonSerializable(typeof(VpnConfigJson))]
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
internal partial class VpnConfigJsonContext : JsonSerializerContext { }
