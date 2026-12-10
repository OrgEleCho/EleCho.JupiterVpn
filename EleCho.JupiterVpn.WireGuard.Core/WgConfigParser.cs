using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace EleCho.JupiterVpn.WireGuard;

public static class WgConfigParser
{
    public static ClientConfig ParseJsonFile(Stream stream)
    {
        var config = JsonSerializer.Deserialize(stream, WireGuardCoreJsonContext.Default.ClientConfig)
                  ?? throw new InvalidOperationException("Failed to parse config.json");
        if (config.Interface?.PrivateKey is null)
            throw new InvalidOperationException("Config missing Interface.PrivateKey.");
        return config;
    }

    public static ClientConfig ParseJsonFile(string path)
    {
        var text = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize(text, WireGuardCoreJsonContext.Default.ClientConfig)
                  ?? throw new InvalidOperationException("Failed to parse config.json");
        if (config.Interface?.PrivateKey is null)
            throw new InvalidOperationException("Config missing Interface.PrivateKey.");
        return config;
    }

    public static ClientConfig ParseFile(string configPath)
    {
        using var reader = new StreamReader(configPath);
        return ParseFile(reader);
    }

    public static ClientConfig ParseFile(TextReader configReader)
    {
        string? section = null;

        var config = new ClientConfig { Interface = new InterfaceSection() };
        var peers = new List<PeerSection>();
        PeerSection? currentPeer = null;

        while (configReader.ReadLine() is string line)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                if (string.Equals(section, "Peer", StringComparison.OrdinalIgnoreCase))
                {
                    currentPeer = new PeerSection();
                    peers.Add(currentPeer);
                }
                continue;
            }

            var idx = line.IndexOf('=');
            if (idx < 0) continue;

            var key = line[..idx].Trim();
            var val = line[(idx + 1)..].Trim();

            var commentIdx = val.IndexOf('#');
            if (commentIdx >= 0) val = val[..commentIdx].Trim();
            commentIdx = val.IndexOf(';');
            if (commentIdx >= 0) val = val[..commentIdx].Trim();

            if (string.Equals(section, "Interface", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(key, "PrivateKey", StringComparison.OrdinalIgnoreCase))
                    config.Interface!.PrivateKey = val;
                else if (string.Equals(key, "ListenPort", StringComparison.OrdinalIgnoreCase))
                {
                    if (ushort.TryParse(val, out var p)) config.Interface!.ListenPort = p;
                }
                else if (string.Equals(key, "Address", StringComparison.OrdinalIgnoreCase))
                    config.Interface!.Addresses = val.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                else if (string.Equals(key, "DNS", StringComparison.OrdinalIgnoreCase))
                    config.Interface!.DNS = val.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
            }
            else if (string.Equals(section, "Peer", StringComparison.OrdinalIgnoreCase) && currentPeer is not null)
            {
                if (string.Equals(key, "PublicKey", StringComparison.OrdinalIgnoreCase))
                    currentPeer.PublicKey = val;
                else if (string.Equals(key, "PresharedKey", StringComparison.OrdinalIgnoreCase))
                    currentPeer.PresharedKey = val;
                else if (string.Equals(key, "Endpoint", StringComparison.OrdinalIgnoreCase))
                    currentPeer.Endpoint = val;
                else if (string.Equals(key, "AllowedIPs", StringComparison.OrdinalIgnoreCase))
                    currentPeer.AllowedIPs = val.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
                else if (string.Equals(key, "PersistentKeepalive", StringComparison.OrdinalIgnoreCase))
                {
                    if (ushort.TryParse(val, out var k)) currentPeer.PersistentKeepalive = k;
                }
            }
        }

        config.Peers = peers.ToArray();
        return config;
    }
}
