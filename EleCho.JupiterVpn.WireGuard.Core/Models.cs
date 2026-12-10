namespace EleCho.JupiterVpn.WireGuard;

public sealed class ClientConfig
{
    public InterfaceSection? Interface { get; set; }
    public PeerSection[]? Peers { get; set; }

}

public sealed class InterfaceSection
{
    public string? PrivateKey { get; set; }
    public ushort? ListenPort { get; set; }
    public string[]? Addresses { get; set; }
    public string[]? DNS { get; set; }
    public string[]? DnsSearchDomains { get; set; }
    public ushort Mtu { get; set; } = 0; // 0 = auto
}

public sealed class PeerSection
{
    public string? PublicKey { get; set; }
    public string? PresharedKey { get; set; }
    public string? Endpoint { get; set; }
    public string[]? AllowedIPs { get; set; }
    public ushort? PersistentKeepalive { get; set; }
}
