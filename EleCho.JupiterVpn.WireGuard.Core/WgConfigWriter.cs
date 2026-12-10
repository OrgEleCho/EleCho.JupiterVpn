using System;
using System.Linq;
using System.Text;

namespace EleCho.JupiterVpn.WireGuard;

public static class WgConfigWriter
{
    public static string ToText(ClientConfig config)
    {
        if (config.Interface?.PrivateKey is null)
            throw new InvalidOperationException("Interface.PrivateKey is required.");

        var s = new StringBuilder();
        s.AppendLine("[Interface]");
        s.AppendLine($"PrivateKey = {config.Interface.PrivateKey}");

        if (config.Interface.ListenPort.HasValue)
            s.AppendLine($"ListenPort = {config.Interface.ListenPort.Value}");

        if (config.Interface.Addresses is { Length: > 0 })
            s.AppendLine($"Address = {string.Join(", ", config.Interface.Addresses)}");

        if (config.Peers is { Length: > 0 })
        {
            foreach (var peer in config.Peers)
            {
                s.AppendLine();
                s.AppendLine("[Peer]");
                if (!string.IsNullOrWhiteSpace(peer.PublicKey))
                    s.AppendLine($"PublicKey = {peer.PublicKey}");
                if (!string.IsNullOrWhiteSpace(peer.PresharedKey))
                    s.AppendLine($"PresharedKey = {peer.PresharedKey}");
                if (!string.IsNullOrWhiteSpace(peer.Endpoint))
                    s.AppendLine($"Endpoint = {peer.Endpoint}");
                if (peer.AllowedIPs is { Length: > 0 })
                    s.AppendLine($"AllowedIPs = {string.Join(", ", peer.AllowedIPs)}");
                if (peer.PersistentKeepalive.HasValue)
                    s.AppendLine($"PersistentKeepalive = {peer.PersistentKeepalive.Value}");
            }
        }

        return s.ToString();
    }
}
