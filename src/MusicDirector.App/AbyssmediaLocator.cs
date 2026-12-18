namespace MusicDirector.App;

/// <summary>Abyssmedia BPM Counter is a separate program with its own installer and licence, so
/// it is not bundled. If it is installed in a usual place, use it without a Settings entry.</summary>
public static class AbyssmediaLocator
{
    private static readonly string[] Candidates =
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Abyssmedia", "BPM Counter", "consolebpm.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Abyssmedia", "BPM Counter", "consolebpm.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Abyssmedia", "BPM Counter", "consolebpm.exe"),
    };

    /// <summary>The configured path if it exists, else the first known install location, else null.</summary>
    public static string? Find(string? configured)
    {
        var c = (configured ?? "").Trim();
        if (c.Length > 0 && File.Exists(c)) return c;
        return Candidates.FirstOrDefault(File.Exists);
    }
}
