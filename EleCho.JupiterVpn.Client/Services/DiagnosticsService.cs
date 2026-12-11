using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

public sealed class DiagnosticsService
{
    private readonly ProfileCatalogService _catalog;
    private readonly VpnConnectionManager _connectionManager;

    public DiagnosticsService(ProfileCatalogService catalog, VpnConnectionManager connectionManager)
    {
        _catalog = catalog;
        _connectionManager = connectionManager;
    }

    public async Task<string> BuildDiagnosticsAsync()
    {
        return await Task.Run(async () =>
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== JupiterVPN Diagnostics ===");
            sb.AppendLine($"Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription}");
            sb.AppendLine($"Framework: {RuntimeInformation.FrameworkDescription}");
            sb.AppendLine($"ProcessArch: {RuntimeInformation.ProcessArchitecture}");
            sb.AppendLine($"Tailscale: {EleCho.JupiterVpn.Tailscale.TailscaleRuntime.Version ?? "未内置"}");
            sb.AppendLine($"Machine: {Environment.MachineName}");
            sb.AppendLine($"Uptime(ms): {Environment.TickCount64}");

            sb.AppendLine();
            sb.AppendLine("--- App State ---");
            sb.AppendLine($"Profiles: {_catalog.Profiles.Count}");

            var selected = _catalog.SelectedProfile;
            if (selected is not null)
            {
                sb.AppendLine($"Selected: {selected.Name} ({selected.ProtocolType})");
                sb.AppendLine($"Server: {selected.DisplayServer}");
                sb.AppendLine($"State: {selected.ConnectionState}");
            }
            else
            {
                sb.AppendLine("Selected: <null>");
            }

            foreach (var profile in _catalog.Profiles)
            {
                sb.AppendLine($"- {profile.Name} {profile.ProtocolType} state={profile.ConnectionState} connected={profile.IsConnected} connecting={profile.IsConnecting}");
            }

            sb.AppendLine();
            sb.AppendLine("--- Connections (details) ---");
            foreach (var profile in _catalog.Profiles)
            {
                try
                {
                    var conn = _connectionManager.GetConnection(profile.Id);
                    if (conn is null)
                    {
                        sb.AppendLine($"[{profile.Name}] <no live connection object>");
                        continue;
                    }

                    sb.AppendLine($"[{profile.Name}] type={profile.ProtocolType} connected={conn.IsConnected}");
                    sb.AppendLine($"  VirtualIp={conn.VirtualIp}");
                    sb.AppendLine($"  Gateway={conn.Gateway}");
                    sb.AppendLine($"  Routes={conn.RouteCount}");
                    sb.AppendLine($"  DNS={conn.Dns}");
                    if (conn.SubnetMask is not null)
                        sb.AppendLine($"  SubnetMask={conn.SubnetMask}");
                    if (conn.LastHandshake is not null)
                        sb.AppendLine($"  LastHandshake={conn.LastHandshake}");
                    sb.AppendLine($"  TxBytes={conn.UploadBytes} RxBytes={conn.DownloadBytes}");
                    sb.AppendLine();
                }
                catch
                {
                    sb.AppendLine($"[{profile.Name}] <error collecting diagnostics>");
                }
            }

            if (selected is not null)
            {
                try
                {
                    var conn = _connectionManager.GetConnection(selected.Id);
                    if (conn is not null)
                    {
                        sb.AppendLine();
                        sb.AppendLine("--- Selected Connection ---");
                        sb.AppendLine($"IsConnected: {conn.IsConnected}");
                        sb.AppendLine($"VirtualIp: {conn.VirtualIp}");
                        sb.AppendLine($"Gateway: {conn.Gateway}");
                        sb.AppendLine($"RouteCount: {conn.RouteCount}");
                        sb.AppendLine($"DNS: {conn.Dns}");
                        sb.AppendLine($"LastHandshake: {conn.LastHandshake}");
                        sb.AppendLine($"TxBytes: {conn.UploadBytes}");
                        sb.AppendLine($"RxBytes: {conn.DownloadBytes}");
                    }
                }
                catch
                {
                }
            }

            sb.AppendLine();
            sb.AppendLine("--- Privilege ---");
            sb.AppendLine($"IsAdmin: {IsAdministrator()}");

            sb.AppendLine();
            sb.AppendLine("--- OS Commands (best-effort) ---");
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                sb.AppendLine(await CaptureCommandAsync("ipconfig", "/all", 20000));
                sb.AppendLine(await CaptureCommandAsync("route", "print", 20000));
                sb.AppendLine(await CaptureCommandAsync("powershell", "-NoProfile -Command \"Get-DnsClientServerAddress | Format-List | Out-String -Width 4096\"", 20000));
                sb.AppendLine(await CaptureCommandAsync("powershell", "-NoProfile -Command \"Get-DnsClientNrptPolicy -Effective | Format-List | Out-String -Width 4096\"", 20000));
                sb.AppendLine(await CaptureCommandAsync("powershell", "-NoProfile -Command \"Get-NetIPInterface | Sort-Object ifIndex | Format-Table -AutoSize | Out-String -Width 4096\"", 20000));
                sb.AppendLine(await CaptureCommandAsync("powershell", "-NoProfile -Command \"Get-NetRoute -AddressFamily IPv4 | Sort-Object ifIndex,DestinationPrefix | Select-Object -First 200 | Format-Table -AutoSize | Out-String -Width 4096\"", 20000));
                sb.AppendLine(await CaptureCommandAsync("powershell", "-NoProfile -Command \"Get-NetAdapter | Sort-Object ifIndex | Select-Object -First 50 | Format-Table -AutoSize Name,Status,ifIndex,LinkSpeed,MacAddress | Out-String -Width 4096\"", 20000));
                sb.AppendLine(await CaptureCommandAsync("powershell", "-NoProfile -Command \"Get-NetRoute -AddressFamily IPv4 -DestinationPrefix 0.0.0.0/0 | Format-Table -AutoSize | Out-String -Width 4096\"", 20000));
            }
            else
            {
                sb.AppendLine("Non-Windows: limited diagnostics.");
            }

            return sb.ToString();
        });
    }

    private static bool IsAdministrator()
    {
        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return false;
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> CaptureCommandAsync(string fileName, string arguments, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            using var process = Process.Start(psi);
            if (process is null)
                return $"$ {fileName} {arguments}\n<failed to start>\n";

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = new CancellationTokenSource(timeoutMs);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return $"$ {fileName} {arguments}\n<timeout after {timeoutMs}ms>\n";
            }

            var output = await outputTask;
            var err = await errorTask;
            var combined = string.IsNullOrWhiteSpace(err) ? output : output + "\n[stderr]\n" + err;
            return $"$ {fileName} {arguments}\n(exit={process.ExitCode})\n{TrimLarge(combined, 20000)}\n";
        }
        catch (Exception ex)
        {
            return $"$ {fileName} {arguments}\n<error: {ex.Message}>\n";
        }
    }

    private static string TrimLarge(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text;
        return text[..maxChars] + "\n...<truncated>...\n";
    }
}
