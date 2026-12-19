using Avalonia;
using Avalonia.Styling;

namespace MusicDirector.App;

/// <summary>Light, dark, or follow the system (what a browser does by default).</summary>
public static class ThemeService
{
    public static readonly (string Key, string Label)[] Choices = { ("system", "Same as Windows"), ("light", "Light"), ("dark", "Dark") };

    public static ThemeVariant VariantOf(string? key) => key switch { "light" => ThemeVariant.Light, "dark" => ThemeVariant.Dark, _ => ThemeVariant.Default };

    public static void Apply(string? key)
    {
        if (Application.Current is { } app) app.RequestedThemeVariant = VariantOf(key);
    }
}
