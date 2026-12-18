using System.Text;
using System.Text.RegularExpressions;

namespace MusicDirector.Core.Export;

/// <summary>Where export files may be written, and how (atomically). Port of the path checks in
/// the web app's export_engines.py, adapted to a desktop install (the application folder and
/// the database file are protected; system folders are refused).</summary>
public static class ExportPaths
{
    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase) { ".secret_key", ".jwt_secret", ".bootstrap_admin_password", ".env" };
    private static readonly string[] DbSuffixes = { ".db", ".db-wal", ".db-shm", ".db-journal", ".sqlite", ".sqlite3" };
    private static readonly HashSet<string> WinForbidden = new(StringComparer.OrdinalIgnoreCase) { "windows", "program files", "program files (x86)", "programdata" };
    private static readonly HashSet<string> AnyForbidden = new(StringComparer.OrdinalIgnoreCase) { ".ssh", ".git", ".gnupg" };

    public static string AppRoot { get; set; } = AppContext.BaseDirectory;

    private static bool Inside(string child, string parent)
    {
        var c = Path.TrimEndingDirectorySeparator(child);
        var p = Path.TrimEndingDirectorySeparator(parent);
        return string.Equals(c, p, StringComparison.OrdinalIgnoreCase)
               || c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Why an export output path is not allowed, or null if it is acceptable.</summary>
    public static string? ExportPathProblem(string? path, string? dbPath)
    {
        var p = (path ?? "").Trim();
        if (p.Length == 0) return null;
        if (p.Contains('\0')) return "Export path contains an invalid character.";
        if (p.Replace('/', '\\').StartsWith(@"\\?\") || p.Replace('/', '\\').StartsWith(@"\\.\"))
            return "Device-namespace paths (\\\\?\\ or \\\\.\\) are not allowed.";
        string resolved;
        try { resolved = Path.GetFullPath(p); }
        catch (Exception) { return "Export path could not be resolved."; }
        if (Inside(resolved, Path.GetFullPath(AppRoot))) return "Export path must be outside the application directory.";
        if (!string.IsNullOrEmpty(dbPath))
        {
            var db = Path.GetFullPath(dbPath);
            if (string.Equals(resolved, db, StringComparison.OrdinalIgnoreCase)
                || (Path.GetFileName(resolved).StartsWith(Path.GetFileName(db), StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetDirectoryName(resolved), Path.GetDirectoryName(db), StringComparison.OrdinalIgnoreCase)))
                return "Export path must not point at the database.";
        }
        var name = Path.GetFileName(resolved);
        if (SecretNames.Contains(name) || DbSuffixes.Any(s => name.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            return "Export path must not point at a database or secret file.";
        var parts = resolved.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(x => AnyForbidden.Contains(x))) return "Export path is in a protected directory.";
        if (parts.Skip(1).Any(x => x.StartsWith('.') && x is not ("." or ".."))) return "Export path must not use hidden (dot) files or folders.";
        if (OperatingSystem.IsWindows())
        {
            if (parts.Any(x => WinForbidden.Contains(x))) return "Export path is in a system directory.";
        }
        else if (parts.Length > 0 && new[] { "etc", "bin", "sbin", "usr", "lib", "lib64", "boot", "proc", "sys", "dev", "root" }.Contains(parts[0]))
            return "Export path is in a system directory.";
        return null;
    }

    public static bool LooksLikeDirectory(string outputPath) =>
        Directory.Exists(outputPath) || outputPath.EndsWith('\\') || outputPath.EndsWith('/');

    /// <summary>The file to write for a configured output path (a directory or a file).</summary>
    public static string ResolveExportTarget(string outputPath, string fileName, string? dbPath)
    {
        var problem = ExportPathProblem(outputPath, dbPath);
        if (problem is not null) throw new ExportException(problem);
        if (LooksLikeDirectory(outputPath))
        {
            var baseDir = Path.GetFullPath(outputPath);
            var target = Path.GetFullPath(Path.Combine(baseDir, fileName));
            if (!Inside(target, baseDir) || string.Equals(Path.TrimEndingDirectorySeparator(target), Path.TrimEndingDirectorySeparator(baseDir), StringComparison.OrdinalIgnoreCase))
                throw new ExportException("Export file name would escape the output directory.");
            return target;
        }
        return Path.GetFullPath(outputPath);
    }

    private static readonly HashSet<string> WindowsReserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string FolderNameForStation(string? shortCode)
    {
        var name = Regex.Replace((shortCode ?? "").ToUpperInvariant(), "[^A-Z0-9_-]", "_");
        return WindowsReserved.Contains(name) ? name + "_" : name;
    }

    /// <summary>Write so readers never see a half-written log: temp file in the same folder, flush,
    /// then replace. Falls back to writing in place when the reader holds the old file open.</summary>
    public static void AtomicWriteText(string fullPath, string content, Encoding encoding)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(fullPath)) ?? ".";
        Directory.CreateDirectory(dir);
        var data = encoding.GetBytes(content);
        var tmp = Path.Combine(dir, $".mdexport-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
            }
            try
            {
                File.Move(tmp, fullPath, overwrite: true);
            }
            catch (IOException)
            {
                using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
                File.Delete(tmp);
            }
            catch (UnauthorizedAccessException)
            {
                using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
                File.Delete(tmp);
            }
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }
}
