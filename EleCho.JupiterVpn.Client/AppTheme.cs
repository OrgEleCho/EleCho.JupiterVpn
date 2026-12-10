using Avalonia;
using Avalonia.Media;
using MaterialSymbols.Avalonia;
using MaterialTypography.Roboto;

namespace EleCho.JupiterVpn.Client;

internal static class AppTheme
{
    /// <summary>
    /// Material 主题的字体是 Roboto, 它没有中文字形. 固定回退字体, 否则每段文字都要逐字向系统查询字体,
    /// 而且在 Medium 字重下中文会拿到更粗的字体
    /// </summary>
    private static readonly FontManagerOptions FontFallbacks = new()
    {
        FontFallbacks =
        [
            new FontFallback { FontFamily = new FontFamily("Microsoft YaHei UI") },
            new FontFallback { FontFamily = new FontFamily("PingFang SC") },
            new FontFallback { FontFamily = new FontFamily("Noto Sans SC") },
            new FontFallback { FontFamily = new FontFamily("Noto Sans CJK SC") },
            new FontFallback { FontFamily = new FontFamily("Segoe UI Emoji") },
        ],
    };

    public static AppBuilder UseClientTheme(this AppBuilder builder) => builder
        .WithRobotoFont()
        .UseRoundedSymbols()
        .With(FontFallbacks);
}
