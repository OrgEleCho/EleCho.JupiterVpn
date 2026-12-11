namespace EleCho.JupiterVpn.Client.Models;

/// <summary>A local Windows NRPT rule, identified by Windows' rule GUID.</summary>
public sealed class SplitDnsRule
{
    public string Id { get; set; } = "";
    public string[] Namespaces { get; set; } = [];
    public string[] DnsServers { get; set; } = [];
    public string DisplayName { get; set; } = "";
    public string Comment { get; set; } = "";
    public string Revision { get; set; } = "";
    public bool IsAdvanced { get; set; }
    public bool IsEffective { get; set; }
    /// <summary>Tailscale（MagicDNS）写入的规则：由 Tailscale 自己维护，断开时自动移除。</summary>
    public bool IsTailscale { get; set; }

    public bool CanEdit => !IsAdvanced && !IsTailscale;
    public bool CanDelete => !IsTailscale;

    public string NamespaceText => string.Join(", ", Namespaces);
    public string ServerText => string.Join(", ", DnsServers);
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? NamespaceText : DisplayName;
    public string PolicyStatus => IsTailscale ? "由 Tailscale 管理（只读），断开 Tailscale 后自动移除"
        : IsAdvanced ? "含 DNSSEC / DirectAccess 设置"
        : IsEffective ? "有效策略已匹配" : "未匹配有效策略";
}

public sealed class SplitDnsSystemState
{
    public List<SplitDnsRule> Rules { get; set; } = [];
    public string ChangedRuleId { get; set; } = "";
    public string Warning { get; set; } = "";
}
