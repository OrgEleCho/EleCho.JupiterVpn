namespace EleCho.JupiterVpn.Tailscale;

/// <summary>Tailscale 原生库的可用性检查。</summary>
public static class TailscaleRuntime
{
    private static readonly Lazy<string?> s_version = new(() =>
    {
        try { return TailscaleNative.TakeString(TailscaleNative.JtsVersion()); }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    });

    /// <summary>原生库是否随程序一起发布（编译时用 -p:EnableTailscale=false 跳过则不可用）。</summary>
    public static bool IsAvailable => s_version.Value is not null;

    /// <summary>内置的 Tailscale 版本号；不可用时为 null。</summary>
    public static string? Version => s_version.Value;
}
