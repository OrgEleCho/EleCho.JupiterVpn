using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using EleCho.JupiterVpn.Client.Models;
using Microsoft.Win32;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>
/// 直接读写 Windows 本地 NRPT，位置和 Add/Set/Remove-DnsClientNrptRule 写的是同一个注册表键。
/// DNS Client 服务会监视这个键，改动大约半秒内生效，不需要额外通知。
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsNrptStore
{
    private const string LocalRulesPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DnsPolicyConfig";
    // 组策略下发的 NRPT：只要这里有规则，本地规则就全部不生效。
    private const string PolicyRulesPath = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient\DnsPolicyConfig";
    // 多个 Jupiter 进程之间串行化写操作。
    private const string MutexName = @"Global\EleCho.JupiterVpn.SplitDns.v1";

    // ConfigOptions 位：0x2 DNSSEC、0x4 DirectAccess、0x8 普通 DNS 服务器、0x10 名称编码（IDN）。
    private const int GenericDnsServersOption = 0x8;
    private const int IdnOption = 0x10;
    private const int PlainOptions = GenericDnsServersOption | IdnOption;

    private static readonly char[] ServerSeparators = [';', ',', ' ', '\t'];

    // Tailscale 的 MagicDNS 规则都指向 100.100.100.100，由它自己维护。
    private const string TailscaleResolver = "100.100.100.100";

    public static SplitDnsSystemState Read() => BuildState("", "");

    /// <summary>Id 为空时新增规则，否则修改已有规则。</summary>
    public static SplitDnsSystemState Save(SplitDnsRule rule) => WithLock(() =>
    {
        using var root = Registry.LocalMachine.CreateSubKey(LocalRulesPath, writable: true);
        string id;
        if (rule.Id.Length == 0)
        {
            EnsureNoNamespaceConflict(root, null, rule.Namespaces);
            id = "{" + Guid.NewGuid().ToString().ToUpperInvariant() + "}";
            try
            {
                using var key = root.CreateSubKey(id, writable: true);
                key.SetValue("Version", 2, RegistryValueKind.DWord);
                key.SetValue("ConfigOptions", GenericDnsServersOption, RegistryValueKind.DWord);
                key.SetValue("IPSECCARestriction", "", RegistryValueKind.String);
                WriteEditableValues(key, rule);
            }
            catch
            {
                root.DeleteSubKeyTree(id, throwOnMissingSubKey: false);
                throw;
            }
        }
        else
        {
            using var key = OpenExisting(root, rule, writable: true);
            if (IsAdvanced(key))
                throw new InvalidOperationException("此规则包含 DNSSEC / DirectAccess 高级设置，本页面仅支持查看或删除，不能用普通 DNS 字段覆盖。");
            EnsureNoNamespaceConflict(root, rule.Id, rule.Namespaces);
            key.SetValue("ConfigOptions", ReadDword(key, "ConfigOptions") | GenericDnsServersOption, RegistryValueKind.DWord);
            WriteEditableValues(key, rule);
            id = rule.Id;
        }
        return Finish(id);
    });

    public static SplitDnsSystemState Delete(SplitDnsRule rule) => WithLock(() =>
    {
        using var root = Registry.LocalMachine.OpenSubKey(LocalRulesPath, writable: true)
            ?? throw new InvalidOperationException("规则已被删除或不存在，请刷新列表。");
        using (OpenExisting(root, rule, writable: false)) { }
        root.DeleteSubKeyTree(rule.Id, throwOnMissingSubKey: false);
        return Finish("");
    });

    private static void WriteEditableValues(RegistryKey key, SplitDnsRule rule)
    {
        // 先写服务器、最后写命名空间，避免 DNS Client 读到只有命名空间、没有服务器的半成品规则。
        key.SetValue("GenericDNSServers", string.Join(';', rule.DnsServers), RegistryValueKind.String);
        key.SetValue("DisplayName", rule.DisplayName, RegistryValueKind.String);
        key.SetValue("Comment", rule.Comment, RegistryValueKind.String);
        key.SetValue("Name", rule.Namespaces, RegistryValueKind.MultiString);
    }

    private static RegistryKey OpenExisting(RegistryKey root, SplitDnsRule rule, bool writable)
    {
        if (!Guid.TryParse(rule.Id, out _)) throw new InvalidOperationException("无效的 NRPT 规则 ID。");
        var key = root.OpenSubKey(rule.Id, writable)
            ?? throw new InvalidOperationException("规则已被删除或不存在，请刷新列表。");
        if (string.IsNullOrEmpty(rule.Revision) || ComputeRevision(key) != rule.Revision)
        {
            key.Dispose();
            throw new InvalidOperationException("此规则已被其它程序修改，请刷新后重新编辑。");
        }
        if (ReadServers(key).Contains(TailscaleResolver))
        {
            key.Dispose();
            throw new InvalidOperationException("这条规则由 Tailscale 管理，断开 Tailscale 后会自动移除。");
        }
        return key;
    }

    private static void EnsureNoNamespaceConflict(RegistryKey root, string? selfId, string[] namespaces)
    {
        foreach (var name in root.GetSubKeyNames())
        {
            if (string.Equals(name, selfId, StringComparison.OrdinalIgnoreCase)) continue;
            using var other = root.OpenSubKey(name);
            if (other is null) continue;
            var existing = ReadNamespaces(other);
            foreach (var ns in namespaces)
                if (existing.Contains(ns, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"命名空间 {ns} 已有其它规则，请编辑原规则或使用不同的命名空间。");
        }
    }

    private static SplitDnsSystemState Finish(string changedId)
    {
        var warning = "";
        if (!DnsFlushResolverCache())
            warning = "规则已保存，但刷新 DNS 缓存失败。";
        // DNS Client 重新加载规则要几百毫秒，之后再清一次缓存，免得旧结果留在缓存里。
        _ = Task.Delay(1000).ContinueWith(_ => DnsFlushResolverCache(), TaskScheduler.Default);
        try { return BuildState(changedId, warning); }
        catch (Exception ex) { throw new InvalidOperationException("系统操作已完成，但读取最新列表失败，请刷新：" + ex.Message, ex); }
    }

    private static SplitDnsSystemState BuildState(string changedId, string warning)
    {
        var rules = new List<SplitDnsRule>();
        using (var root = Registry.LocalMachine.OpenSubKey(LocalRulesPath))
        {
            if (root is not null)
            {
                foreach (var name in root.GetSubKeyNames())
                {
                    using var key = root.OpenSubKey(name);
                    if (key is not null) rules.Add(ReadRule(name, key));
                }
            }
        }

        // 有组策略规则时本地规则全部不生效；同一命名空间出现在多条本地规则里时，也无法确定哪条生效。
        var overriddenByPolicy = HasPolicyRules();
        var namespaceCounts = rules.SelectMany(r => r.Namespaces)
            .GroupBy(ns => ns, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
            rule.IsEffective = !overriddenByPolicy && rule.Namespaces.Length > 0 && rule.Namespaces.All(ns => namespaceCounts[ns] == 1);

        return new SplitDnsSystemState { Rules = rules, ChangedRuleId = changedId, Warning = warning };
    }

    private static SplitDnsRule ReadRule(string id, RegistryKey key) => new()
    {
        Id = id,
        Namespaces = ReadNamespaces(key),
        DnsServers = ReadServers(key),
        DisplayName = key.GetValue("DisplayName") as string ?? "",
        Comment = key.GetValue("Comment") as string ?? "",
        Revision = ComputeRevision(key),
        IsAdvanced = IsAdvanced(key),
        IsTailscale = ReadServers(key).Contains(TailscaleResolver),
    };

    private static string[] ReadServers(RegistryKey key) => (key.GetValue("GenericDNSServers") as string ?? "")
        .Split(ServerSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string[] ReadNamespaces(RegistryKey key) => key.GetValue("Name") switch
    {
        string[] values => values.Where(v => v.Length > 0).ToArray(),
        string value when value.Length > 0 => [value],
        _ => [],
    };

    private static bool IsAdvanced(RegistryKey key) =>
        (ReadDword(key, "ConfigOptions") & ~PlainOptions) != 0 ||
        !string.IsNullOrEmpty(key.GetValue("IPSECCARestriction") as string);

    private static int ReadDword(RegistryKey key, string name) => key.GetValue(name) is int value ? value : 0;

    private static bool HasPolicyRules()
    {
        using var policy = Registry.LocalMachine.OpenSubKey(PolicyRulesPath);
        return policy is not null && policy.SubKeyCount > 0;
    }

    /// <summary>规则所有值的指纹，用来发现规则在列表刷新之后被其它程序改过。</summary>
    private static string ComputeRevision(RegistryKey key)
    {
        var text = new StringBuilder();
        foreach (var name in key.GetValueNames().Order(StringComparer.OrdinalIgnoreCase))
        {
            text.Append(name.ToUpperInvariant()).Append('\u0001').Append(key.GetValueKind(name)).Append('\u0001');
            text.Append(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) switch
            {
                string[] values => string.Join('\0', values),
                byte[] bytes => Convert.ToHexString(bytes),
                null => "",
                var value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            }).Append('\u0002');
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static SplitDnsSystemState WithLock(Func<SplitDnsSystemState> action)
    {
        using var mutex = new Mutex(false, MutexName);
        bool held;
        try { held = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new InvalidOperationException("等待系统 NRPT 配置锁超时。");
        try { return action(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            throw new InvalidOperationException("没有权限修改 NRPT，请以管理员身份运行。", ex);
        }
        finally { mutex.ReleaseMutex(); }
    }

    [LibraryImport("dnsapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DnsFlushResolverCache();
}
