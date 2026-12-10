using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Avalonia.Styling;
using Material3Expressive.Foundation.Tokens;
using static Material3Expressive.Tokens.MaterialTokens;

namespace EleCho.JupiterVpn.Client.Services.Theme;

/// <summary>
/// 本程序对 M3 组件 Token 的调整, 放在 MaterialResource 里紧凑密度之后.
/// 导航轨: 标签都很短, 标准的 80 显得空, 收窄到 76
/// </summary>
public sealed class AppTokenSource : ITokenSource
{
    private static readonly FrozenDictionary<MaterialTokenKey, object> Values = new Dictionary<MaterialTokenKey, object>
    {
        [Comp.NavigationRail.NarrowContainerWidth] = 76d,
    }.ToFrozenDictionary();

    public bool TryGetToken(MaterialTokenKey key, ThemeVariant? theme, out object value) => Values.TryGetValue(key, out value!);

    public event EventHandler? Changed { add { } remove { } }
}

/// <summary>
/// 库的输入框按 min(最小宽度 Token, 可用宽度) 量辅助文字, 默认 280; 拉伸到更宽的输入框里时较长的辅助文字
/// 会按 280 折行. 对话框里把这个 Token 调大, 辅助文字就按实际宽度换行. 只影响测量辅助文字和标签用的宽度
/// </summary>
public sealed class FullWidthTextFieldTokenSource : ITokenSource
{
    public bool TryGetToken(MaterialTokenKey key, ThemeVariant? theme, out object value)
    {
        if (ReferenceEquals(key, Comp.TextField.MinimumWidth))
        {
            value = 100_000d;
            return true;
        }

        value = null!;
        return false;
    }

    public event EventHandler? Changed { add { } remove { } }
}
