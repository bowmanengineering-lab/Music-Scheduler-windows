using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MusicDirector.App.Converters;

/// <summary>"#rrggbb" (or "#rrggbbaa") text to a brush; bad values give grey.</summary>
public sealed class HexBrushConverter : IValueConverter
{
    public static SolidColorBrush Brush(string? hex, double opacity = 1)
    {
        try
        {
            var c = Color.Parse(string.IsNullOrWhiteSpace(hex) ? "#888888" : hex!);
            if (opacity < 1) c = new Color((byte)(c.A * opacity), c.R, c.G, c.B);
            return new SolidColorBrush(c);
        }
        catch { return new SolidColorBrush(Color.Parse("#888888")); }
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double opacity = parameter is string p && double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var o) ? o : 1;
        return Brush(value as string, opacity);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Milliseconds to m:ss (empty for 0 unless parameter says "zero").</summary>
public sealed class MsConverter : IValueConverter
{
    public static string Fmt(int? ms, bool zeroAsText = false, bool nullAsDash = false)
    {
        if (ms is null) return nullAsDash ? "—" : "";
        if (ms == 0 && !zeroAsText) return "";
        var s = ms.Value / 1000;
        return $"{s / 60}:{s % 60:00}";
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        int? ms = value switch { int i => i, long l => (int)l, null => null, _ => null };
        var p = parameter as string ?? "";
        if (p == "dash") return ms is null or 0 ? "—" : Fmt(ms);
        if (p == "intro") return ms is null ? "—" : Fmt(ms, zeroAsText: true);
        return Fmt(ms);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class BoolToTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var parts = (parameter as string ?? "✓|—").Split('|');
        return value is true ? parts[0] : parts.Length > 1 ? parts[1] : "";
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Two-way "#rrggbb" text ⇄ Avalonia Color for the ColorPicker control. Always writes
/// back opaque "#rrggbb" lower-case, the form the web app stores.</summary>
public sealed class HexColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        try { return Color.Parse(string.IsNullOrWhiteSpace(value as string) ? "#888888" : (string)value!); }
        catch { return Color.Parse("#888888"); }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Color c ? $"#{c.R:x2}{c.G:x2}{c.B:x2}" : value?.ToString();
}

public static class BoolConverters
{
    public static readonly IValueConverter Bold = new FuncValueConverter<bool, FontWeight>(b => b ? FontWeight.Bold : FontWeight.Normal);
    public static readonly IValueConverter PlayStop = new FuncValueConverter<bool, string>(b => b ? "■" : "▶");
}

public static class Fmt
{
    public static string Ms(int? ms) => MsConverter.Fmt(ms);
    public static string MsDash(int? ms) => ms is null or 0 ? "—" : MsConverter.Fmt(ms);
    public static string Intro(int? ms) => ms is null ? "—" : MsConverter.Fmt(ms, zeroAsText: true);
    public static string MmSs(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";

    /// <summary>"ss", "m:ss" or "h:mm:ss" (decimals allowed) to ms; null for blank; throws FormatException otherwise.</summary>
    public static int? ParseTimeMs(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        if (!System.Text.RegularExpressions.Regex.IsMatch(t, @"^\d+(\.\d+)?(:\d{1,2}(\.\d+)?){0,2}$")) throw new FormatException("Times must look like 45, 3:45 or 1:02:03.");
        double total = 0;
        foreach (var part in t.Split(':')) total = total * 60 + double.Parse(part, CultureInfo.InvariantCulture);
        return (int)Math.Round(total * 1000);
    }
}
