using System.Collections.Concurrent;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

public sealed record WatchAnalysisResult(string Summary, bool RetryLater = false);

/// <summary>Analyses one freshly imported song according to its category's watch options, filling only what is missing.</summary>
public interface IWatchAnalyzer
{
    Task<WatchAnalysisResult> AnalyzeAsync(Tenant t, Song song, string path, WatchOptions options, CancellationToken ct);
}

public sealed record WatchScanSummary(int Folders, int Imported, int Skipped, int Problems, int Analysed, bool AlreadyRunning = false);

/// <summary>
/// Watched folders: a category can name a folder, and new audio files that appear in it are imported into that category with the
/// chunk / tag data they carry; what is still missing is determined as the category's options say (the same analyses as AI Tools) and saved.
/// A song imported with analysis switched on stays inactive, out of the scheduler, until the analysis is done, then becomes active when its
/// category is. Nothing is ever deleted here.
///
/// A scan (called at start-up, when the folder changes and on a timer) looks at each enabled category's folder, skips files that are already
/// songs, files that are still being copied (too new, still growing or locked), and files already judged unusable until they change.
/// </summary>
public sealed class FolderWatchService
{
    private const int MaxPendingTries = 30;
    private readonly Db _db;
    private readonly ImportService _import;
    private readonly SettingsService _settings;
    private readonly IWatchAnalyzer? _analyzer;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly ConcurrentDictionary<string, (long Size, long Ticks)> _handled = new();   // failed or skipped files: not looked at again until they change
    private readonly Dictionary<string, (long Size, long Ticks)> _observed = new();            // files still arriving: what they looked like last time
    private readonly Dictionary<string, DateTime> _noted = new();                              // repeated events (a missing folder) are logged once an hour

    /// <summary>A file must be at least this old (since it was last written) before it is read. Tests set it to zero.</summary>
    public TimeSpan StableAfter { get; set; } = TimeSpan.FromSeconds(10);

    public FolderWatchService(Db db, ImportService import, SettingsService settings, IWatchAnalyzer? analyzer)
    { _db = db; _import = import; _settings = settings; _analyzer = analyzer; }

    public bool Running => _one.CurrentCount == 0;

    private string ResolveFolder(string folder)
    {
        folder = (folder ?? "").Trim();
        if (folder.Length == 0 || Path.IsPathRooted(folder)) return folder;
        var music = _settings.MusicFolder;
        return music.Length > 0 ? Path.Combine(music, folder) : folder;
    }

    public async Task<WatchScanSummary> ScanAsync(Tenant t, FilenamePattern pattern = FilenamePattern.ArtistTitle, CancellationToken ct = default)
    {
        if (!await _one.WaitAsync(0, ct)) return new(0, 0, 0, 0, 0, AlreadyRunning: true);
        int folders = 0, imported = 0, skipped = 0, problems = 0, analysed = 0;
        try
        {
            List<Category> cats; HashSet<string> known; var seen = new Dictionary<string, (long Size, long Ticks)>();
            using (var c = _db.Open())
            {
                cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND watch_enabled = 1 AND trim(coalesce(watch_folder, '')) != ''", new { g = t.GroupId });
                known = Db.Rows(c, "SELECT file_path FROM songs WHERE group_id = @g AND file_path != ''", new { g = t.GroupId })
                    .Select(r => AudioPaths.NormalizePathKey(r[0]?.ToString() ?? "")).ToHashSet();
                // what each imported file looked like when it was imported: an untouched file whose song was deleted is not pulled back in,
                // but the same file put in the folder again (new copy, new time) is
                foreach (var r in Db.Rows(c, "SELECT path_key, size, ticks FROM watch_seen WHERE group_id = @g", new { g = t.GroupId }))
                    seen[r[0]?.ToString() ?? ""] = (Convert.ToInt64(r[1]), Convert.ToInt64(r[2]));
            }
            foreach (var cat in cats)
            {
                ct.ThrowIfCancellationRequested();
                var opts = WatchOptions.Parse(cat.WatchOptionsJson);
                var folder = ResolveFolder(cat.WatchFolder);
                if (!Directory.Exists(folder)) { NoteOnce(t, cat, "folder-missing", folder, $"The watched folder is not available: {folder}"); continue; }
                folders++;
                List<string> files;
                try { files = Directory.EnumerateFiles(folder, "*.*", new EnumerationOptions { RecurseSubdirectories = cat.WatchSubfolders, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System }).Where(AudioFormats.IsSupported).ToList(); }
                catch (Exception e) { NoteOnce(t, cat, "problem", folder, "The watched folder could not be read: " + e.Message); continue; }
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    var key = AudioPaths.NormalizePathKey(f);
                    if (known.Contains(key)) continue;
                    FileInfo fi;
                    try { fi = new FileInfo(f); if (!fi.Exists || fi.Attributes.HasFlag(FileAttributes.Hidden)) continue; } catch { continue; }
                    // a file copied in keeps its old modified time, so "when did it last change" is the later of that and the time it appeared in the folder
                    var activity = Math.Max(fi.CreationTimeUtc.Ticks, fi.LastWriteTimeUtc.Ticks);
                    var sig = (fi.Length, activity);
                    if (_handled.TryGetValue(key, out var h) && h == sig) continue;
                    if (seen.TryGetValue(key, out var sn) && sn == sig) continue;   // imported before, song since deleted, file untouched
                    if (cat.WatchSince is { } since && activity < DateTime.SpecifyKind(since, DateTimeKind.Utc).Ticks) continue;   // was there before the watch started
                    if (!IsSettled(key, f, sig)) continue;

                    try
                    {
                        var row = _import.Scan(f, pattern);
                        row.CategoryId = cat.Id; row.HoldInactive = opts.AnyAnalysis;
                        if (!cat.IsMusic) row.ParseErrors.RemoveAll(e => e == ImportService.NoArtistNote);   // spots, IDs and sweepers rarely carry an artist
                        if (row.HasError) { Log(t, cat, "problem", f, "Not imported: " + string.Join(" ", row.ParseErrors)); _handled[key] = sig; problems++; continue; }
                        var res = _import.Confirm(t, new[] { row }).Single();
                        if (res.SongId is null)
                        {
                            var already = (res.Error ?? "").StartsWith("Already in the library", StringComparison.OrdinalIgnoreCase);
                            Log(t, cat, already ? "skipped" : "problem", f, "Not imported: " + res.Error);
                            _handled[key] = sig; if (already) skipped++; else problems++;
                            continue;
                        }
                        known.Add(key); imported++;
                        using (var cs = _db.Open()) Db.Execute(cs, "INSERT OR REPLACE INTO watch_seen (group_id, path_key, size, ticks) VALUES (@g, @k, @s, @t)", new { g = t.GroupId, k = key, s = sig.Item1, t = sig.Item2 });
                        using (var c = _db.Open())
                        {
                            // "enabled for scheduling" is the category's own switch
                            if (!opts.AnyAnalysis && !cat.IsActive) Db.Execute(c, "UPDATE songs SET is_active = 0 WHERE id = @id", new { id = res.SongId });
                            if (opts.AnyAnalysis) Db.Insert(c, new WatchPending { GroupId = t.GroupId, CategoryId = cat.Id, SongId = res.SongId });
                        }
                        Log(t, cat, "imported", f, string.IsNullOrWhiteSpace(row.ArtistName) ? row.Title : $"{row.Title} — {row.ArtistName}");
                        }
                    catch (Exception e) { Log(t, cat, "problem", f, "Not imported: " + e.Message); problems++; }
                }
            }
            analysed = await RunPendingAsync(t, ct);
            TrimLog(t);
        }
        finally { _one.Release(); }
        return new(folders, imported, skipped, problems, analysed);
    }

    /// <summary>Has the file stopped arriving? Old enough (the time in <paramref name="sig"/> is the later of created and last written), the same size and time as at the previous look (unless it is long settled), and not
    /// held open by whatever is copying it.</summary>
    private bool IsSettled(string key, string path, (long Size, long Ticks) sig)
    {
        var age = DateTime.UtcNow - new DateTime(sig.Ticks, DateTimeKind.Utc);
        if (age < StableAfter) { _observed[key] = sig; return false; }
        if (StableAfter > TimeSpan.Zero && age < StableAfter * 6 && (!_observed.TryGetValue(key, out var seen) || seen != sig)) { _observed[key] = sig; return false; }
        try { using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        _observed.Remove(key);
        return true;
    }

    private async Task<int> RunPendingAsync(Tenant t, CancellationToken ct)
    {
        List<WatchPending> pending;
        using (var c = _db.Open()) pending = Db.Query<WatchPending>(c, "SELECT * FROM watch_pending WHERE group_id = @g ORDER BY added_at", new { g = t.GroupId });
        if (pending.Count == 0) return 0;
        var lib = new LibraryService(_db);
        int done = 0;
        foreach (var p in pending)
        {
            ct.ThrowIfCancellationRequested();
            Category? cat; Song? song;
            using (var c = _db.Open()) cat = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE id = @id", new { id = p.CategoryId });
            song = lib.GetSong(t, p.SongId);
            if (cat is null || song is null) { DeletePending(p); continue; }
            var path = AudioPaths.ResolveAudioFile(song.FilePath, _settings.MusicFolder);
            if (path is null) { Log(t, cat, "problem", song.FilePath, $"\"{song.Title}\" was imported but its file is no longer there, so it was not analysed and stays inactive."); DeletePending(p); continue; }
            WatchAnalysisResult res;
            try { res = _analyzer is null ? new("no analysis available") : await _analyzer.AnalyzeAsync(t, song, path, WatchOptions.Parse(cat.WatchOptionsJson), ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { res = new("the analysis failed: " + e.Message, RetryLater: true); }
            if (res.RetryLater)
            {
                if (p.Tries + 1 < MaxPendingTries) { using var c = _db.Open(); Db.Execute(c, "UPDATE watch_pending SET tries = tries + 1 WHERE id = @id", new { id = p.Id }); continue; }
                DeletePending(p);
                Log(t, cat, "problem", song.FilePath, $"\"{song.Title}\" could not be analysed ({res.Summary}) and stays inactive. Run AI Tools on it, then activate it.");
                continue;
            }
            using (var c = _db.Open()) Db.Execute(c, "UPDATE songs SET is_active = @a WHERE id = @id", new { a = cat.IsActive ? 1 : 0, id = song.Id });
            DeletePending(p);
            Log(t, cat, "analysed", song.FilePath, $"\"{song.Title}\": {res.Summary}{(cat.IsActive ? "" : " (the category is not enabled for scheduling, so the song stays inactive)")}");
            done++;
        }
        return done;
    }

    private void DeletePending(WatchPending p) { using var c = _db.Open(); Db.Execute(c, "DELETE FROM watch_pending WHERE id = @id", new { id = p.Id }); }

    /// <summary>Forget which files were imported before, so files whose songs were deleted from the library are imported again on the next look.</summary>
    public void ForgetImported(Tenant t) { using var c = _db.Open(); Db.Execute(c, "DELETE FROM watch_seen WHERE group_id = @g", new { g = t.GroupId }); _handled.Clear(); }

    /// <summary>Songs waiting for their analysis (for the activity page).</summary>
    public int PendingCount(Tenant t) { using var c = _db.Open(); return (int)Db.ScalarLong(c, "SELECT COUNT(*) FROM watch_pending WHERE group_id = @g", new { g = t.GroupId }); }

    // ── activity log ─────────────────────────────────────────────────────────

    private void NoteOnce(Tenant t, Category cat, string kind, string path, string message)
    {
        var k = cat.Id + "|" + kind;
        if (_noted.TryGetValue(k, out var at) && DateTime.UtcNow - at < TimeSpan.FromHours(1)) return;
        _noted[k] = DateTime.UtcNow;
        Log(t, cat, kind, path, message);
    }

    public void Log(Tenant t, Category? cat, string kind, string path, string message)
    {
        try { using var c = _db.Open(); Db.Insert(c, new WatchEvent { GroupId = t.GroupId, CategoryId = cat?.Id, Kind = kind, Path = path ?? "", Message = message }); }
        catch { /* the log must never stop a scan */ }
    }

    public List<WatchEvent> RecentEvents(Tenant t, int count = 200)
    {
        using var c = _db.Open();
        return Db.Query<WatchEvent>(c, "SELECT * FROM watch_events WHERE group_id = @g ORDER BY at DESC LIMIT @n", new { g = t.GroupId, n = count });
    }

    private void TrimLog(Tenant t)
    {
        try { using var c = _db.Open(); Db.Execute(c, "DELETE FROM watch_events WHERE group_id = @g AND kind != 'imported' AND id NOT IN (SELECT id FROM watch_events WHERE group_id = @g AND kind != 'imported' ORDER BY at DESC LIMIT 2000)", new { g = t.GroupId }); }
        catch { }
    }
}
