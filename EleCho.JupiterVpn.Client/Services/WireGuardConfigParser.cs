// EleCho.JupiterVpn.Client - WireGuard 配置文件解析器

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// WireGuard .conf 配置文件解析器
/// </summary>
public static class WireGuardConfigParser
{
    /// <summary>
    /// 从 WireGuard 配置文件解析为 WireGuardProfile
    /// </summary>
    public static WireGuardProfile Parse(string configText, string profileName = "Imported")
    {
        var profile = new WireGuardProfile { Name = profileName };
        var lines = configText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

        string? currentSection = null;
        var peerCount = 0;
        var addressList = new List<string>();
        var dnsList = new List<string>();
        var allowedIpsList = new List<string>();

        foreach (var rawLine in lines)
        {
            // 去掉行内注释（wg-quick 语法：# 之后均为注释；Base64 密钥中不会出现 #）
            var commentIndex = rawLine.IndexOf('#');
            var line = (commentIndex >= 0 ? rawLine[..commentIndex] : rawLine).Trim();

            if (string.IsNullOrEmpty(line))
                continue;

            // 检测段落
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentSection = line[1..^1].Trim().ToLowerInvariant();
                if (currentSection == "peer" && ++peerCount > 1)
                {
                    // 当前配置模型只支持单个对端；静默合并多个 [Peer] 会得到错误的公钥/端点组合。
                    throw new FormatException("暂不支持包含多个 [Peer] 段的配置，请拆分为多个配置文件分别导入");
                }
                continue;
            }

            // 解析 key = value
            var eqIndex = line.IndexOf('=');
            if (eqIndex <= 0) continue;

            var key = line[..eqIndex].Trim().ToLowerInvariant();
            var value = line[(eqIndex + 1)..].Trim();

            switch (currentSection)
            {
                case "interface":
                    ParseInterfaceKey(profile, key, value, addressList, dnsList);
                    break;
                case "peer":
                    ParsePeerKey(profile, key, value, allowedIpsList);
                    break;
            }
        }

        // 保留全部地址（IPv4 + IPv6）。只取一个 IPv4 会让 ::/0 等 IPv6 路由进入一个没有 IPv6 地址的隧道而黑洞。
        if (addressList.Count > 0)
            profile.Address = string.Join(", ", addressList);

        // DNS 服务器与搜索域都保留，连接时再按是否为 IP 区分。
        if (dnsList.Count > 0)
            profile.Dns = string.Join(", ", dnsList);

        // 合并 AllowedIPs
        if (allowedIpsList.Count > 0)
        {
            profile.AllowedIPsText = string.Join(", ", allowedIpsList);
        }

        return profile;
    }

    /// <summary>
    /// 从文件路径加载 WireGuard 配置
    /// </summary>
    public static WireGuardProfile ParseFile(string filePath)
    {
        var configText = File.ReadAllText(filePath);
        var profileName = Path.GetFileNameWithoutExtension(filePath);
        return Parse(configText, profileName);
    }

    /// <summary>
    /// 将 WireGuardProfile 导出为配置文件文本
    /// </summary>
    public static string Export(WireGuardProfile profile)
    {
        var sb = new StringBuilder();

        sb.AppendLine("[Interface]");
        sb.AppendLine($"PrivateKey = {profile.PrivateKey}");

        if (!string.IsNullOrWhiteSpace(profile.Address))
            sb.AppendLine($"Address = {profile.Address}");

        if (!string.IsNullOrWhiteSpace(profile.Dns))
            sb.AppendLine($"DNS = {profile.Dns}");

        if (profile.Mtu > 0)
            sb.AppendLine($"MTU = {profile.Mtu}");

        sb.AppendLine();
        sb.AppendLine("[Peer]");
        sb.AppendLine($"PublicKey = {profile.ServerPublicKey}");

        if (!string.IsNullOrWhiteSpace(profile.PresharedKey))
            sb.AppendLine($"PresharedKey = {profile.PresharedKey}");

        if (!string.IsNullOrWhiteSpace(profile.AllowedIPsText))
            sb.AppendLine($"AllowedIPs = {profile.AllowedIPsText}");

        if (!string.IsNullOrWhiteSpace(profile.ServerEndpoint))
            sb.AppendLine($"Endpoint = {FormatEndpointHost(profile.ServerEndpoint)}:{profile.ServerPort}");

        if (profile.PersistentKeepalive > 0)
            sb.AppendLine($"PersistentKeepalive = {profile.PersistentKeepalive}");

        return sb.ToString();
    }

    private static void ParseInterfaceKey(WireGuardProfile profile, string key, string value, List<string> addressList, List<string> dnsList)
    {
        switch (key)
        {
            case "privatekey":
                profile.PrivateKey = value;
                break;
            case "address":
                // 可能包含多个地址，也可能出现多行 Address
                addressList.AddRange(SplitList(value));
                break;
            case "dns":
                dnsList.AddRange(SplitList(value));
                break;
            case "mtu":
                if (int.TryParse(value, out var mtu) && mtu > 0)
                    profile.Mtu = mtu;
                break;
            case "listenport":
                // 客户端一般不需要监听端口
                break;
        }
    }

    private static void ParsePeerKey(WireGuardProfile profile, string key, string value, List<string> allowedIpsList)
    {
        switch (key)
        {
            case "publickey":
                profile.ServerPublicKey = value;
                break;
            case "presharedkey":
                profile.PresharedKey = value;
                break;
            case "endpoint":
                // 格式: host:port 或 [IPv6]:port
                var lastColon = value.LastIndexOf(':');
                if (lastColon > 0 && (!value.StartsWith('[') || value[lastColon - 1] == ']'))
                {
                    var host = value[..lastColon];
                    if (host.StartsWith('[') && host.EndsWith(']'))
                        host = host[1..^1];
                    profile.ServerEndpoint = host;
                    if (int.TryParse(value[(lastColon + 1)..], out var port))
                        profile.ServerPort = port;
                }
                else
                {
                    profile.ServerEndpoint = value;
                }
                break;
            case "allowedips":
                // 添加到列表
                allowedIpsList.AddRange(SplitList(value));
                break;
            case "persistentkeepalive":
                if (int.TryParse(value, out var keepalive))
                    profile.PersistentKeepalive = keepalive;
                break;
        }
    }

    private static string[] SplitList(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string FormatEndpointHost(string host)
        => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
}
