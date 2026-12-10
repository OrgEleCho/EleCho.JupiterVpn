using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.Services;

/// <summary>A thin UI-facing wrapper around Windows' persistent, global NRPT.</summary>
public sealed class WindowsSplitDnsService
{
    public Task<SplitDnsSystemState> ReadAsync(CancellationToken ct = default) =>
        Task.Run(() => OperatingSystem.IsWindows() ? WindowsNrptStore.Read() : throw NotSupported(), ct);

    public Task<SplitDnsSystemState> SaveAsync(SplitDnsRule rule, CancellationToken ct = default)
    {
        var normalized = SplitDnsConfiguration.Normalize(rule);
        if (normalized.Id.Length > 0) ValidateIdentity(normalized);
        return Task.Run(() => OperatingSystem.IsWindows() ? WindowsNrptStore.Save(normalized) : throw NotSupported(), ct);
    }

    public Task<SplitDnsSystemState> DeleteAsync(SplitDnsRule rule, CancellationToken ct = default)
    {
        ValidateIdentity(rule);
        return Task.Run(() => OperatingSystem.IsWindows() ? WindowsNrptStore.Delete(rule) : throw NotSupported(), ct);
    }

    private static void ValidateIdentity(SplitDnsRule rule)
    {
        if (!Guid.TryParse(rule.Id, out _) || string.IsNullOrEmpty(rule.Revision))
            throw new InvalidOperationException("请先刷新并选择一条系统规则。");
    }

    private static PlatformNotSupportedException NotSupported() => new("此工具仅支持 Windows NRPT。");
}
