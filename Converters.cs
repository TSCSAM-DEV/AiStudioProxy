using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace AiStudioProxy.Converters;

public sealed class BoolToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var truthy = value switch
        {
            bool b => b,
            null => false,
            string s => s.Length > 0,
            _ => false
        };

        var key = parameter as string;
        if (truthy) return Palette.For(key) ?? Palette.Success;
        return Palette.Idle;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class KeyToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Palette.For(value as string) ?? Palette.Idle;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class StatusToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var code = value switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => 0
        };

        return code switch
        {
            0 => Palette.Idle,
            >= 200 and < 300 => Palette.Success,
            401 or 403 or 429 => Palette.Warning,
            >= 500 => Palette.Danger,
            _ => Palette.Danger
        };
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b ? !b : true;
}

internal static class Palette
{
    public static readonly IBrush Success = new SolidColorBrush(Color.Parse("#48C78E"));
    public static readonly IBrush Warning = new SolidColorBrush(Color.Parse("#F2B01E"));
    public static readonly IBrush Danger = new SolidColorBrush(Color.Parse("#F05C5C"));
    public static readonly IBrush Idle = new SolidColorBrush(Color.Parse("#8A8A93"));
    public static readonly IBrush Accent = new SolidColorBrush(Color.Parse("#4CC2FF"));

    public static IBrush? For(string? key) => key?.ToLowerInvariant() switch
    {
        "success" or "healthy" or "serving" or "running" => Success,
        "warning" or "low" or "coolingdown" or "cooldown" => Warning,
        "danger" or "error" or "critical" or "failed" => Danger,
        "accent" or "info" => Accent,
        null or "" or "idle" or "disabled" or "never" => Idle,
        _ => null
    };
}
