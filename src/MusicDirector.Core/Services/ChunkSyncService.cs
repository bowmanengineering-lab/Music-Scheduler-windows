using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

public sealed record ChunkSyncProgress(int Done, int Total, string Title);
/// <summary>What a sync did. Skipped = songs whose file could not be used (not found, outside the music folder, shared by two songs); Failed = files that were tried and could not be written or did not check out;
/// NotWav = songs with neither a WAV nor an MP3 file (never tried). Busy = another file update was already running, nothing was done.</summary>
public sealed record ChunkSyncResult(int Checked, int Complete, int Written, int CartChunksAdded, int Skipped, int Failed, List<string> Problems, bool Cancelled, int NotWav = 0, bool Busy = false)
{
    /// <summary>Songs whose file was NOT brought in line, counted from what actually happened (NotWav songs never enter the loop, so they are not in Skipped).</summary>
    public int NotWritten => Failed + Skipped;
}

/// <summary>One field of a file that differs from the library: what the file says and what the library says ("" = nothing).</summary>
public sealed record ChunkDiffField(string Field, string FileSays, string LibrarySays)
{
    /// <summary>The file already holds a value and it is not the library's (a field the file lacks, or a chunk about to be added, is not a conflict).</summary>
    public bool IsConflict => FileSays != "" && LibrarySays != "will be added" && !string.Equals(FileSays, LibrarySays, StringComparison.Ordinal);
}
/// <summary>A song whose file disagrees with the library, with the differing fields. Kind is "WAV chunks" or "MP3 tag".</summary>
public sealed record ChunkDiff(string SongId, string Title, string Path, string Kind, List<ChunkDiffField> Fields, List<string>? Notes = null);
/// <summary>A song whose file could not be checked, and why (not found, outside the music folder, in use, unreadable).</summary>
public sealed record ChunkUnreadable(string SongId, string Title, string Reason);
/// <summary>The read-only preview: how many files were checked, which differ, which could not be checked.</summary>
public sealed record ChunkPreview(int Checked, List<ChunkDiff> Differences, List<ChunkUnreadable> Unreadable, bool Cancelled);

/// <summary>
/// Brings the audio files' own chunks up to date with the library: for each WAV song, a CART chunk is added when the file has none (as CartTool does),
/// and the library's intro and EOM are written into every chunk that lacks them (CART timers, and the SCOT chunk when the file has one). An MP3's ID3 tag gets the library's
/// title, artist, album, genre, year and BPM where it holds nothing (with replace-all: wherever it differs).
/// A value already in a chunk is not replaced, unless <c>replaceAll</c> is set: then every selected song's chunks are made to match the library, not only those missing a value. Files that cannot be found are skipped. With <c>dryRun</c> nothing is written and the result says what would be.
/// </summary>
public sealed class ChunkSyncService
{
    private readonly Db _db;
    public ChunkSyncService(Db db) => _db = db;

    /// <summary>Only one run that writes audio files at a time, whoever asks (bulk edit, Utils, the watcher, the AI clean-up): a second one is told to wait.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Db, SemaphoreSlim> Gates = new();
    private SemaphoreSlim WriteGate => Gates.GetValue(_db, _ => new SemaphoreSlim(1, 1));   // one per database: in the app that is one for the whole process

    /// <summary>What every confirmation says about the write, exactly.</summary>
    public const string WriteScopeText = "Every text field that differs between the library and the file will be written (WAV: title, artist, cut #, year, intro and EOM in CART and SCOT; MP3: title, artist, album, genre, year, BPM); WAV files without CART/SCOT chunks get them; files are changed in place.";

    private sealed record SharedFile(bool Conflict, string Message);

    private static string FileKey(string? stored, string musicFolder)
    {
        var p = (stored ?? "").Trim();
        if (p.Length == 0) return "";
        var full = Path.IsPathRooted(p) ? p : (musicFolder.Length > 0 ? Path.Combine(musicFolder, p) : p);
        try { full = Path.GetFullPath(full); } catch { }
        return AudioPaths.NormalizePathKey(full);
    }

    /// <summary>
    /// Songs that point at one and the same file (identical path, or the same file spelled differently, or relative and absolute), over the WHOLE group, whatever subset is being synced.
    /// When their values differ every one of them is left alone and reported ("songs A and B share one file: their values differ, fix one"); when they agree only the one with the
    /// lowest id is written. Decided from the library rows alone, so it never depends on which file or thread is reached first.
    /// </summary>
    private Dictionary<string, SharedFile> SharedFiles(Tenant t, string musicFolder, Dictionary<string, string> artists)
    {
        List<Song> all; using (var c = _db.Open()) all = Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g", new { g = t.GroupId });
        var result = new Dictionary<string, SharedFile>();
        foreach (var g in all.Where(x => AudioFormats.IsWav(x.FilePath) || AudioFormats.IsMp3(x.FilePath)).GroupBy(x => FileKey(x.FilePath, musicFolder)).Where(g => g.Key.Length > 0 && g.Count() > 1))
        {
            var members = g.OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
            string Sig(Song x) => string.Join("\u001f", (x.Title ?? "").Trim(), (artists.GetValueOrDefault(x.ArtistId ?? "") ?? "").Trim(), (x.CutId ?? "").Trim(), x.ReleaseYear, (x.Album ?? "").Trim(), (x.Genre ?? "").Trim(), x.Bpm);
            if (members.Select(Sig).Distinct(StringComparer.Ordinal).Count() > 1)
            {
                var names = string.Join(" and ", members.Take(3).Select(m => "\"" + (string.IsNullOrWhiteSpace(m.Title) ? m.Id : m.Title) + "\"")) + (members.Count > 3 ? $" and {members.Count - 3} more" : "");
                foreach (var m in members) result[m.Id] = new SharedFile(true, $"songs {names} share one file: their values differ, fix one");
            }
            else for (int i = 1; i < members.Count; i++) result[members[i].Id] = new SharedFile(false, "same file and the same values as another song");
        }
        return result;
    }

    /// <summary>The WAV and MP3 files in a category (or the whole library): how many chunk-writes and how many tag-writes a library-wide run may do.</summary>
    public (int Wav, int Mp3) CountAudioFilesInCategory(Tenant t, string? categoryId)
    {
        using var c = _db.Open();
        var rows = Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g" + (categoryId is null ? "" : " AND category_id = @c"), new { g = t.GroupId, c = categoryId ?? "" });
        return (rows.Count(x => AudioFormats.IsWav(x.FilePath)), rows.Count(x => AudioFormats.IsMp3(x.FilePath)));
    }

    /// <summary>Notes for values too long for a WAV chunk field: the writer blanks SCOT and keeps the text in CART (cut to its 64 characters when even that is too short).</summary>
    internal static List<string> LongValueNotes(Song s, string libArtist)
    {
        var notes = new List<string>();
        void Check(string what, string value, int scotRoom)
        {
            value = (value ?? "").Trim();
            if (value.Length <= scotRoom) return;
            notes.Add(value.Length > 64
                ? $"{what} is {value.Length} characters: longer than the SCOT field ({scotRoom}), so SCOT is left blank, and CART keeps only its first 64"
                : $"{what} is {value.Length} characters, longer than the SCOT field ({scotRoom}): SCOT is left blank, CART holds the full text");
        }
        Check("title", s.Title ?? "", 43); Check("artist", libArtist, 34); Check("cut id", s.CutId ?? "", 4);
        return notes;
    }

    public Task<ChunkSyncResult> RunAsync(Tenant t, string? categoryId, bool dryRun, string musicFolder, bool allowOutsideMusicFolder,
        IProgress<ChunkSyncProgress>? progress = null, CancellationToken ct = default, int parallelism = 8, bool replaceAll = false)
        => Task.Run(() => Run(t, categoryId, dryRun, musicFolder, allowOutsideMusicFolder, progress, ct, parallelism, replaceAll), ct);

    /// <summary>
    /// After a DB change to chunk-visible fields (title, artist name, cut id, year): bring the chunks of exactly these songs in line with the library.
    /// Only the text fields are compared, and only a file that differs is written (an unchanged file keeps its modified time). The file rules are the song editor's
    /// (<see cref="Ai.AiApplyService.CartWriteTarget"/>): WAV only, inside the music folder, not ambiguous. A file that cannot be written is reported, never skipped silently.
    /// </summary>
    public ChunkSyncResult SyncSongs(Tenant t, IReadOnlyCollection<string> songIds, string musicFolder, IProgress<ChunkSyncProgress>? progress = null, CancellationToken ct = default, bool timers = false)
        => Run(t, null, false, musicFolder, false, progress, ct, 4, replaceAll: true, onlySongIds: songIds, textOnly: !timers);

    /// <summary>How many of these songs have a WAV file and how many an MP3 (the files SyncSongs may rewrite).</summary>
    public (int Wav, int Mp3) CountAudioFiles(Tenant t, IReadOnlyCollection<string> songIds)
    {
        if (songIds.Count == 0) return (0, 0);
        using var c = _db.Open();
        var rows = Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", songIds.ToList()).Where(s => s.GroupId == t.GroupId).ToList();
        return (rows.Count(s => AudioFormats.IsWav(s.FilePath)), rows.Count(s => AudioFormats.IsMp3(s.FilePath)));
    }

    /// <summary>Wording for the confirmations: "N audio files (X WAV chunks / Y MP3 tags)".</summary>
    public static string DescribeFiles((int Wav, int Mp3) n) =>
        $"{n.Wav + n.Mp3} audio file{(n.Wav + n.Mp3 == 1 ? "" : "s")} ({n.Wav} WAV chunk{(n.Wav == 1 ? "" : "s")} / {n.Mp3} MP3 tag{(n.Mp3 == 1 ? "" : "s")})";

    /// <summary>How many of these songs have a WAV file (the ones SyncSongs may rewrite).</summary>
    public int CountWavFiles(Tenant t, IReadOnlyCollection<string> songIds)
    {
        if (songIds.Count == 0) return 0;
        using var c = _db.Open();
        return Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", songIds.ToList()).Count(s => s.GroupId == t.GroupId && AudioFormats.IsWav(s.FilePath));
    }

    /// <summary>The ids of a group's songs whose primary artist is this one.</summary>
    public List<string> SongIdsOfArtist(Tenant t, string artistId)
    {
        using var c = _db.Open();
        return Db.Rows(c, "SELECT id FROM songs WHERE group_id = @g AND artist_id = @a", new { g = t.GroupId, a = artistId }).Select(r => r[0]!.ToString()!).ToList();
    }

    /// <summary>One line for the user: how many files were rewritten, which could not be, and how many songs have no WAV file to rewrite.</summary>
    public static string Summarize(ChunkSyncResult r, int showNames = 3)
    {
        if (r.Busy) return "Another file update is running, so nothing was changed. Try again when it has finished.";
        var text = $"Updated {r.Written} file{(r.Written == 1 ? "" : "s")}";
        var bad = r.NotWritten;
        if (r.Cancelled) text += " (stopped early)";
        if (bad > 0) text += $"; {bad} could not be written: " + string.Join("; ", r.Problems.Take(showNames)) + (r.Problems.Count > showNames ? $"; and {r.Problems.Count - showNames} more" : "");
        if (r.NotWav > 0) text += $". {r.NotWav} song{(r.NotWav == 1 ? " has" : "s have")} neither a WAV nor an MP3 file, so the library is the only place {(r.NotWav == 1 ? "its" : "their")} text lives";
        return text + (bad > 0 ? ". The library has the new values; the Utils chunk sync can bring those files in line later." : ".");
    }

    public ChunkSyncResult Run(Tenant t, string? categoryId, bool dryRun, string musicFolder, bool allowOutsideMusicFolder,
        IProgress<ChunkSyncProgress>? progress = null, CancellationToken ct = default, int parallelism = 8, bool replaceAll = false,
        IReadOnlyCollection<string>? onlySongIds = null, bool textOnly = false)
    {
        if (dryRun) return RunCore(t, categoryId, dryRun, musicFolder, allowOutsideMusicFolder, progress, ct, parallelism, replaceAll, onlySongIds, textOnly);
        if (!WriteGate.Wait(0)) return new(0, 0, 0, 0, 0, 0, new List<string> { "another file update is running" }, false, 0, true);
        try { return RunCore(t, categoryId, dryRun, musicFolder, allowOutsideMusicFolder, progress, ct, parallelism, replaceAll, onlySongIds, textOnly); }
        finally { WriteGate.Release(); }
    }

    private ChunkSyncResult RunCore(Tenant t, string? categoryId, bool dryRun, string musicFolder, bool allowOutsideMusicFolder,
        IProgress<ChunkSyncProgress>? progress, CancellationToken ct, int parallelism, bool replaceAll, IReadOnlyCollection<string>? onlySongIds, bool textOnly)
    {
        List<Song> songs; Dictionary<string, string> artists; int notWav = 0;
        using (var c = _db.Open())
        {
            var all = onlySongIds is null
                ? Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g" + (categoryId is null ? "" : " AND category_id = @c") + " ORDER BY title", new { g = t.GroupId, c = categoryId ?? "" })
                : Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", onlySongIds.ToList()).Where(x => x.GroupId == t.GroupId).OrderBy(x => x.Title).ToList();
            if (onlySongIds is not null) notWav = all.Count(x => !AudioFormats.IsWav(x.FilePath) && !AudioFormats.IsMp3(x.FilePath));
            songs = all.Where(s => AudioFormats.IsWav(s.FilePath) || AudioFormats.IsMp3(s.FilePath)).ToList();   // WAV: CART and SCOT chunks; MP3: ID3 tags
            artists = Db.Rows(c, "SELECT id, name FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(r => r[0]!.ToString()!, r => r[1]?.ToString() ?? "");
        }
        int done = 0, complete = 0, written = 0, added = 0, skipped = 0, failed = 0; var problems = new List<string>();
        var shared = SharedFiles(t, musicFolder, artists);
        // Several files at once: on a network drive each one spends most of its time waiting. Each file is still handled by one thread alone.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallelism), CancellationToken = ct };
        try
        {
            Parallel.ForEach(songs, options, s =>
            {
                var n = Interlocked.Increment(ref done);
                progress?.Report(new(n - 1, songs.Count, s.Title));
                var label = string.IsNullOrWhiteSpace(s.Title) ? s.Id : s.Title;
                try
                {
                    if (shared.TryGetValue(s.Id, out var sh)) { if (sh.Conflict) { Interlocked.Increment(ref skipped); Note(problems, $"{label}: {sh.Message}"); } else Interlocked.Increment(ref complete); return; }
                    // the song's own file only: a rooted path as stored, or a relative one under the music folder. The fallback to "music folder + file name" is never used
                    var stored = (s.FilePath ?? "").Trim();
                    string? path = null;
                    if (onlySongIds is not null)
                    {
                        using var cc = _db.Open();
                        var (target, why) = Ai.AiApplyService.CartWriteTarget(cc, s, musicFolder);
                        if (target is null) { Interlocked.Increment(ref skipped); Note(problems, $"{label}: {why}"); return; }
                        path = target;
                    }
                    else if (Path.IsPathRooted(stored)) { if (File.Exists(stored)) path = stored; }
                    else if (musicFolder.Length > 0 && File.Exists(Path.Combine(musicFolder, stored))) path = Path.Combine(musicFolder, stored);
                    if (path is null) { Interlocked.Increment(ref skipped); Note(problems, $"{label}: audio file not found"); return; }
                    if (!allowOutsideMusicFolder && musicFolder.Length > 0 && !AudioPaths.IsUnder(path, musicFolder)) { Interlocked.Increment(ref skipped); Note(problems, $"{label}: outside the music folder"); return; }
                    if (!allowOutsideMusicFolder && musicFolder.Length > 0 && !AudioPaths.IsUnder(path, musicFolder)) { Interlocked.Increment(ref skipped); Note(problems, $"{label}: outside the music folder"); return; }
                    if (AudioFormats.IsMp3(path))
                    {
                        // an MP3 has no chunks: its title, artist, album, genre, year and BPM live in the ID3 tag (intro, EOM and cut id stay in the library only)
                        var tw = AudioTags.WriteTags(path, s.Title ?? "", artists.GetValueOrDefault(s.ArtistId ?? "") ?? "", s.Album ?? "", s.Genre ?? "", s.ReleaseYear, s.Bpm, onlyIfEmpty: !replaceAll, dryRun: dryRun);
                        if (!tw.Ok) { Interlocked.Increment(ref failed); Note(problems, $"{label}: {tw.Detail}"); }
                        else if (tw.Changed) Interlocked.Increment(ref written);
                        else Interlocked.Increment(ref complete);
                        return;
                    }
                    var parsed = RiffParser.ParseFile(path);
                    // the chunks are found by walking the file, not by the head/tail scan: a CART chunk behind a big trailing tag must not be added twice
                    var cartNow = RiffParser.ReadCartChunk(path);
                    bool hasCart = cartNow is not null;
                    bool hasScot = RiffParser.FindChunk(path, "scot") is not null;
                    int? sr = parsed.Fmt?.SampleRate ?? RiffParser.ReadSampleRate(path);
                    int audioMs = parsed.DurationMs > 0 ? parsed.DurationMs : s.DurationMs;
                    var plan = PlanTimers(s, path, audioMs, cartNow, hasScot, sr, replaceAll);
                    foreach (var pn in plan.Notes) Note(problems, $"{label}: {pn}");
                    int intro = plan.Intro, eom = plan.Eom;
                    bool cartIntroMissing = plan.CartIntro, cartEomMissing = plan.CartEom, scotIntroMissing = plan.ScotIntro, scotEomMissing = plan.ScotEom;
                    if (textOnly) cartIntroMissing = cartEomMissing = scotIntroMissing = scotEomMissing = false;   // only title, artist, cut id and year are being synced
                // title, artist and cut id: missing from a chunk (or, with replace-all, different from the library)
                var libArtist = artists.GetValueOrDefault(s.ArtistId ?? "") ?? "";
                bool textMissing = TextDiffs(s, libArtist, replaceAll, cartNow, parsed.Scot).Count > 0;   // the one comparison the preview uses too
                if (hasCart && hasScot && !textMissing && !cartIntroMissing && !cartEomMissing && !scotIntroMissing && !scotEomMissing) { Interlocked.Increment(ref complete); return; }
                    if (dryRun) { Interlocked.Increment(ref written); if (!hasCart) Interlocked.Increment(ref added); return; }

                    var seed = new RiffParser.CartSeed(s.Title ?? "", artists.GetValueOrDefault(s.ArtistId ?? "") ?? "", s.CutId ?? "");
                    var errs = new List<string>(); bool touched = false; bool textWritten = false;
                    var hadCart = hasCart;
                    var ens = RiffParser.EnsureChunks(path, seed with { Year = s.ReleaseYear, DurationMs = audioMs, IntroMs = intro, EomMs = eom });
                    if (ens.CartAdded) { Interlocked.Increment(ref added); touched = true; hasCart = true; cartIntroMissing = intro > 0; cartEomMissing = eom > 0; }
                    if (ens.ScotAdded) { touched = true; hasScot = true; scotIntroMissing = intro >= 500 && intro < 99500; scotEomMissing = eom >= 50; }
                    if (ens.Problem is not null) { if (hadCart && ens.Problem.StartsWith("no SCOT")) Note(problems, $"{label}: {ens.Problem}"); else errs.Add(ens.Problem); }
                    if (hasCart || touched)
                    {
                        if (cartIntroMissing) Step(RiffParser.WriteCartTimerMs(path, "INT", 'e', intro, onlyIfEmpty: !replaceAll, seed: seed, cartOnly: true), "intro (CART)", errs, ref touched);
                        if (cartEomMissing) Step(RiffParser.WriteCartTimerMs(path, "SEG", 's', eom, onlyIfEmpty: !replaceAll, seed: seed, cartOnly: true), "EOM (CART)", errs, ref touched);
                    }
                    // title, artist and cut id: the chunks get the library's when they hold nothing (every selected song's, with replace-all)
                    var tx = RiffParser.WriteTextFields(path, s.Title, artists.GetValueOrDefault(s.ArtistId ?? "") ?? "", s.CutId, s.ReleaseYear, onlyIfEmpty: !replaceAll);
                    if (tx.Ok) touched = true;
                    else if (!tx.Detail.Contains("no CART or SCOT")) errs.Add("title / artist: " + tx.Detail);
                    if (scotIntroMissing) Step(RiffParser.WriteScotTimerMs(path, "INT", intro, onlyIfEmpty: !replaceAll), "intro (SCOT)", errs, ref touched);
                    if (scotEomMissing) Step(RiffParser.WriteScotTimerMs(path, "SEG", eom, onlyIfEmpty: !replaceAll), "EOM (SCOT)", errs, ref touched);
                    if (touched && errs.Count == 0)
                    {
                        // the file must still be what it was, plus the new text: the audio length is unchanged and the chunks read back
                        try
                        {
                            var after = RiffParser.ParseFile(path);
                            if (parsed.DurationMs > 0 && Math.Abs(after.DurationMs - parsed.DurationMs) > 1) errs.Add("FAILED check: the audio length changed after writing");
                            else if (replaceAll && TextDiffs(s, libArtist, true, RiffParser.ReadCartChunk(path), after.Scot).Count > 0) errs.Add("FAILED check: the text did not read back from the chunks");
                        }
                        catch (Exception e) { errs.Add("FAILED check: the file could not be re-read after writing (" + e.Message + ")"); }
                    }
                    if (errs.Count > 0) { Interlocked.Increment(ref failed); Note(problems, $"{label}: " + string.Join("; ", errs)); }
                    if (touched) Interlocked.Increment(ref written);
                    else if (errs.Count == 0) Interlocked.Increment(ref complete);
                }
                catch (Exception e) { Interlocked.Increment(ref failed); Note(problems, $"{label}: {e.Message}"); }
            });
        }
        catch (OperationCanceledException) { return new(done, complete, written, added, skipped, failed, problems, true, notWav); }
        progress?.Report(new(done, songs.Count, ""));
        return new(done, complete, written, added, skipped, failed, problems, false, notWav);
    }

    internal readonly record struct TimerPlan(int Intro, int Eom, bool CartIntro, bool CartEom, bool ScotIntro, bool ScotEom, int CartIntroNow, int CartEomNow, int? ScotIntroNow, int? ScotEomNow, List<string> Notes);

    /// <summary>Which of a WAV's four timers (CART and SCOT, intro and EOM) the sync would write: the one comparison the sync and the preview share. The library's value is not written when it does not fit the audio
    /// (intro/EOM at or past the end); a library value of 0 means "not set" and never overwrites the file. SCOT holds whole seconds (intro, 1 to 99) and tenths (EOM).</summary>
    internal static TimerPlan PlanTimers(Song s, string path, int audioMs, RiffParser.CartChunk? cartNow, bool hasScot, int? sr, bool replaceAll)
    {
        var notes = new List<string>();
        int intro = s.IntroDurationMs ?? 0, eom = s.SeguePointMs;
        if (audioMs > 0 && intro >= audioMs) { notes.Add("library intro is longer than the song, not written"); intro = 0; }
        if (audioMs > 0 && eom >= audioMs) { notes.Add("library EOM is past the end of the song, not written"); eom = 0; }
        int cartIntro = cartNow?.IntroMs(sr ?? 44100) ?? 0, cartEom = cartNow?.SegueMs(sr ?? 44100) ?? 0;
        int? scotIntroNow = hasScot ? RiffParser.ScotTimerMs(path, "INT") : null, scotEomNow = hasScot ? RiffParser.ScotTimerMs(path, "SEG") : null;
        bool scotIntroFits = intro >= 500 && intro < 99500 && scotIntroNow is not null, scotEomFits = eom >= 50 && scotEomNow is not null;   // a SCOT chunk too small to hold the field reads null: nothing can be written there
        bool ci, ce, si, se;
        if (replaceAll)
        {
            ci = intro > 0 && Math.Abs(cartIntro - intro) > 2;
            ce = eom > 0 && Math.Abs(cartEom - eom) > 2;
            si = scotIntroFits && scotIntroNow != (int)Math.Round(intro / 1000.0, MidpointRounding.AwayFromZero) * 1000;
            se = scotEomFits && scotEomNow != (int)Math.Round(eom / 100.0, MidpointRounding.AwayFromZero) * 100;
        }
        else
        {
            ci = intro > 0 && cartIntro <= 0;
            ce = eom > 0 && cartEom <= 0;
            si = scotIntroFits && scotIntroNow is 0;
            se = scotEomFits && scotEomNow is 0;
        }
        return new(intro, eom, ci, ce, si, se, cartIntro, cartEom, scotIntroNow, scotEomNow, notes);
    }

    private static string Secs(int ms) => ms <= 0 ? "" : (ms / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " s";

    /// <summary>The timer rows of the preview: what each chunk holds and what the sync would write ("" = nothing in the file).</summary>
    internal static List<ChunkDiffField> TimerDiffs(TimerPlan p)
    {
        var l = new List<ChunkDiffField>();
        if (p.CartIntro) l.Add(new("intro (CART)", Secs(p.CartIntroNow), Secs(p.Intro)));
        if (p.CartEom) l.Add(new("EOM (CART)", Secs(p.CartEomNow), Secs(p.Eom)));
        if (p.ScotIntro) l.Add(new("intro (SCOT)", Secs(p.ScotIntroNow ?? 0), Secs((int)Math.Round(p.Intro / 1000.0, MidpointRounding.AwayFromZero) * 1000)));
        if (p.ScotEom) l.Add(new("EOM (SCOT)", Secs(p.ScotEomNow ?? 0), Secs((int)Math.Round(p.Eom / 100.0, MidpointRounding.AwayFromZero) * 100)));
        return l;
    }

    /// <summary>
    /// The text fields of a WAV's chunks that differ from the library: title, artist and cut id in CART and SCOT, and the year in SCOT (replace-all only). This is the comparison
    /// the sync writes from and the preview shows, so the two cannot disagree. A value too long for the chunk's field is not compared (the writer blanks or cuts it by its own rules).
    /// </summary>
    internal static List<ChunkDiffField> TextDiffs(Song s, string libArtist, bool replaceAll, RiffParser.CartChunk? cart, RiffParser.ScotChunk? scot)
    {
        var l = new List<ChunkDiffField>();
        void Add(string field, string lib, string? held, int room)
        {
            var want = (lib ?? "").Trim();
            if (want.Length == 0 || want.Length > room) return;
            if (replaceAll ? string.Equals(want, (held ?? "").Trim(), StringComparison.Ordinal) : !string.IsNullOrWhiteSpace(held)) return;
            l.Add(new ChunkDiffField(field, (held ?? "").Trim(), want));
        }
        if (cart is not null) { Add("title (CART)", s.Title ?? "", cart.Title, 64); Add("artist (CART)", libArtist, cart.Artist, 64); Add("cut id (CART)", s.CutId ?? "", cart.CutId, 64); }
        if (scot is not null)
        {
            Add("title (SCOT)", s.Title ?? "", scot.Title, 43); Add("artist (SCOT)", libArtist, scot.Artist, 34); Add("cut id (SCOT)", s.CutId ?? "", scot.CutId, 4);
            if (replaceAll && s.ReleaseYear is >= 1000 and <= 9999 && !string.Equals((scot.Year ?? "").Trim(), s.ReleaseYear.ToString(), StringComparison.Ordinal))
                l.Add(new ChunkDiffField("year (SCOT)", (scot.Year ?? "").Trim(), s.ReleaseYear.ToString()));
        }
        return l;
    }

    /// <summary>
    /// Read-only: for every song (these ids, one category, or the whole library) whose file disagrees with the library, the differing fields with both values; and, separately, the songs whose
    /// file could not be checked, with the reason. Same file rules and same comparison as <see cref="SyncSongs"/>, so a sync writes exactly what this lists (preview, sync, preview again = empty).
    /// Files are opened read-only and shared; nothing is written and no modified time moves.
    /// </summary>
    public ChunkPreview PreviewDifferences(Tenant t, string musicFolder, IReadOnlyCollection<string>? songIds = null, string? categoryId = null,
        IProgress<ChunkSyncProgress>? progress = null, CancellationToken ct = default)
    {
        List<Song> songs; Dictionary<string, string> artists;
        using (var c = _db.Open())
        {
            var all = songIds is null
                ? Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g" + (categoryId is null ? "" : " AND category_id = @c") + " ORDER BY title", new { g = t.GroupId, c = categoryId ?? "" })
                : Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", songIds.ToList()).Where(x => x.GroupId == t.GroupId).OrderBy(x => x.Title).ToList();
            songs = all.Where(x => AudioFormats.IsWav(x.FilePath) || AudioFormats.IsMp3(x.FilePath)).ToList();
            artists = Db.Rows(c, "SELECT id, name FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(r => r[0]!.ToString()!, r => r[1]?.ToString() ?? "");
        }
        var diffs = new List<ChunkDiff>(); var bad = new List<ChunkUnreadable>(); int done = 0;
        var shared = SharedFiles(t, musicFolder, artists);
        var options = new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct };
        try
        {
            Parallel.ForEach(songs, options, s =>
            {
                var n = Interlocked.Increment(ref done);
                progress?.Report(new(n - 1, songs.Count, s.Title));
                var label = string.IsNullOrWhiteSpace(s.Title) ? s.Id : s.Title;
                void Bad(string reason) { lock (bad) bad.Add(new ChunkUnreadable(s.Id, label, reason)); }
                try
                {
                    if (shared.TryGetValue(s.Id, out var sh)) { if (sh.Conflict) Bad(sh.Message); return; }
                    string? path; string why;
                    using (var cc = _db.Open()) (path, why) = Ai.AiApplyService.CartWriteTarget(cc, s, musicFolder);
                    if (path is null) { Bad(why); return; }
                    var libArtist = artists.GetValueOrDefault(s.ArtistId ?? "") ?? "";
                    List<ChunkDiffField> fields; string kind; List<string>? notes = null;
                    if (AudioFormats.IsMp3(path))
                    {
                        kind = "MP3 tag";
                        fields = AudioTags.CompareTags(path, s.Title ?? "", libArtist, s.Album ?? "", s.Genre ?? "", s.ReleaseYear, s.Bpm).Select(d => new ChunkDiffField(d.Field, d.FileValue, d.LibraryValue)).ToList();
                    }
                    else
                    {
                        kind = "WAV chunks";
                        var parsed = RiffParser.ParseFile(path);
                        var cartNow = RiffParser.ReadCartChunk(path);
                        fields = TextDiffs(s, libArtist, true, cartNow, parsed.Scot);
                        var hasScotNow = RiffParser.FindChunk(path, "scot") is not null;
                        var tp = PlanTimers(s, path, parsed.DurationMs > 0 ? parsed.DurationMs : s.DurationMs, cartNow, hasScotNow, parsed.Fmt?.SampleRate ?? RiffParser.ReadSampleRate(path), true);
                        fields.AddRange(TimerDiffs(tp));
                        if (tp.Notes.Count > 0) notes = new List<string>(tp.Notes);
                        // a file with no CART or SCOT chunk is given one by the sync, which writes the file
                        if (RiffParser.FindChunk(path, "scot") is null) fields.Insert(0, new ChunkDiffField("SCOT chunk", "missing", "will be added"));
                        if (cartNow is null) fields.Insert(0, new ChunkDiffField("CART chunk", "missing", "will be added"));
                        if (fields.Count > 0) { var longNotes = LongValueNotes(s, libArtist); if (longNotes.Count > 0) notes = (notes ?? new List<string>()).Concat(longNotes).ToList(); }
                    }
                    if (fields.Count > 0) lock (diffs) diffs.Add(new ChunkDiff(s.Id, label, path, kind, fields, notes));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Bad("the file is in use or unreadable (" + e.Message + ")"); }
                catch (Exception e) { Bad("the file could not be read (" + e.Message + ")"); }
            });
        }
        catch (OperationCanceledException) { return new(done, diffs.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList(), bad, true); }
        progress?.Report(new(done, songs.Count, ""));
        return new(songs.Count, diffs.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList(), bad.OrderBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase).ToList(), false);
    }

    /// <summary>The preview as a CSV Excel opens: one row per differing field, then the files that could not be checked.</summary>
    public static string PreviewToCsv(ChunkPreview p)
    {
        var sb = new System.Text.StringBuilder();
        static string Row(params string[] cells) => string.Join(",", cells.Select(WatchLogExporter.Cell)) + "\r\n";
        sb.Append(Row("Song", "Kind", "File", "Field", "File says", "Library says", "Conflict"));
        foreach (var d in p.Differences)
        {
            foreach (var f in d.Fields) sb.Append(Row(d.Title, d.Kind, d.Path, f.Field, f.FileSays, f.LibrarySays, f.IsConflict ? "CONFLICT" : "missing"));
            foreach (var n in d.Notes ?? new()) sb.Append(Row(d.Title, d.Kind, d.Path, "note", n, "", ""));
        }
        foreach (var u in p.Unreadable) sb.Append(Row(u.Title, "not checked", "", "", u.Reason, "", ""));
        return sb.ToString();
    }

    private static void Step((bool Ok, string Detail) r, string what, List<string> errs, ref bool touched)
    {
        if (r.Ok) touched = true;
        else if (r.Detail != RiffParser.TimerAlreadySet) errs.Add($"{what}: {r.Detail}");
    }

    private static void Note(List<string> problems, string line) { lock (problems) { if (problems.Count < 500) problems.Add(line); } }
}
