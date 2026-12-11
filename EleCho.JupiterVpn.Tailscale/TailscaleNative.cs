using System.Runtime.InteropServices;

namespace EleCho.JupiterVpn.Tailscale;

/// <summary>原生库 jupiter_tailscale（native/ 下的 Go 代码编译而成）的导出函数，签名见 native/exports.go。</summary>
internal static unsafe partial class TailscaleNative
{
    /// <summary>Windows 上是 jupiter_tailscale.dll，Linux / Android 上是 libjupiter_tailscale.so，macOS 上是 libjupiter_tailscale.dylib。</summary>
    public const string LibraryName = "jupiter_tailscale";

    public const int EventLog = 1;
    public const int EventNotify = 2;

    [LibraryImport(LibraryName)]
    public static partial nint JtsVersion();

    [LibraryImport(LibraryName)]
    public static partial void JtsFree(nint p);

    /// <summary>成功返回 0，失败返回错误信息（需要 <see cref="TakeString"/>）。</summary>
    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint JtsStart(string optionsJson, delegate* unmanaged[Cdecl]<nint, int, byte*, int, void> callback, nint context);

    [LibraryImport(LibraryName)]
    public static partial nint JtsStop();

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint JtsUp(string optionsJson);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint JtsLocalApi(string method, string path, byte* body, int bodyLength, out int status, out int responseLength);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int JtsFirewallChild(string guid);

    /// <summary>读取原生库返回的 UTF-8 字符串并释放它。</summary>
    public static string? TakeString(nint p)
    {
        if (p == 0) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { JtsFree(p); }
    }

    /// <summary>原生函数返回非空错误信息时抛出 <see cref="TailscaleException"/>。</summary>
    public static void ThrowIfError(nint error)
    {
        var message = TakeString(error);
        if (message is not null)
            throw new TailscaleException(message);
    }
}
