namespace EleCho.JupiterVpn.Client.Services;

internal static class WindowsFirewallHelper
{
    private const string RuleName = "EleCho JupiterVpn";
    private static volatile bool _ruleEnsured;

    /// <summary>
    /// 确保当前进程在 Windows 防火墙中有 Inbound Allow 规则（避免 WireGuard UDP 弹窗）。
    /// 幂等：如果规则已存在则不重复添加。
    /// </summary>
    public static void EnsureInboundAllowRule(Action<string>? log = null)
    {
        if (_ruleEnsured || !OperatingSystem.IsWindows())
            return;

        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
                return;

            // 检查规则是否已存在（通过规则名匹配）
            var checkPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"{RuleName}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var checkProcess = System.Diagnostics.Process.Start(checkPsi);
            checkProcess?.WaitForExit(5000);

            if (checkProcess?.ExitCode == 0)
            {
                // 规则已存在
                _ruleEnsured = true;
                return;
            }

            // 添加 Inbound UDP+TCP 规则
            var addPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exePath}\" enable=yes profile=any",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var addProcess = System.Diagnostics.Process.Start(addPsi);
            addProcess?.WaitForExit(5000);

            if (addProcess?.ExitCode == 0)
            {
                log?.Invoke("防火墙规则已添加");
                _ruleEnsured = true;
            }
            else
            {
                log?.Invoke("[WARN] 防火墙规则添加失败（可能导致 Windows 防火墙弹窗）");
            }
        }
        catch (Exception ex)
        {
            log?.Invoke($"[WARN] 防火墙规则设置异常: {ex.Message}");
        }
    }

    public static void EnsureInboundAllowRuleInBackground(Action<string>? log = null)
    {
        if (_ruleEnsured || !OperatingSystem.IsWindows())
            return;

        _ = Task.Run(() => EnsureInboundAllowRule(log));
    }
}
