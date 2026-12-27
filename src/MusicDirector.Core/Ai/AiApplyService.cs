using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Ai;

/// <summary>Applying AI results to the library: category/BPM/key changes, title and artist
/// renames (with merge on collision), and intro times (with the CART write). Port of the
/// /ai/apply, /normalize-title-artist/preflight+apply and /detect-intros/apply endpoints.</summary>
public sealed class AiApplyService
{
    private readonly Db _db;
    public const int MaxApplyChanges = 20000;
    public const int BpmMin = 30, BpmMax = 300;

    public AiApplyService(Db db) => _db = db;

    public sealed record Change(string SongId, string? CategoryId, int? Bpm, string? Key, string? Gender = null);

    /// <summary>Everything is validated first; one bad change rejects the whole request.</summary>
    public int Apply(Tenant t, IReadOnlyList<Change> changes)
    {
        if (changes.Count > MaxApplyChanges) throw new DomainException($"Too many changes in one request; the limit is {MaxApplyChanges}.");
        using var c = _db.Open();
        var catIds = changes.Where(x => x.CategoryId is not null).Select(x => x.CategoryId!).Distinct().ToList();
        var musicCats = Db.QueryIn<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND id IN ({IN})", catIds, new { g = t.GroupId })
            .Where(x => x.IsMusic).Select(x => x.Id).ToHashSet();
        foreach (var ch in changes)
        {
            if (ch.CategoryId is not null && !musicCats.Contains(ch.CategoryId)) throw new DomainException($"Category '{ch.CategoryId}' does not exist or is not a music category.");
            if (ch.Bpm is int b && b != 0 && (b < BpmMin || b > BpmMax)) throw new DomainException($"BPM {b} is out of range ({BpmMin}-{BpmMax}).");
            if (!string.IsNullOrEmpty(ch.Key) && !LibraryService.ValidKeys.Contains(ch.Key)) throw new DomainException($"Unknown musical key '{ch.Key}'.");
            if (!string.IsNullOrEmpty(ch.Gender) && ch.Gender is not ("male" or "female" or "group")) throw new DomainException($"Gender must be male, female or group (got '{ch.Gender}').");
        }
        using var tx = c.BeginTransaction();
        int updated = 0;
        foreach (var ch in changes)
        {
            var song = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = ch.SongId, g = t.GroupId }, tx);
            if (song is null) continue;
            if (ch.CategoryId is not null) song.CategoryId = ch.CategoryId;
            if (ch.Bpm is int bpm && bpm > 0) { song.Bpm = bpm; song.Tempo = BpmDetector.TempoLabel(bpm); }
            if (!string.IsNullOrEmpty(ch.Key)) song.Key = ch.Key;
            if (!string.IsNullOrEmpty(ch.Gender)) song.Gender = ch.Gender;
            song.UpdatedAt = DateTime.UtcNow;
            Db.Update(c, song, tx);
            updated++;
        }
        tx.Commit();
        return updated;
    }

    // ── Title / artist normalization ──────────────────────────────────────────

    public sealed record SongChange(string SongId, string Title);
    public sealed record ArtistChange(string ArtistId, string Name, string? MergeInto = null);
    public sealed record Collision(string SourceArtistId, string SourceName, string? TargetArtistId, string? TargetName, long SongsToMerge, string NewName);

    private static Artist? FindArtistByNameExcluding(SqliteConnection c, Tenant t, string name, HashSet<string> excludeIds, SqliteTransaction? tx)
    {
        var want = name.ToLowerInvariant();
        foreach (var a in Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g AND length(name) = @n ORDER BY id", new { g = t.GroupId, n = name.Length }, tx))
        {
            if (excludeIds.Contains(a.Id)) continue;
            if ((a.Name ?? "").ToLowerInvariant() == want) return a;
        }
        return null;
    }

    /// <summary>Renames that match an existing artist (or each other), before applying.</summary>
    public List<Collision> Preflight(Tenant t, IReadOnlyList<ArtistChange> artistChanges)
    {
        using var c = _db.Open();
        var collisions = new List<Collision>();
        var claimed = new Dictionary<string, string>();
        foreach (var ch in artistChanges)
        {
            var source = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id AND group_id = @g", new { id = ch.ArtistId, g = t.GroupId });
            var newName = ClaudeService.CleanName(ch.Name);
            if (source is null || newName.Length == 0) continue;
            Artist? target = null;
            if (claimed.TryGetValue(newName.ToLowerInvariant(), out var prior) && prior != source.Id)
                target = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id AND group_id = @g", new { id = prior, g = t.GroupId });
            target ??= FindArtistByNameExcluding(c, t, newName, new HashSet<string> { ch.ArtistId }, null);
            if (target is not null)
            {
                var songs = Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND artist_id = @a", new { g = t.GroupId, a = ch.ArtistId });
                collisions.Add(new Collision(ch.ArtistId, source.Name, target.Id, target.Name, songs, newName));
            }
            else claimed.TryAdd(newName.ToLowerInvariant(), source.Id);
        }
        return collisions;
    }

    /// <param name="SongIdsToSync">The songs whose title or artist name changed: their files' chunks have to follow (ChunkSyncService.SyncSongs).</param>
    public sealed record NormalizeApplyResult(int UpdatedSongs, int UpdatedArtists, int MergedArtists, int OrphansRemoved, IReadOnlyList<string>? SongIdsToSync = null);

    public sealed class UnconfirmedMergeException : Exception
    {
        public List<Collision> Collisions { get; }
        public UnconfirmedMergeException(List<Collision> collisions)
            : base("Some renames would merge into an existing artist. Confirm each merge and apply again. Nothing was changed.")
            => Collisions = collisions;
    }

    /// <summary>Apply normalized titles and artist names. A rename onto an existing artist's name
    /// merges only when MergeInto names that artist; otherwise nothing is applied and the
    /// collisions are reported.</summary>
    public NormalizeApplyResult ApplyNormalization(Tenant t, IReadOnlyList<SongChange> songChanges, IReadOnlyList<ArtistChange> artistChanges)
    {
        if (songChanges.Count + artistChanges.Count > MaxApplyChanges) throw new DomainException($"Too many changes in one request; the limit is {MaxApplyChanges}.");
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        int updatedSongs = 0, updatedArtists = 0, mergedArtists = 0;
        var deleted = new HashSet<string>();
        var mergedInto = new Dictionary<string, string>();
        var touched = new HashSet<string>();
        var unconfirmed = new List<Collision>();
        var titleSongIds = new HashSet<string>();

        foreach (var ch in songChanges)
        {
            var newTitle = ClaudeService.CleanName(ch.Title);
            if (newTitle.Length == 0) continue;
            var n = Db.Execute(c, "UPDATE songs SET title = @t WHERE id = @id AND group_id = @g", new { t = newTitle, id = ch.SongId, g = t.GroupId }, tx);
            updatedSongs += n;
            if (n > 0) titleSongIds.Add(ch.SongId);
        }
        foreach (var ch in artistChanges)
        {
            if (deleted.Contains(ch.ArtistId)) continue;
            var source = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id AND group_id = @g", new { id = ch.ArtistId, g = t.GroupId }, tx);
            var newName = ClaudeService.CleanName(ch.Name);
            if (source is null || newName.Length == 0) continue;
            var exclude = new HashSet<string>(deleted) { ch.ArtistId };
            var existing = FindArtistByNameExcluding(c, t, newName, exclude, tx);
            if (ch.MergeInto is not null && (existing is null || existing.Id != ch.MergeInto))
            {
                unconfirmed.Add(new Collision(source.Id, source.Name, existing?.Id, existing?.Name, 0, newName));
                continue;
            }
            if (existing is not null)
            {
                if (ch.MergeInto != existing.Id)
                {
                    unconfirmed.Add(new Collision(source.Id, source.Name, existing.Id, existing.Name, 0, newName));
                    continue;
                }
                foreach (var moved in Db.Rows(c, "SELECT id FROM songs WHERE group_id = @g AND artist_id = @old", new { g = t.GroupId, old = source.Id }, tx)) titleSongIds.Add(moved[0]!.ToString()!);   // these songs change artist
                Db.Execute(c, "UPDATE songs SET artist_id = @new WHERE group_id = @g AND artist_id = @old", new { @new = existing.Id, g = t.GroupId, old = source.Id }, tx);
                if (Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE artist_id = @a", new { a = source.Id }, tx) == 0)
                {
                    Db.Execute(c, "DELETE FROM artists WHERE id = @id", new { id = source.Id }, tx);
                    deleted.Add(source.Id);
                    mergedInto[source.Id] = existing.Id;
                }
                mergedArtists++;
            }
            else
            {
                foreach (var renamed in Db.Rows(c, "SELECT id FROM songs WHERE group_id = @g AND artist_id = @id", new { g = t.GroupId, id = source.Id }, tx)) titleSongIds.Add(renamed[0]!.ToString()!);   // these songs' artist name changes
                Db.Execute(c, "UPDATE artists SET name = @n WHERE id = @id", new { n = newName, id = source.Id }, tx);
                touched.Add(source.Id);
                updatedArtists++;
            }
        }
        if (unconfirmed.Count > 0)
        {
            tx.Rollback();
            throw new UnconfirmedMergeException(unconfirmed);
        }
        int orphans = 0;
        foreach (var aid in touched.Except(deleted).ToList())
        {
            if (Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE artist_id = @a", new { a = aid }, tx) == 0)
            {
                if (Db.Execute(c, "DELETE FROM artists WHERE id = @id AND group_id = @g", new { id = aid, g = t.GroupId }, tx) > 0) { deleted.Add(aid); orphans++; }
            }
        }
        if (deleted.Count > 0)
        {
            string? Final(string aid)
            {
                var seen = new HashSet<string>();
                while (mergedInto.ContainsKey(aid) && seen.Add(aid)) aid = mergedInto[aid];
                return deleted.Contains(aid) ? null : aid;
            }
            foreach (var artist in Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }, tx))
            {
                if (!artist.LinkedArtistIds.Any(deleted.Contains)) continue;
                var links = new List<string>();
                foreach (var l in artist.LinkedArtistIds)
                {
                    var l2 = deleted.Contains(l) ? Final(l) : l;
                    if (l2 is not null && l2 != artist.Id && !links.Contains(l2)) links.Add(l2);
                }
                artist.LinkedArtistIds = links;
                Db.Update(c, artist, tx);
            }
            // songs that listed a merged or removed artist as a secondary artist follow the merge
            foreach (var sg in Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND secondary_artist_ids IS NOT NULL AND secondary_artist_ids NOT IN ('', '[]', 'null')", new { g = t.GroupId }, tx).Where(x => x.SecondaryArtistIds.Any(deleted.Contains)))
            {
                var list = new List<string>();
                foreach (var l in sg.SecondaryArtistIds)
                {
                    var l2 = deleted.Contains(l) ? Final(l) : l;
                    if (l2 is not null && l2 != sg.ArtistId && !list.Contains(l2)) list.Add(l2);
                }
                sg.SecondaryArtistIds = list;
                Db.Update(c, sg, tx);
            }
        }
        // exactly the songs this call changed: a renamed title, the songs of a renamed artist, the songs a merge moved (not the artist's other songs: they did not change)
        tx.Commit();
        return new NormalizeApplyResult(updatedSongs, updatedArtists, mergedArtists, orphans, titleSongIds.ToList());
    }

    // ── Intro times ───────────────────────────────────────────────────────────

    /// <summary>What StoreEom did. Saved = the detected EOM was stored. Kept = the song already had an EOM (in the library or in the
    /// file's CART chunk) and nothing was replaced. Refused = the value could not be stored (Note says why).</summary>
    public sealed record EomStoreResult(string Outcome, string? Note = null)
    {
        public bool Saved => Outcome == "saved";
        public bool Kept => Outcome == "kept";
    }

    /// <summary>Save a detected EOM (segue point) for a song that has none: to the library and, for a WAV, to the SEG timer of its CART
    /// chunk. An EOM that already exists is NEVER replaced: not the library's, not one already in the file (that one is adopted into an
    /// empty library field instead). The library value is kept even if the file cannot be written; the Note says why.</summary>
    /// <param name="replace">Only when the user asked to re-analyse songs that already have an EOM: the detected value then replaces the
    /// library's and the file's. Without it nothing that exists is ever replaced.</param>
    public static EomStoreResult StoreEom(SqliteConnection c, Song row, int eomMs, bool writeCart, string musicFolder, bool replace = false)
    {
        if (!replace && row.SeguePointMs > 0) return new("kept");
        if (eomMs <= 0 || (row.DurationMs > 0 && eomMs > row.DurationMs)) return new("refused", "EOM is outside the song length");
        string? path = null; string? cartNote = null;
        if (writeCart && AudioFormats.IsWav(row.FilePath))   // an MP3 has no CART chunk: library only
        {
            var (target, why) = CartWriteTarget(c, row, musicFolder);
            path = target; cartNote = target is null ? why : null;
            if (path is not null)
            {
                try
                {
                    var parsed = RiffParser.ParseFile(path);
                    int inFile = parsed.Cart is { } cart && parsed.Fmt is { } fmt ? (cart.SegueMs(fmt.SampleRate) ?? 0) : 0;
                    if (inFile > 0 && !replace)
                    {
                        // the file already carries an EOM: keep it, and show it in the library if the library has none
                        if (row.DurationMs <= 0 || inFile <= row.DurationMs)
                            Db.Execute(c, "UPDATE songs SET segue_point_ms = @e WHERE id = @id AND (segue_point_ms IS NULL OR segue_point_ms <= 0)", new { e = inFile, id = row.Id });
                        return new("kept");
                    }
                }
                catch { path = null; cartNote = "the file's CART chunk could not be read, so it was left alone"; }   // when in doubt, never write into the file
            }
        }
        // look again right before touching anything: an EOM saved by someone else since the song was read is kept
        if (!replace && Db.Scalar(c, "SELECT 1 FROM songs WHERE id = @id AND segue_point_ms > 0", new { id = row.Id }) is not null) return new("kept");
        // 1. the file, only into an empty slot: a value that is already in the chunk is never replaced
        string? fileNote = cartNote;
        if (path is not null)
        {
            var (ok, detail) = RiffParser.WriteCartSegueMs(path, eomMs, onlyIfEmpty: !replace, seed: SeedFor(c, row));
            if (!ok && detail == RiffParser.TimerAlreadySet) return new("kept");   // the file's own EOM stays; the library is left as it is
            // replacing: the library must not move away from the file. A chunk that cannot be updated leaves both as they were.
            if (!ok && replace && !detail.Contains("no CART chunk")) return new("refused", "the file's CART chunk could not be updated, so the old EOM was left in place: " + detail);
            fileNote = ok ? null : detail;
        }
        // 2. the library, only into an empty field, even if the song was edited by someone else after it was read
        int changed = replace
            ? Db.Execute(c, "UPDATE songs SET segue_point_ms = @e WHERE id = @id", new { e = eomMs, id = row.Id })
            : Db.Execute(c, "UPDATE songs SET segue_point_ms = @e WHERE id = @id AND (segue_point_ms IS NULL OR segue_point_ms <= 0)", new { e = eomMs, id = row.Id });
        if (changed == 0) return new("kept");
        return new("saved", fileNote);
    }

    public sealed record IntroEntry(string SongId, int IntroMs);
    public sealed record IntroApplyResult(int Applied, int CartWrites, List<string> Errors);

    /// <summary>The file whose CART chunk may be rewritten for a song, or (null, reason): the basename
    /// fallback is only used when no other song has a file of the same name, and writes stay
    /// inside the music folder when one is configured.</summary>
    /// <summary>What a new CART chunk for this song is filled with.</summary>
    public static RiffParser.CartSeed SeedFor(SqliteConnection c, Song row)
    {
        var artist = Db.Scalar(c, "SELECT name FROM artists WHERE id = @id", new { id = row.ArtistId })?.ToString() ?? "";
        return new RiffParser.CartSeed(row.Title ?? "", artist, row.CutId ?? "", row.ReleaseYear, row.DurationMs, row.IntroDurationMs ?? 0, row.SeguePointMs);
    }

    public static (string? Path, string Reason) CartWriteTarget(SqliteConnection c, Song row, string musicFolder)
    {
        var stored = (row.FilePath ?? "").Trim();
        var path = AudioPaths.ResolveAudioFile(stored, musicFolder);
        if (path is null) return (null, "audio file not found");
        if (musicFolder.Length > 0 && !AudioPaths.IsUnder(path, musicFolder)) return (null, "file is outside the music folder");
        if (path != stored)
        {
            var baseName = AudioPaths.Basename(stored);
            var pattern = "%" + baseName.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            var others = Db.Rows(c, "SELECT file_path FROM songs WHERE id != @id AND file_path LIKE @p ESCAPE '\\'", new { id = row.Id, p = pattern });
            if (others.Any(o => string.Equals(AudioPaths.Basename(o[0]?.ToString()), baseName, StringComparison.OrdinalIgnoreCase)))
                return (null, $"several songs use a file named {baseName}");
        }
        return (path, "");
    }

    /// <summary>Write accepted intro times to the database and, when asked, to the CART chunk. With
    /// the CART write on, a song's value changes only if its file write succeeded.</summary>
    public IntroApplyResult ApplyIntros(Tenant t, IReadOnlyList<IntroEntry> entries, bool writeCart, string musicFolder, bool keepLibraryValueWhenCartFails = false)
    {
        int applied = 0, cartWrites = 0;
        var errors = new List<string>();
        using var c = _db.Open();
        foreach (var e in entries)
        {
            try
            {
                var row = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = e.SongId, g = t.GroupId });
                if (row is null) { errors.Add($"Song {e.SongId} not found"); continue; }
                var label = row.Title.Length > 0 ? row.Title : row.Id;
                if (e.IntroMs <= 0 || (row.DurationMs > 0 && e.IntroMs >= row.DurationMs)) { errors.Add($"{label}: intro {e.IntroMs} ms is outside the song length"); continue; }
                if (writeCart && AudioFormats.IsWav(row.FilePath))   // an MP3 has no CART chunk: its intro is stored in the library only
                {
                    var (path, why) = CartWriteTarget(c, row, musicFolder);
                    var tail = keepLibraryValueWhenCartFails ? " — saved in the library only" : " — not applied";
                    if (path is null) { errors.Add($"{label}: {why}{tail}"); if (!keepLibraryValueWhenCartFails) continue; }
                    else
                    {
                        var (ok, detail) = RiffParser.WriteCartIntroMs(path, e.IntroMs, SeedFor(c, row));
                        if (!ok) { errors.Add($"{label}: CART not written ({detail}){tail}"); if (!keepLibraryValueWhenCartFails) continue; }
                        else cartWrites++;
                    }
                }
                Db.Execute(c, "UPDATE songs SET intro_duration_ms = @i WHERE id = @id", new { i = e.IntroMs, id = row.Id });
                applied++;
            }
            catch (Exception ex) { errors.Add($"{e.SongId}: update failed ({ex.Message})"); }
        }
        return new IntroApplyResult(applied, cartWrites, errors);
    }
}
