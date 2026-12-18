namespace MusicDirector.Core.Scanner;

/// <summary>Helpers for song file paths. Stored paths may be Windows or POSIX and may name a
/// folder this machine cannot see; the music folder is the fallback.</summary>
public static class AudioPaths
{
    public static string Basename(string? filePath)
    {
        var p = (filePath ?? "").Trim();
        var i = Math.Max(p.LastIndexOf('\\'), p.LastIndexOf('/'));
        return i >= 0 ? p[(i + 1)..] : p;
    }

    /// <summary>Comparison key for duplicate detection: trimmed, forward slashes, ASCII lower case
    /// (only ASCII is folded, to match SQLite's lower()).</summary>
    public static string NormalizePathKey(string? filePath)
    {
        var s = (filePath ?? "").Trim().Replace('\\', '/');
        var chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++) if (chars[i] >= 'A' && chars[i] <= 'Z') chars[i] = (char)(chars[i] + 32);
        return new string(chars);
    }

    /// <summary>The existing file for a stored path: the path itself, else music folder + basename.</summary>
    public static string? ResolveAudioFile(string? filePath, string? musicFolder)
    {
        var p = (filePath ?? "").Trim();
        if (p.Length == 0) return null;
        try { if (File.Exists(p)) return p; } catch { }
        var folder = (musicFolder ?? "").Trim();
        var b = Basename(p);
        if (folder.Length > 0 && b.Length > 0 && b is not ("." or ".."))
        {
            var candidate = Path.Combine(folder, b);
            try { if (File.Exists(candidate)) return candidate; } catch { }
        }
        return null;
    }

    public static bool IsUnder(string path, string root)
    {
        try
        {
            var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var r = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            return string.Equals(p, r, StringComparison.OrdinalIgnoreCase)
                   || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                   || p.StartsWith(r + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>True when filePath is inside folder (separator-boundary match, either slash style).</summary>
    public static bool IsUnderFolder(string? filePath, string? folder)
    {
        var f = NormalizePathKey(filePath);
        var d = NormalizePathKey(folder).TrimEnd('/');
        if (f.Length == 0 || d.Length == 0) return false;
        return f.StartsWith(d + "/", StringComparison.Ordinal);
    }

    /// <summary>Replace the folder prefix, keeping the file's own separator style.</summary>
    public static string? RelocatePath(string filePath, string oldFolder, string newFolder)
    {
        if (!IsUnderFolder(filePath, oldFolder)) return null;
        var oldLen = oldFolder.Trim().TrimEnd('\\', '/').Length;
        var rest = filePath.Trim()[oldLen..].TrimStart('\\', '/');
        var sep = newFolder.Contains('/') && !newFolder.Contains('\\') ? "/" : "\\";
        return newFolder.Trim().TrimEnd('\\', '/') + sep + rest;
    }
}
