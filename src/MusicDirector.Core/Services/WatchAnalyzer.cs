using MusicDirector.Core.Ai;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

/// <summary>The analyses a watched folder can run on a new song, each only for what the file's own data left empty: musical key, BPM, AI
/// title and artist clean-up, AI gender, intro time (speech detection) and end of message (audio level). Intro and EOM are saved to the WAV's
/// CART chunk as well, by the same rules as everywhere else (an existing value is never replaced); the rest live in the library.
/// A step that cannot run (no AI key, nothing found) is mentioned in the summary and never stops the others.</summary>
public sealed class WatchAnalyzer : IWatchAnalyzer
{
    private readonly Db _db;
    private readonly SettingsService _settings;
    private readonly AiApplyService _apply;
    private readonly IntroDetector? _intros;
    private readonly Func<double> _eomLevelDb;

    public WatchAnalyzer(Db db, SettingsService settings, AiApplyService apply, IntroDetector? intros, Func<double> eomLevelDb)
    { _db = db; _settings = settings; _apply = apply; _intros = intros; _eomLevelDb = eomLevelDb; }

    private void LogWatch(Tenant t, Song song, string path, string kind, string message)
    {
        try { using var c = _db.Open(); Db.Insert(c, new WatchEvent { GroupId = t.GroupId, CategoryId = song.CategoryId, Kind = kind, Path = path, Message = message }); }
        catch { /* the log must never stop an analysis */ }
    }

    public async Task<WatchAnalysisResult> AnalyzeAsync(Tenant t, Song song, string path, WatchOptions o, CancellationToken ct)
    {
        var done = new List<string>(); var notes = new List<string>(); bool retry = false;
        var lib = new LibraryService(_db);
        song = lib.GetSong(t, song.Id) ?? song;
        var folder = _settings.MusicFolder;
        // the user chose the watched folder, so writing the chunks of files in it is allowed even when it is not under the music folder
        try
        {
            using var cc = _db.Open();
            var cat = Db.QueryOne<Category>(cc, "SELECT * FROM categories WHERE id = @id", new { id = song.CategoryId });
            var wf = (cat?.WatchFolder ?? "").Trim();
            if (cat is { WatchEnabled: true } && wf.Length > 0 && Path.IsPathRooted(wf) && AudioPaths.IsUnder(path, wf)) folder = wf;
        }
        catch { }
        string? key = null; int? bpm = null; string? gender = null;

        if (o.Key)
        {
            if (!string.IsNullOrEmpty(song.Key)) { }
            else { key = await Task.Run(() => KeyDetector.Detect(path), ct); if (key is null) notes.Add("no key found"); else done.Add($"key {key}"); }
        }
        if (o.Bpm)
        {
            if (song.Bpm > 0) { }
            else { bpm = await Task.Run(() => BpmDetector.Detect(path), ct); if (bpm is null) notes.Add("no BPM found"); else done.Add($"BPM {bpm}"); }
        }

        var apiKey = (o.Gender || o.Titles) ? _settings.AnthropicApiKey() : "";
        if ((o.Gender || o.Titles) && apiKey.Length == 0) notes.Add("no AI key set (Settings), so gender and title clean-up were skipped");
        ClaudeService? claude = apiKey.Length > 0 ? new ClaudeService(apiKey) : null;

        if (o.Gender && claude is not null && string.IsNullOrEmpty(song.Gender))
        {
            try
            {
                var r = await claude.SuggestGenderAsync(new List<Song> { song }, null, ct);
                gender = r.Suggestions.FirstOrDefault()?.Gender;
                if (gender is null) notes.Add("gender: the AI could not tell"); else done.Add("gender " + gender);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { notes.Add("gender failed: " + e.Message); }
        }

        if (key is not null || bpm is not null || gender is not null)
        {
            try { _apply.Apply(t, new[] { new AiApplyService.Change(song.Id, null, bpm, key, gender) }); }
            catch (Exception e) { notes.Add("could not save key / BPM / gender: " + e.Message); }
        }

        if (o.Titles && claude is not null)
        {
            try
            {
                var s = (await claude.NormalizeTitleArtistAsync(new List<Song> { song }, null, ct)).Suggestions.FirstOrDefault();
                if (s is not null && (s.TitleChanged || s.ArtistChanged))
                {
                    var songChanges = s.TitleChanged ? new List<AiApplyService.SongChange> { new(song.Id, s.SuggestedTitle) } : new();
                    var artistChanges = new List<AiApplyService.ArtistChange>();
                    if (s.ArtistChanged && s.ArtistId.Length > 0)
                    {
                        // an artist rename changes every song of that artist: unattended, only for an artist this song alone has
                        long others; using (var c = _db.Open()) others = Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE artist_id = @a AND id != @s", new { a = s.ArtistId, s = song.Id });
                        var ac = new AiApplyService.ArtistChange(s.ArtistId, s.SuggestedArtist);
                        if (others == 0 && _apply.Preflight(t, new[] { ac }).Count == 0) artistChanges.Add(ac);
                        else notes.Add($"artist name left as it is (\"{s.SuggestedArtist}\" would also rename other songs or an existing artist)");
                    }
                    if (songChanges.Count > 0 || artistChanges.Count > 0)
                    {
                        var nr = _apply.ApplyNormalization(t, songChanges, artistChanges);
                        done.Add("title / artist tidied");
                        // the file's own chunks follow the library (the folder is the watched one: the user chose to let it be written)
                        if (nr.SongIdsToSync is { Count: > 0 } ids)
                        {
                            // unattended: never rewrite a pile of files quietly. A big change is left for the user to look at; a small one is written and logged.
                            const int Cap = 25;
                            if (ids.Count > Cap)
                            {
                                var msg = $"{ids.Count} files differ; use Utils > Preview file differences";
                                notes.Add(msg); LogWatch(t, song, path, "problem", msg);
                            }
                            else
                            {
                                var sr = new ChunkSyncService(_db).SyncSongs(t, ids, _settings.MusicFolder);   // the real music folder is the guard, not the watched folder
                                var line = ChunkSyncService.Summarize(sr);
                                bool bad = sr.NotWritten > 0 || sr.Busy;
                                LogWatch(t, song, path, bad ? "problem" : "analysed", "title / artist tidied: " + line);
                                if (bad) notes.Add("the file's title / artist were not all updated: " + line);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { notes.Add("title clean-up failed: " + e.Message); }
        }

        if (o.Intros)
        {
            var fresh = lib.GetSong(t, song.Id) ?? song;
            if (fresh.IntroDurationMs is > 0) { }
            else if (_intros is null) notes.Add("intro detection is not available");
            else if (IntroJob.Busy) { retry = true; notes.Add("the intro detector is busy"); }
            else
            {
                var job = new IntroJob(_intros, new() { (song.Id, song.Title, song.FilePath) }, string.IsNullOrWhiteSpace(o.IntroModel) ? "base" : o.IntroModel, writeCart: true, folder);
                await job.Run();
                if (job.Status == "failed" && (job.Error ?? "").Contains("busy", StringComparison.OrdinalIgnoreCase)) { retry = true; notes.Add("the intro detector is busy"); }
                else
                {
                    var ok = job.Results.FirstOrDefault(r => r.Status == "ok" && r.IntroMs is int);
                    if (ok is null) notes.Add("intro: " + (job.Results.FirstOrDefault()?.Reason ?? job.Error ?? "none found"));
                    else
                    {
                        var applied = _apply.ApplyIntros(t, new[] { new AiApplyService.IntroEntry(song.Id, ok.IntroMs!.Value) }, true, folder, keepLibraryValueWhenCartFails: true);
                        done.Add(applied.Applied > 0 ? $"intro {ok.IntroMs / 1000.0:0.0}s" + (applied.CartWrites > 0 ? " (also in the CART chunk)" : "") : "intro found but not saved");
                        if (applied.Errors.Count > 0) notes.Add(applied.Errors[0]);
                    }
                }
            }
        }

        if (o.Eom)
        {
            using var c = _db.Open();
            var row = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id = song.Id });
            if (row is not null && row.SeguePointMs <= 0)
            {
                var ms = await Task.Run(() => EomDetector.DetectMs(path, _eomLevelDb()), ct);
                if (ms is not int e || e < 500) notes.Add("EOM: no audio louder than the set level");
                else
                {
                    var r = AiApplyService.StoreEom(c, row, e, true, folder);
                    if (r.Saved) done.Add($"EOM {e / 1000.0:0.0}s" + (r.Note is null && AudioFormats.IsWav(row.FilePath) ? " (also in the CART chunk)" : ""));
                    else notes.Add("EOM: " + (r.Kept ? "already had one" : r.Note ?? "not saved"));
                    if (r.Saved && r.Note is not null) notes.Add(r.Note);
                }
            }
        }

        var summary = done.Count == 0 && notes.Count == 0 ? "imported; nothing was missing" : string.Join("; ", done.Concat(notes.Select(n => "(" + n + ")")));
        return new WatchAnalysisResult(summary, retry);
    }
}
