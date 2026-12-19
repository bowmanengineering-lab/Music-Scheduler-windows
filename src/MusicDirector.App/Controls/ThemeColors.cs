using Avalonia.Controls;
using Avalonia.Media;

namespace MusicDirector.App.Controls;

/// <summary>Custom-drawn controls read their colours from the active theme's resources.</summary>
internal static class ThemeColors
{
    public static Color Get(Control c, string key, string fallback)
    {
        if (c.TryFindResource(key, c.ActualThemeVariant, out var v) && v is ISolidColorBrush b) return b.Color;
        return Color.Parse(fallback);
    }
    public static SolidColorBrush Brush(Control c, string key, string fallback, double opacity = 1) => new(Get(c, key, fallback), opacity);
}

internal static class ThemeWatch
{
    /// <summary>Repaint the control when the theme changes (it reads its colours at draw time).</summary>
    public static void Attach(Control c) => c.ActualThemeVariantChanged += (_, _) => c.InvalidateVisual();
}
