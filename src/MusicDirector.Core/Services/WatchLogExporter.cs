using System.Text;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

/// <summary>What the export holds: the CSV text (UTF-8 with a byte-order mark is added when it is saved), and how many songs and other events it lists.</summary>
public sealed record WatchExport(string Csv, int Imported, int Other);

/// <summary>
/// The folder watcher's record of imported songs as a CSV that Excel opens: when, category, file, song, whether the song is still in the library and whether it is active.
/// Optionally also the skipped and problem events. Read-only: nothing in the database or on disk is changed.
/// </summary>
public sealed class WatchLogExporter
{
    private readonly Db _db;
    public WatchLogExporter(Db db) => _db = db;

    public static string SuggestedFileName(Tenant t, DateTime now)
    {
        var raw = string.IsNullOrWhiteSpace(t.StationName) ? "group" : t.StationName;
        var safe = new string(raw.Select(ch => ch < 128 && (char.IsLetterOrDigit(ch)) ? ch : '-').ToArray());
        safe = string.Join("-", safe.Split('-', StringSplitOptions.RemoveEmptyEntries));
        return $"watcher-imports-{(safe.Length == 0 ? "station" : safe)}-{now:yyyy-MM-dd}.csv";
    }

    public WatchExport Build(Tenant t, string musicFolder, bool includeOther = false)
    {
        List<WatchEvent> events; Dictionary<string, Category> cats; List<Song> songs;
        using (var c = _db.Open())
        {
            events = Db.Query<WatchEvent>(c, "SELECT * FROM watch_events WHERE group_id = @g" + (includeOther ? "" : " AND kind = 'imported'") + " ORDER BY at ASC, id ASC", new { g = t.GroupId });
            cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(x => x.Id);
            songs = Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g", new { g = t.GroupId });
        }
        // the song a path belongs to: its stored path, case-insensitively, and also the music-folder-relative path the library resolves it to
        var byPath = new Dictionary<string, Song>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in songs)
        {
            var stored = (s.FilePath ?? "").Trim();
            if (stored.Length == 0) continue;
            byPath.TryAdd(AudioPaths.NormalizePathKey(stored), s);
            if (!Path.IsPathRooted(stored) && musicFolder.Length > 0) byPath.TryAdd(AudioPaths.NormalizePathKey(Path.Combine(musicFolder, stored)), s);
        }
        var sb = new StringBuilder();
        sb.Append(Row(includeOther
            ? new[] { "Time", "Kind", "Category", "File", "Song", "Still in library", "State", "Message" }
            : new[] { "Imported at", "Category", "File", "Song", "Still in library", "State" }));
        int imported = 0, other = 0;
        foreach (var e in events)
        {
            var isImport = e.Kind == "imported";
            if (isImport) imported++; else other++;
            var when = DateTime.SpecifyKind(e.At, e.At.Kind == DateTimeKind.Local ? DateTimeKind.Local : DateTimeKind.Utc).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            var cat = e.CategoryId is not null && cats.TryGetValue(e.CategoryId, out var cc) ? $"{cc.Name} ({cc.ShortCode})" : "";
            var key = (e.Path ?? "").Trim().Length > 0 ? AudioPaths.NormalizePathKey(e.Path!.Trim()) : "";
            byPath.TryGetValue(key, out var song);
            var still = song is null ? "no" : "yes";
            var state = song is null ? "" : song.IsActive ? "active" : "inactive";
            if (!isImport && song is null) still = "";   // only an imported song has a library question to answer
            var songText = isImport ? e.Message : "";
            sb.Append(Row(includeOther
                ? new[] { when, e.Kind, cat, e.Path ?? "", songText, still, state, isImport ? "" : e.Message }
                : new[] { when, cat, e.Path ?? "", songText, still, state }));
        }
        return new WatchExport(sb.ToString(), imported, other);
    }

    /// <summary>Write the CSV as UTF-8 with a byte-order mark (Excel then reads accents correctly).</summary>
    public static void Save(string path, string csv) => File.WriteAllText(path, csv, new UTF8Encoding(true));

    private static string Row(IEnumerable<string> cells) => string.Join(",", cells.Select(Cell)) + "\r\n";

    /// <summary>One CSV cell: quoted when it holds a comma, quote or line break; a cell a spreadsheet would read as a formula gets an apostrophe in front.</summary>
    public static string Cell(string? value)
    {
        var v = value ?? "";
        if (v.Length > 0 && (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r')) v = "'" + v;
        return v.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }
}
