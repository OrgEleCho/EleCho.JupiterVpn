using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Data.Converters;
using EleCho.JupiterVpn.Client.Models;
using MaterialShapes;
using MaterialSymbols;

namespace EleCho.JupiterVpn.Client.Views;

/// <summary>界面用的转换器</summary>
public static class UiConverters
{
    /// <summary>协议的图标</summary>
    public static readonly IValueConverter ProtocolSymbol = new FuncValueConverter<VpnProtocolType, MaterialSymbolCodepoint>(
        protocol => protocol switch
        {
            VpnProtocolType.WireGuard => MaterialSymbolCodepoint.Bolt,
            VpnProtocolType.Tailscale => MaterialSymbolCodepoint.DeviceHub,
            _ => MaterialSymbolCodepoint.Shield,
        });

    /// <summary>协议图块的形状, 几种协议一眼能分开</summary>
    public static readonly IValueConverter ProtocolShape = new FuncValueConverter<VpnProtocolType, RoundedPolygon>(
        protocol => protocol switch
        {
            VpnProtocolType.WireGuard => MaterialShapeCatalog.Sunny,
            VpnProtocolType.Tailscale => MaterialShapeCatalog.Clover4Leaf,
            _ => MaterialShapeCatalog.Cookie6Sided,
        });

    /// <summary>协议的显示名</summary>
    public static readonly IValueConverter ProtocolName = new FuncValueConverter<VpnProtocolType, string>(
        protocol => protocol switch
        {
            VpnProtocolType.WireGuard => "WireGuard",
            VpnProtocolType.Tailscale => "Tailscale",
            _ => "SSLVPN",
        });

    /// <summary>枚举选项的中文显示名</summary>
    public static readonly IValueConverter OptionName = new FuncValueConverter<object?, string>(value => value?.ToString() switch
    {
        "Private" => "专用网络",
        "Public" => "公用网络",
        "IcmpPing" => "ICMP Ping",
        var other => other ?? "",
    });

    /// <summary>空字符串转成 null：ToolTip.Tip 绑定到空字符串时，Avalonia 仍会弹出一个空的悬浮框</summary>
    public static readonly IValueConverter EmptyToNull = new FuncValueConverter<string?, string?>(
        text => string.IsNullOrEmpty(text) ? null : text);

    /// <summary>两个值是同一个对象</summary>
    public static readonly IMultiValueConverter SameReference = new SameReferenceConverter();

    private sealed class SameReferenceConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count == 2 && values[0] is not null && ReferenceEquals(values[0], values[1]);
    }
}
