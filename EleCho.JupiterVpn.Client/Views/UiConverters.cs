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
        protocol => protocol == VpnProtocolType.WireGuard ? MaterialSymbolCodepoint.Bolt : MaterialSymbolCodepoint.Shield);

    /// <summary>协议图块的形状, 两种协议一眼能分开</summary>
    public static readonly IValueConverter ProtocolShape = new FuncValueConverter<VpnProtocolType, RoundedPolygon>(
        protocol => protocol == VpnProtocolType.WireGuard ? MaterialShapeCatalog.Sunny : MaterialShapeCatalog.Cookie6Sided);

    /// <summary>协议的显示名</summary>
    public static readonly IValueConverter ProtocolName = new FuncValueConverter<VpnProtocolType, string>(
        protocol => protocol == VpnProtocolType.WireGuard ? "WireGuard" : "SSLVPN");

    /// <summary>枚举选项的中文显示名</summary>
    public static readonly IValueConverter OptionName = new FuncValueConverter<object?, string>(value => value?.ToString() switch
    {
        "Private" => "专用网络",
        "Public" => "公用网络",
        "IcmpPing" => "ICMP Ping",
        var other => other ?? "",
    });

    /// <summary>两个值是同一个对象</summary>
    public static readonly IMultiValueConverter SameReference = new SameReferenceConverter();

    private sealed class SameReferenceConverter : IMultiValueConverter
    {
        public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
            => values.Count == 2 && values[0] is not null && ReferenceEquals(values[0], values[1]);
    }
}
