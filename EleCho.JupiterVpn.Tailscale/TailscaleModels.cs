using System.Text.Json;
using System.Text.Json.Serialization;

namespace EleCho.JupiterVpn.Tailscale;

/// <summary>Tailscale 原生库报告的错误。</summary>
public sealed class TailscaleException(string message) : Exception(message);

/// <summary>启动引擎的参数，对应 native/engine.go 的 startOptions。</summary>
public sealed class TailscaleStartOptions
{
    /// <summary>保存登录状态的目录。</summary>
    public required string StateDir { get; init; }

    /// <summary>网卡名；为空时用平台默认值（Windows "Jupiter Tailscale"，Linux "tailscale0"，macOS 由系统分配 utunN）。</summary>
    public string TunName { get; init; } = "";

    /// <summary>WireGuard 的 UDP 端口，0 表示自动选择。</summary>
    public ushort Port { get; init; }
}

/// <summary>连接设置，对应 native/backend.go 的 upOptions（相当于 tailscale up 的参数）。</summary>
public sealed class TailscaleUpOptions
{
    /// <summary>控制服务器地址，为空时使用官方服务器；自建 Headscale 时填它的地址。</summary>
    public string ControlURL { get; init; } = "";

    /// <summary>预授权密钥，填了就不需要浏览器登录。</summary>
    public string AuthKey { get; init; } = "";

    /// <summary>在 tailnet 里显示的设备名，为空时使用系统主机名。</summary>
    public string Hostname { get; init; } = "";

    /// <summary>接受其它设备通告的子网路由。</summary>
    public bool AcceptRoutes { get; init; } = true;

    /// <summary>使用 tailnet 下发的 DNS 设置（MagicDNS 等）。</summary>
    public bool AcceptDNS { get; init; } = true;

    /// <summary>要使用的出口节点（StableNodeID），为空表示不用。</summary>
    public string ExitNodeID { get; init; } = "";

    /// <summary>使用出口节点时仍然可以直接访问本地局域网。</summary>
    public bool ExitNodeAllowLANAccess { get; init; }

    /// <summary>false 时只登录不连接：登录完成后停在 Stopped 状态，不接管路由和 DNS。</summary>
    public bool WantRunning { get; init; } = true;

    /// <summary>还没登录且没有 AuthKey 时发起浏览器登录（链接通过 <see cref="TailscaleNotify.BrowseToURL"/> 送出）。</summary>
    public bool Login { get; init; }
}

/// <summary>LocalAPI profiles/current 的返回值（ipn.LoginProfile）：当前登录的账号和 tailnet。未连接时也能读到。</summary>
public sealed class TailscaleLoginProfile
{
    [JsonPropertyName("ID")] public string Id { get; set; } = "";
    public string ControlURL { get; set; } = "";
    public TailscaleUserProfile? UserProfile { get; set; }
    public TailscaleNetworkProfile? NetworkProfile { get; set; }
}

public sealed class TailscaleUserProfile
{
    public string LoginName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ProfilePicURL { get; set; } = "";
}

public sealed class TailscaleNetworkProfile
{
    /// <summary>tailnet（组织）名，例如 "example.com" 或 "user.github"。</summary>
    public string DomainName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>MagicDNS 后缀，例如 "tail1234.ts.net"。</summary>
    public string MagicDNSName { get; set; } = "";
}

/// <summary>Tailscale 后端状态，与 ipn.State 的取值一致。</summary>
public enum TailscaleState
{
    NoState = 0,
    InUseOtherUser = 1,
    NeedsLogin = 2,
    NeedsMachineAuth = 3,
    Stopped = 4,
    Starting = 5,
    Running = 6,
}

/// <summary>ipn.Notify 中客户端关心的部分。</summary>
public sealed class TailscaleNotify
{
    public TailscaleState? State { get; private init; }

    /// <summary>需要在浏览器里打开的登录链接。</summary>
    public string? BrowseToURL { get; private init; }

    public string? ErrMessage { get; private init; }

    public bool LoginFinished { get; private init; }

    /// <summary>当前设置（ControlURL、ExitNodeID、RouteAll 等），只读。</summary>
    public JsonElement? Prefs { get; private init; }

    /// <summary>本机或其它设备的信息有变化，需要重新读取状态。</summary>
    public bool PeersChanged { get; private init; }

    internal static TailscaleNotify Parse(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        return new TailscaleNotify
        {
            State = root.TryGetProperty("State", out var state) && state.ValueKind == JsonValueKind.Number ? (TailscaleState)state.GetInt32() : null,
            BrowseToURL = GetString(root, "BrowseToURL"),
            ErrMessage = GetString(root, "ErrMessage"),
            LoginFinished = root.TryGetProperty("LoginFinished", out var lf) && lf.ValueKind != JsonValueKind.Null,
            Prefs = root.TryGetProperty("Prefs", out var prefs) && prefs.ValueKind == JsonValueKind.Object ? prefs.Clone() : null,
            PeersChanged = Has(root, "SelfChange") || Has(root, "PeersChanged") || Has(root, "PeersRemoved") ||
                           Has(root, "PeerChangedPatch") || Has(root, "InitialStatus"),
        };

        static string? GetString(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static bool Has(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    }
}

/// <summary>LocalAPI status 的返回值（ipnstate.Status）中客户端关心的部分。</summary>
public sealed class TailscaleStatus
{
    public string BackendState { get; set; } = "";
    public string? AuthURL { get; set; }
    public string[]? TailscaleIPs { get; set; }
    public TailscalePeer? Self { get; set; }
    public Dictionary<string, TailscalePeer>? Peer { get; set; }

    /// <summary>其它设备（不含本机）。</summary>
    [JsonIgnore]
    public IEnumerable<TailscalePeer> Peers => Peer?.Values ?? Enumerable.Empty<TailscalePeer>();
    public string? MagicDNSSuffix { get; set; }
    public TailscaleTailnet? CurrentTailnet { get; set; }
    public string[]? Health { get; set; }
}

public sealed class TailscaleTailnet
{
    public string Name { get; set; } = "";
}

/// <summary>ipnstate.PeerStatus 中客户端关心的部分。</summary>
public sealed class TailscalePeer
{
    [JsonPropertyName("ID")] public string Id { get; set; } = "";
    public string HostName { get; set; } = "";
    public string DNSName { get; set; } = "";
    public string OS { get; set; } = "";
    public string[]? TailscaleIPs { get; set; }
    public string[]? PrimaryRoutes { get; set; }
    public string[]? Tags { get; set; }
    public bool Online { get; set; }
    public bool Active { get; set; }
    public bool ExitNode { get; set; }
    public bool ExitNodeOption { get; set; }
    /// <summary>DERP 中继区域（例如 "tok"）；直连时 <see cref="CurAddr"/> 非空。</summary>
    public string Relay { get; set; } = "";
    /// <summary>当前直连的地址（ip:port）；为空表示走 DERP 中继。</summary>
    public string CurAddr { get; set; } = "";
    public long RxBytes { get; set; }
    public long TxBytes { get; set; }
    public DateTimeOffset LastSeen { get; set; }
    public DateTimeOffset LastHandshake { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(TailscaleStartOptions))]
[JsonSerializable(typeof(TailscaleUpOptions))]
[JsonSerializable(typeof(TailscaleStatus))]
[JsonSerializable(typeof(TailscaleLoginProfile))]
internal sealed partial class TailscaleJsonContext : JsonSerializerContext;
