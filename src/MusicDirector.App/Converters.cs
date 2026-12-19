using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace MusicDirector.App.Converters;

/// <summary>"#rrggbb" (or "#rrggbbaa") text to a brush; bad values give grey.</summary>
public static class Ink
{
    /// <summary>A category's stored colour as it prints on paper: saturation eased and lightness
    /// capped so a neon green or pale yellow reads as an ink. Hue is kept, so colours stay recognisable.</summary>
    /// <summary>True while the app shows its dark theme (the actual variant, so "System" resolves).</summary>
    public static bool Dark => Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;

    // semantic colours as hex text for view models that hand colour strings to the views
    public static string Text => Dark ? "#ECE7DB" : "#1A1A18";
    public static string Muted => Dark ? "#A39D8F" : "#6B675E";
    public static string Rule => Dark ? "#3B3830" : "#CFC9BC";
    public static string Danger => Dark ? "#F26B4B" : "#D23A1E";
    public static string Warn => Dark ? "#DDA843" : "#B5841A";
    public static string Ok => Dark ? "#5DB884" : "#2E7D4F";
    public static string Blue => Dark ? "#78A4E0" : "#2D5C9A";

    public static Color ForPaper(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        double h = 0, s = 0;
        if (d > 1e-6)
        {
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            h = max == r ? ((g - b) / d + (g < b ? 6 : 0)) : max == g ? ((b - r) / d + 2) : ((r - g) / d + 4);
            h /= 6;
        }
        s = Math.Min(s * 0.62, 0.62);
        l = Dark ? Math.Clamp(l, 0.60, 0.70) : Math.Clamp(l * 0.82, 0.22, 0.42);
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s, pp = 2 * l - q;
        static double Hue(double p, double q, double t) { if (t < 0) t += 1; if (t > 1) t -= 1; return t < 1.0 / 6 ? p + (q - p) * 6 * t : t < 0.5 ? q : t < 2.0 / 3 ? p + (q - p) * (2.0 / 3 - t) * 6 : p; }
        return d <= 1e-6 ? Color.FromArgb(c.A, (byte)(l * 255), (byte)(l * 255), (byte)(l * 255))
            : Color.FromArgb(c.A, (byte)Math.Round(Hue(pp, q, h + 1.0 / 3) * 255), (byte)Math.Round(Hue(pp, q, h) * 255), (byte)Math.Round(Hue(pp, q, h - 1.0 / 3) * 255));
    }
    // the semantic colours above are already right for their theme: never re-toned like a category colour
    private static readonly HashSet<string> Chrome = new(StringComparer.OrdinalIgnoreCase)
        { "#ECE7DB", "#1A1A18", "#A39D8F", "#6B675E", "#3B3830", "#CFC9BC", "#F26B4B", "#D23A1E", "#DDA843", "#B5841A", "#5DB884", "#2E7D4F", "#78A4E0", "#2D5C9A" };

    public static Color Parse(string? hex, string fallback = "#888888")
    {
        if (hex is not null && Chrome.Contains(hex)) return Color.Parse(hex);
        try { return ForPaper(Color.Parse(string.IsNullOrWhiteSpace(hex) ? fallback : hex!)); } catch { return ForPaper(Color.Parse(fallback)); }
    }
}

public sealed class HexBrushConverter : IValueConverter
{
    public static SolidColorBrush Brush(string? hex, double opacity = 1)
    {
        try
        {
            var c = Ink.Parse(hex);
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

/// <summary>DateTimeOffset? (what the view models hold) to DateTime? (what CalendarDatePicker uses) and back.</summary>
public sealed class DayConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is DateTimeOffset d ? d.Date : null;
    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTime d ? new DateTimeOffset(DateTime.SpecifyKind(d.Date, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(d.Date)) : null;
}

/// <summary>A time of day typed as text: "9", "930", "9:30" or "23:59". Text that is not a time leaves the old value in place.</summary>
public sealed class TimeTextConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is TimeSpan t ? $"{t.Hours:00}:{t.Minutes:00}" : "";

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var s = (value as string ?? "").Trim();
        if (s.Length == 0) return Avalonia.Data.BindingOperations.DoNothing;
        int h, m = 0;
        var parts = s.Split(':');
        if (parts.Length == 2) { if (!int.TryParse(parts[0], out h) || !int.TryParse(parts[1], out m)) return Avalonia.Data.BindingOperations.DoNothing; }
        else if (!int.TryParse(s, out var n)) return Avalonia.Data.BindingOperations.DoNothing;
        else if (s.Length > 2) { h = n / 100; m = n % 100; }
        else h = n;
        return h is >= 0 and <= 23 && m is >= 0 and <= 59 ? new TimeSpan(h, m, 0) : Avalonia.Data.BindingOperations.DoNothing;
    }
}
