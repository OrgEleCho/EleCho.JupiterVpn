using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// 开机自启动管理。使用显式任务 XML，避免 Task Scheduler 的电池停机和 72 小时执行上限默认值。
/// </summary>
public sealed class ScheduledTaskManager
{
    public const string TaskName = "EleCho_VPN_AutoStart";
    private const string SystemTaskName = TaskName + "_Service";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    public async Task<bool> ExistsAsync()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        return (await QueryTaskAsync(TaskName)).ExitCode == 0;
    }

    /// <summary>
    /// 检查已有用户登录任务是否安全；旧版任务带有危险默认值时会原地更新。
    /// </summary>
    public async Task<bool> EnsureExistingUserTaskAsync(string exePath, string args = "--autostart")
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!TryNormalizeExecutable(exePath, out var normalizedExe))
            return false;

        var query = await QueryTaskAsync(TaskName);
        if (query.ExitCode != 0)
            return false;

        if (IsUserTaskDefinitionSafe(query.Output, normalizedExe, args))
            return true;

        return await CreateAsync(normalizedExe, args);
    }

    /// <summary>创建或更新当前用户登录自启动任务。</summary>
    public async Task<bool> CreateAsync(string exePath, string args = "--autostart")
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!TryNormalizeExecutable(exePath, out var normalizedExe))
            return false;

        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
            return false;

        var trigger = new XElement(TaskNamespace + "LogonTrigger",
            new XElement(TaskNamespace + "Enabled", true),
            new XElement(TaskNamespace + "UserId", sid));

        var document = BuildTaskDocument(
            principalId: "CurrentUser",
            principalSid: sid,
            logonType: "InteractiveToken",
            trigger,
            normalizedExe,
            args);

        return await RegisterTaskAsync(TaskName, document);
    }

    /// <summary>创建或更新 SYSTEM 启动任务。</summary>
    public async Task<bool> CreateSystemStartupAsync(string exePath, string args = "--autostart --service")
    {
        if (!OperatingSystem.IsWindows())
            return false;

        if (!TryNormalizeExecutable(exePath, out var normalizedExe))
            return false;

        const string localSystemSid = "S-1-5-18";
        var trigger = new XElement(TaskNamespace + "BootTrigger",
            new XElement(TaskNamespace + "Enabled", true));

        var document = BuildTaskDocument(
            principalId: "LocalSystem",
            principalSid: localSystemSid,
            logonType: "ServiceAccount",
            trigger,
            normalizedExe,
            args);

        return await RegisterTaskAsync(SystemTaskName, document);
    }

    public async Task<bool> DeleteAsync()
    {
        if (!OperatingSystem.IsWindows())
            return true;

        var userDeleted = await DeleteTaskIfPresentAsync(TaskName);
        await DeleteTaskIfPresentAsync(SystemTaskName);
        return userDeleted;
    }

    public async Task<bool> IsSystemStartupEnabledAsync()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        return (await QueryTaskAsync(SystemTaskName)).ExitCode == 0;
    }

    private static XDocument BuildTaskDocument(
        string principalId,
        string principalSid,
        string logonType,
        XElement trigger,
        string exePath,
        string args)
    {
        var workingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(TaskNamespace + "Task",
                new XAttribute("version", "1.4"),
                new XElement(TaskNamespace + "RegistrationInfo",
                    new XElement(TaskNamespace + "Description", "JupiterVPN 开机自启动")),
                new XElement(TaskNamespace + "Triggers", trigger),
                new XElement(TaskNamespace + "Principals",
                    new XElement(TaskNamespace + "Principal",
                        new XAttribute("id", principalId),
                        new XElement(TaskNamespace + "UserId", principalSid),
                        new XElement(TaskNamespace + "LogonType", logonType),
                        new XElement(TaskNamespace + "RunLevel", "HighestAvailable"))),
                new XElement(TaskNamespace + "Settings",
                    new XElement(TaskNamespace + "MultipleInstancesPolicy", "IgnoreNew"),
                    new XElement(TaskNamespace + "DisallowStartIfOnBatteries", false),
                    new XElement(TaskNamespace + "StopIfGoingOnBatteries", false),
                    new XElement(TaskNamespace + "AllowHardTerminate", false),
                    new XElement(TaskNamespace + "StartWhenAvailable", true),
                    new XElement(TaskNamespace + "RunOnlyIfNetworkAvailable", false),
                    new XElement(TaskNamespace + "IdleSettings",
                        new XElement(TaskNamespace + "StopOnIdleEnd", false),
                        new XElement(TaskNamespace + "RestartOnIdle", false)),
                    new XElement(TaskNamespace + "AllowStartOnDemand", true),
                    new XElement(TaskNamespace + "Enabled", true),
                    new XElement(TaskNamespace + "Hidden", false),
                    new XElement(TaskNamespace + "RunOnlyIfIdle", false),
                    new XElement(TaskNamespace + "WakeToRun", false),
                    new XElement(TaskNamespace + "ExecutionTimeLimit", "PT0S"),
                    new XElement(TaskNamespace + "Priority", 7)),
                new XElement(TaskNamespace + "Actions",
                    new XAttribute("Context", principalId),
                    new XElement(TaskNamespace + "Exec",
                        new XElement(TaskNamespace + "Command", exePath),
                        new XElement(TaskNamespace + "Arguments", args),
                        new XElement(TaskNamespace + "WorkingDirectory", workingDirectory)))));
    }

    private static bool IsUserTaskDefinitionSafe(string xml, string exePath, string args)
    {
        try
        {
            var document = XDocument.Parse(xml);
            var root = document.Root;
            if (root is null)
                return false;

            var ns = root.Name.Namespace;
            var settings = root.Element(ns + "Settings");
            var principal = root.Element(ns + "Principals")?.Elements(ns + "Principal").FirstOrDefault();
            var action = root.Element(ns + "Actions")?.Elements(ns + "Exec").FirstOrDefault();
            var hasLogonTrigger = root.Element(ns + "Triggers")?.Elements(ns + "LogonTrigger").Any() == true;

            return hasLogonTrigger &&
                   HasValue(settings, ns, "DisallowStartIfOnBatteries", "false") &&
                   HasValue(settings, ns, "StopIfGoingOnBatteries", "false") &&
                   HasValue(settings, ns, "AllowHardTerminate", "false") &&
                   HasValue(settings, ns, "StartWhenAvailable", "true") &&
                   HasValue(settings, ns, "RunOnlyIfNetworkAvailable", "false") &&
                   HasValue(settings, ns, "ExecutionTimeLimit", "PT0S") &&
                   HasValue(settings, ns, "MultipleInstancesPolicy", "IgnoreNew") &&
                   HasValue(principal, ns, "LogonType", "InteractiveToken") &&
                   HasValue(principal, ns, "RunLevel", "HighestAvailable") &&
                   PathsEqual(action?.Element(ns + "Command")?.Value, exePath) &&
                   PathsEqual(action?.Element(ns + "WorkingDirectory")?.Value, Path.GetDirectoryName(exePath)) &&
                   string.Equals(action?.Element(ns + "Arguments")?.Value.Trim(), args.Trim(), StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool HasValue(XElement? parent, XNamespace ns, string name, string expected)
        => string.Equals(parent?.Element(ns + name)?.Value.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        try
        {
            var normalizedLeft = Path.GetFullPath(Environment.ExpandEnvironmentVariables(left.Trim().Trim('"')))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedRight = Path.GetFullPath(Environment.ExpandEnvironmentVariables(right.Trim().Trim('"')))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool TryNormalizeExecutable(string exePath, out string normalizedExe)
    {
        normalizedExe = string.Empty;
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        try
        {
            normalizedExe = Path.GetFullPath(exePath.Trim().Trim('"'));
            return File.Exists(normalizedExe);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> RegisterTaskAsync(string taskName, XDocument document)
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"EleCho.JupiterVpn-{Guid.NewGuid():N}.task.xml");
        try
        {
            await File.WriteAllTextAsync(
                tempPath,
                document.ToString(SaveOptions.DisableFormatting),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var result = await ExecuteAsync("schtasks.exe", ["/Create", "/TN", taskName, "/XML", tempPath, "/F"]);
            return result.ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(tempPath); } catch { }
        }
    }

    private static async Task<bool> DeleteTaskIfPresentAsync(string taskName)
    {
        if ((await QueryTaskAsync(taskName)).ExitCode != 0)
            return true;

        var result = await ExecuteAsync("schtasks.exe", ["/Delete", "/TN", taskName, "/F"]);
        return result.ExitCode == 0;
    }

    private static Task<ExecResult> QueryTaskAsync(string taskName)
        => ExecuteAsync("schtasks.exe", ["/Query", "/TN", taskName, "/XML"]);

    private static async Task<ExecResult> ExecuteAsync(string fileName, IReadOnlyList<string> arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }
        };

        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        try
        {
            if (!process.Start())
                return new ExecResult(-1, string.Empty, "进程启动失败");

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            using var timeoutCts = new CancellationTokenSource(CommandTimeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { await process.WaitForExitAsync(); } catch { }
                return new ExecResult(-1, await outputTask, $"命令执行超过 {CommandTimeout.TotalSeconds:0} 秒");
            }

            return new ExecResult(process.ExitCode, await outputTask, await errorTask);
        }
        catch (Exception ex)
        {
            return new ExecResult(-1, string.Empty, ex.Message);
        }
    }

    private readonly record struct ExecResult(int ExitCode, string Output, string Error);
}
