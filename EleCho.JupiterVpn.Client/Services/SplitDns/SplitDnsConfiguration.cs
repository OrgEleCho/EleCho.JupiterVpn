using System.Globalization;
using System.Net;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

public static class SplitDnsConfiguration
{
    public static string[] SplitEntries(string? text) => (text ?? "").Split(
        [',', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static SplitDnsRule Normalize(SplitDnsRule source)
    {
        if (source.Namespaces.Length is 0 or > 64)
            throw new FormatException("请填写 1 至 64 个命名空间，例如 .example.com。");
        var namespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in source.Namespaces)
        {
            var value = entry.Trim();
            if (value == ".") { namespaces.Add(value); continue; }
            if (value.StartsWith("*.", StringComparison.Ordinal)) value = value[1..];
            var suffix = value.StartsWith('.');
            var host = (suffix ? value[1..] : value).TrimEnd('.');
            try { host = new IdnMapping().GetAscii(host).ToLowerInvariant(); }
            catch (ArgumentException) { throw new FormatException($"命名空间无效：{entry}"); }
            if (host.Length is 0 or > 253 || IPAddress.TryParse(host, out _) ||
                host.Split('.').Any(label => label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-' ||
                    label.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-'))))
                throw new FormatException($"命名空间无效：{entry}。示例：.example.com 或 host.example.com。");
            namespaces.Add((suffix ? "." : "") + host);
        }
        if (source.DnsServers.Length is 0 or > 8)
            throw new FormatException("请填写 1 至 8 个 DNS 服务器 IP。");
        var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in source.DnsServers)
        {
            if (!IPAddress.TryParse(entry, out var ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
                ip.Equals(IPAddress.Broadcast) || ip.IsIPv6Multicast ||
                (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ip.GetAddressBytes()[0] >= 224))
                throw new FormatException($"DNS 服务器无效：{entry}。请填写 IP 地址，不包含端口。");
            servers.Add(ip.ToString());
        }
        return new SplitDnsRule
        {
            Id = source.Id, Revision = source.Revision, Namespaces = namespaces.ToArray(), DnsServers = servers.ToArray(),
            DisplayName = source.DisplayName.Trim(), Comment = source.Comment.Trim()
        };
    }
}
