using System.Text.Json.Serialization;

namespace EleCho.JupiterVpn.WireGuard;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    WriteIndented = true
)]
[JsonSerializable(typeof(ClientConfig))]
[JsonSerializable(typeof(InterfaceSection))]
[JsonSerializable(typeof(PeerSection))]
[JsonSerializable(typeof(ClientConfig[]))]
public partial class WireGuardCoreJsonContext : JsonSerializerContext
{
}
