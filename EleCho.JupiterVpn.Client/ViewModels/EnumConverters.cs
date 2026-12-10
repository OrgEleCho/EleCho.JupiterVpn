// EleCho.JupiterVpn.Client - 枚举转换器

using System;
using System.Globalization;
using Avalonia.Data.Converters;
using EleCho.JupiterVpn.Client.Models;

namespace EleCho.JupiterVpn.Client.ViewModels;

public static class EnumConverters
{
    public static readonly IValueConverter ProtocolEquals = new ProtocolEqualsConverter();
    public static readonly IValueConverter IntGreaterThanZero = new FuncValueConverter<int, bool>(v => v > 0);
}

public class ProtocolEqualsConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is VpnProtocolType current && parameter is VpnProtocolType target)
            return current == target;
        return false;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is VpnProtocolType target)
            return target;
        return Avalonia.Data.BindingOperations.DoNothing;
    }
}
