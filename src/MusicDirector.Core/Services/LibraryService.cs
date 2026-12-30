using System.Globalization;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

/// <summary>Songs, artists, categories and events of the active group's library. Port of the
/// songs/artists/categories/events routers.</summary>
public sealed class LibraryService
{
    private readonly Db _db;
    public LibraryService(Db db) => _db = db;

    public static readonly string[] KeyRoots = { "C", "G", "D", "A", "E", "B", "F#", "Gb", "C#", "Db", "G#", "Ab", "D#", "Eb", "A#", "Bb", "F" };
    public static readonly HashSet<string> ValidKeys = new(KeyRoots.Concat(KeyRoots.Select(r => r + "m")));

    // ── Artists ───────────────────────────────────────────────────────────────

    public static string CleanArtistName(string? name) => string.Join(" ", (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static string ArtistNameKey(string? name) => CleanArtistName(name).ToLowerInvariant();

    public static Artist? FindArtistByName(SqliteConnection c, string name, string groupId, SqliteTransaction? tx = null)
    {
        var key = ArtistNameKey(name);
        if (key.Length == 0) return null;
        var cleaned = CleanArtistName(name);
        var hit = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE group_id = @g AND name = @n", new { g = groupId, n = cleaned }, tx);
        if (hit is not null) return hit;
        foreach (var a in Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g AND lower(trim(name)) = @n", new { g = groupId, n = cleaned.ToLowerInvariant() }, tx))
            if (ArtistNameKey(a.Name) == key) return a;
        if (key.Any(ch => ch > 127))
            foreach (var a in Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = groupId }, tx))
                if (ArtistNameKey(a.Name) == key) return a;
        return null;
    }

    public List<Artist> ListArtists(Tenant t)
    {
        using var c = _db.Open();
        return Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g ORDER BY name", new { g = t.GroupId });
    }

    public Artist CreateArtist(Tenant t, string name, List<string>? aliases = null, string notes = "")
    {
        var clean = CleanArtistName(name);
        if (clean.Length == 0) throw new DomainException("Artist name is required");
        using var c = _db.Open();
        var existing = FindArtistByName(c, clean, t.GroupId);
        if (existing is not null) return existing;
        var a = new Artist { GroupId = t.GroupId, Name = clean, Aliases = aliases ?? new(), Notes = notes };
        Db.Insert(c, a);
        return a;
    }

    public void UpdateArtist(Tenant t, Artist a)
    {
        using var c = _db.Open();
        var cur = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id AND group_id = @g", new { id = a.Id, g = t.GroupId }) ?? throw new NotFoundException("Artist not found");
        a.GroupId = cur.GroupId;
        Db.Update(c, a);
    }

    public void DeleteArtist(Tenant t, string artistId)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction(deferred: false);
        var cur = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id AND group_id = @g", new { id = artistId, g = t.GroupId }, tx) ?? throw new NotFoundException("Artist not found");
        var songs = Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE artist_id = @id", new { id = artistId }, tx);
        if (songs > 0) throw new DomainException($"Cannot delete this artist: still used by {songs} songs. Move or delete those first.");
        // nobody stays protected with an artist that no longer exists
        foreach (var other in Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }, tx).Where(a => a.LinkedArtistIds.Contains(artistId)))
        {
            other.LinkedArtistIds = other.LinkedArtistIds.Where(x => x != artistId).ToList();
            Db.Update(c, other, tx);
        }
        // ...and no song keeps an artist that no longer exists as a secondary artist
        foreach (var sg in Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND secondary_artist_ids LIKE @p", new { g = t.GroupId, p = "%" + artistId + "%" }, tx).Where(x => x.SecondaryArtistIds.Contains(artistId)))
        {
            sg.SecondaryArtistIds = sg.SecondaryArtistIds.Where(x => x != artistId).ToList();
            Db.Update(c, sg, tx);
        }
        Db.Execute(c, "DELETE FROM artists WHERE id = @id", new { id = cur.Id }, tx);
        tx.Commit();
    }

    /// <summary>Set the artists this one is protected with, as many as wanted (a band and its members, a solo act and its group).
    /// Links are two-way: the other artists' cards are updated to match, and artists no longer listed are unlinked.</summary>
    public Artist SetArtistLinks(Tenant t, string artistId, IEnumerable<string> linkIds)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction(deferred: false);   // take the write lock first: no snapshot conflict with another writer
        var all = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }, tx).ToDictionary(a => a.Id);
        var me = all.GetValueOrDefault(artistId) ?? throw new NotFoundException("Artist not found");
        var wanted = linkIds.Where(id => id != artistId && !string.IsNullOrEmpty(id)).Distinct().ToList();
        var unknown = wanted.Where(id => !all.ContainsKey(id)).ToList();
        if (unknown.Count > 0) throw new DomainException("One of the linked artists no longer exists. Reload the page and try again.");
        // links written one-way elsewhere (the web API, a merge) count too: an artist whose card lists this one is protected with it
        var before = me.LinkedArtistIds.Concat(all.Values.Where(o => o.LinkedArtistIds.Contains(artistId)).Select(o => o.Id)).ToHashSet();
        var after = wanted.ToHashSet();
        foreach (var id in after.Except(before)) { var o = all[id]; if (!o.LinkedArtistIds.Contains(artistId)) { o.LinkedArtistIds = o.LinkedArtistIds.Append(artistId).ToList(); Db.Update(c, o, tx); } }
        foreach (var id in before.Except(after)) { if (all.TryGetValue(id, out var o) && o.LinkedArtistIds.Contains(artistId)) { o.LinkedArtistIds = o.LinkedArtistIds.Where(x => x != artistId).ToList(); Db.Update(c, o, tx); } }
        me.LinkedArtistIds = wanted;
        Db.Update(c, me, tx);
        tx.Commit();
        return me;
    }

    // ── Categories ────────────────────────────────────────────────────────────

    public List<Category> ListCategories(Tenant t)
    {
        using var c = _db.Open();
        return Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g ORDER BY category_type, priority DESC, name", new { g = t.GroupId });
    }

    public Category CreateCategory(Tenant t, Category cat)
    {
        cat.GroupId = t.GroupId;
        if (cat.ShortCode.Length > 3) cat.ShortCode = cat.ShortCode[..3];
        using var c = _db.Open();
        Db.Insert(c, cat);
        return cat;
    }

    public void UpdateCategory(Tenant t, Category cat)
    {
        using var c = _db.Open();
        var cur = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE id = @id AND group_id = @g", new { id = cat.Id, g = t.GroupId }) ?? throw new NotFoundException("Category not found");
        cat.GroupId = cur.GroupId;
        Db.Update(c, cat);
    }

    public void DeleteCategory(Tenant t, string catId)
    {
        using var c = _db.Open();
        _ = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE id = @id AND group_id = @g", new { id = catId, g = t.GroupId }) ?? throw new NotFoundException("Category not found");
        var songs = Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE category_id = @id", new { id = catId });
        var positions = Db.ScalarLong(c, "SELECT COUNT(*) FROM clock_positions WHERE category_id = @id", new { id = catId });
        var parts = new List<string>();
        if (songs > 0) parts.Add($"{songs} songs");
        if (positions > 0) parts.Add($"{positions} clock positions");
        if (parts.Count > 0) throw new DomainException($"Cannot delete this category: still used by {string.Join(", ", parts)}. Move or delete those first.");
        Db.Execute(c, "DELETE FROM categories WHERE id = @id", new { id = catId });
    }

    /// <summary>Average duration (ms) of active songs per category.</summary>
    public Dictionary<string, int> CategoryStats(Tenant t)
    {
        using var c = _db.Open();
        return Db.Rows(c, "SELECT category_id, AVG(duration_ms) FROM songs WHERE group_id = @g AND is_active = 1 AND duration_ms > 0 GROUP BY category_id", new { g = t.GroupId })
            .Where(r => r[0] is not null)
            .ToDictionary(r => r[0]!.ToString()!, r => (int)Convert.ToDouble(r[1], CultureInfo.InvariantCulture));
    }

    public Dictionary<string, int> CategoryCounts(Tenant t)
    {
        using var c = _db.Open();
        return Db.Rows(c, "SELECT category_id, COUNT(*) FROM songs WHERE group_id = @g GROUP BY category_id", new { g = t.GroupId })
            .Where(r => r[0] is not null)
            .ToDictionary(r => r[0]!.ToString()!, r => Convert.ToInt32(r[1], CultureInfo.InvariantCulture));
    }

    public static string GetOrCreateUncategorized(SqliteConnection c, string groupId, SqliteTransaction? tx = null)
    {
        var cat = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND short_code = '??'", new { g = groupId }, tx);
        if (cat is not null) return cat.Id;
        cat = new Category
        {
            GroupId = groupId, Name = "Uncategorized", ShortCode = "??", Color = "#555566", RestPeriodMinutes = 9999,
            Priority = 0, IsActive = false, Notes = "Auto-created for imported songs awaiting category assignment",
        };
        Db.Insert(c, cat, tx);
        return cat.Id;
    }

    // ── Songs ─────────────────────────────────────────────────────────────────

    /// <summary>All songs of the library with Artist and Category attached, ordered by title.</summary>
    public List<Song> ListSongs(Tenant t, string? categoryId = null, string? artistId = null, bool activeOnly = false)
    {
        using var c = _db.Open();
        var sql = "SELECT * FROM songs WHERE group_id = @g";
        if (categoryId is not null) sql += " AND category_id = @cat";
        if (artistId is not null) sql += " AND artist_id = @art";
        if (activeOnly) sql += " AND is_active = 1";
        sql += " ORDER BY title";
        var songs = Db.Query<Song>(c, sql, new { g = t.GroupId, cat = categoryId ?? "", art = artistId ?? "" });
        Attach(c, t, songs);
        return songs;
    }

    public static void Attach(SqliteConnection c, Tenant t, List<Song> songs)
    {
        var artists = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id);
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(x => x.Id);
        foreach (var s in songs)
        {
            s.Artist = artists.GetValueOrDefault(s.ArtistId);
            s.Category = cats.GetValueOrDefault(s.CategoryId);
        }
    }

    public Song? GetSong(Tenant t, string songId)
    {
        using var c = _db.Open();
        var s = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId });
        if (s is not null) Attach(c, t, new List<Song> { s });
        return s;
    }

    private static void CheckBpm(int bpm)
    {
        if (!(bpm == 0 || (bpm >= 30 && bpm <= 300))) throw new DomainException("BPM must be 0 (unknown) or between 30 and 300.");
    }

    private static string CheckKey(string? key)
    {
        key = (key ?? "").Trim();
        if (key.Length > 0 && !ValidKeys.Contains(key)) throw new DomainException($"Unknown musical key \"{key}\". Use e.g. C, F#, Bb, Am or C#m.");
        return key;
    }

    private static Song? CutConflict(SqliteConnection c, Tenant t, string cutId, string? excludeId)
    {
        return Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND trim(cut_id) = @cut AND id != @ex", new { g = t.GroupId, cut = cutId.Trim(), ex = excludeId ?? "" });
    }

    /// <summary>A song (any group) using the same file, ignoring case, slash direction and padding.</summary>
    public static Song? FindSongByFilePath(SqliteConnection c, string filePath, string? excludeId = null, string? groupId = null, SqliteTransaction? tx = null)
    {
        var key = AudioPaths.NormalizePathKey(filePath);
        if (key.Length == 0) return null;
        var sql = "SELECT * FROM songs WHERE lower(replace(trim(file_path), '\\', '/')) = @k";
        if (groupId is not null) sql += " AND group_id = @g";
        if (excludeId is not null) sql += " AND id != @ex";
        return Db.QueryOne<Song>(c, sql, new { k = key, g = groupId ?? "", ex = excludeId ?? "" }, tx);
    }

    private static string? PathConflictMessage(SqliteConnection c, Tenant t, string filePath, string? excludeId)
    {
        var conflict = FindSongByFilePath(c, filePath, excludeId);
        if (conflict is null) return null;
        return conflict.GroupId == t.GroupId ? $"File path is already used by \"{conflict.Title}\"." : "File path is already used by another song.";
    }

    private static void CheckRefs(SqliteConnection c, Tenant t, string? artistId, string? categoryId)
    {
        if (!string.IsNullOrEmpty(artistId) && Db.Scalar(c, "SELECT 1 FROM artists WHERE id = @id AND group_id = @g", new { id = artistId, g = t.GroupId }) is null)
            throw new DomainException("Unknown artist");
        if (!string.IsNullOrEmpty(categoryId) && Db.Scalar(c, "SELECT 1 FROM categories WHERE id = @id AND group_id = @g", new { id = categoryId, g = t.GroupId }) is null)
            throw new DomainException("Unknown category");
    }

    /// <summary>Secondary artists must exist in this group; the main artist and repeats are dropped.</summary>
    private static List<string> CleanSecondaryArtists(SqliteConnection c, Tenant t, Song song, SqliteTransaction? tx = null)
    {
        var ids = song.SecondaryArtistIds.Where(a => !string.IsNullOrEmpty(a) && a != song.ArtistId).Distinct().ToList();
        if (ids.Count == 0) return ids;
        var known = Db.QueryIn<Artist>(c, "SELECT * FROM artists WHERE group_id = @g AND id IN ({IN})", ids, new { g = t.GroupId }, tx).Select(a => a.Id).ToHashSet();
        if (ids.Any(a => !known.Contains(a))) throw new DomainException("A secondary artist no longer exists. Re-open the song and choose again.");
        return ids;
    }

    public Song CreateSong(Tenant t, Song song)
    {
        CheckBpm(song.Bpm);
        song.Key = CheckKey(song.Key);
        song.CutId = (song.CutId ?? "").Trim();
        song.FilePath = (song.FilePath ?? "").Trim();
        if (string.IsNullOrWhiteSpace(song.Title)) throw new DomainException("Title is required.");
        if (string.IsNullOrEmpty(song.ArtistId)) throw new DomainException("Artist is required.");
        if (string.IsNullOrEmpty(song.CategoryId)) throw new DomainException("Category is required.");
        using var c = _db.Open();
        if (song.CutId.Length > 0 && CutConflict(c, t, song.CutId, null) is { } conflict)
            throw new DomainException($"Cut # {song.CutId} is already used by \"{conflict.Title}\".");
        if (song.FilePath.Length > 0 && PathConflictMessage(c, t, song.FilePath, null) is { } msg) throw new DomainException(msg);
        CheckRefs(c, t, song.ArtistId, song.CategoryId);
        song.SecondaryArtistIds = CleanSecondaryArtists(c, t, song);
        song.GroupId = t.GroupId;
        song.CreatedAt = song.UpdatedAt = DateTime.UtcNow;
        Db.Insert(c, song);
        return song;
    }

    /// <summary>Save an edited song. `original` is the row as loaded, so checks only run on
    /// fields that really changed (legacy duplicates never block other edits).</summary>
    public Song UpdateSong(Tenant t, Song song, Song original)
    {
        using var c = _db.Open();
        var cur = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = song.Id, g = t.GroupId }) ?? throw new NotFoundException("Song not found");
        CheckRefs(c, t, song.ArtistId != original.ArtistId ? song.ArtistId : null, song.CategoryId != original.CategoryId ? song.CategoryId : null);
        song.CutId = (song.CutId ?? "").Trim();
        if (song.CutId.Length > 0 && song.CutId != (original.CutId ?? "").Trim() && CutConflict(c, t, song.CutId, song.Id) is { } conflict)
            throw new DomainException($"Cut # {song.CutId} is already used by \"{conflict.Title}\".");
        song.FilePath = (song.FilePath ?? "").Trim();
        if (song.FilePath.Length > 0 && AudioPaths.NormalizePathKey(song.FilePath) != AudioPaths.NormalizePathKey(original.FilePath ?? "")
            && PathConflictMessage(c, t, song.FilePath, song.Id) is { } msg)
            throw new DomainException(msg);
        if (song.Bpm != original.Bpm) CheckBpm(song.Bpm);
        song.Key = (song.Key ?? "").Trim();
        if (song.Key != (original.Key ?? "")) CheckKey(song.Key);
        if (song.IntroDurationMs is < 0) throw new DomainException("Intro can't be negative.");
        if (string.IsNullOrWhiteSpace(song.Title)) throw new DomainException("Title is required.");
        song.GroupId = cur.GroupId;
        // a list left unchanged in the editor is taken fresh, so a bulk edit made meanwhile is not undone
        if (song.SecondaryArtistIds.SequenceEqual(original.SecondaryArtistIds)) song.SecondaryArtistIds = cur.SecondaryArtistIds.ToList();
        song.SecondaryArtistIds = CleanSecondaryArtists(c, t, song);
        // Fields the editor does not own are taken fresh from the database, so a form left open
        // can't overwrite BPM/key/intro that a background job set in the meantime
        if (song.Bpm == original.Bpm) { song.Bpm = cur.Bpm; song.Tempo = song.Tempo == original.Tempo ? cur.Tempo : song.Tempo; }
        if (song.Key == (original.Key ?? "")) song.Key = cur.Key;
        if (song.IntroDurationMs == original.IntroDurationMs) song.IntroDurationMs = cur.IntroDurationMs;
        if (song.SeguePointMs == original.SeguePointMs) song.SeguePointMs = cur.SeguePointMs;
        if (song.CategoryId == original.CategoryId) song.CategoryId = cur.CategoryId;
        song.PlayCountTotal = cur.PlayCountTotal;
        song.LastScheduledAt = cur.LastScheduledAt;
        song.UpdatedAt = DateTime.UtcNow;
        Db.Update(c, song);
        return song;
    }

    public void DeleteSong(Tenant t, string songId)
    {
        using var c = _db.Open();
        _ = Db.QueryOne<Song>(c, "SELECT id FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId }) ?? throw new NotFoundException("Song not found");
        using var tx = c.BeginTransaction();
        Db.Execute(c, "DELETE FROM air_extras WHERE song_id = @id", new { id = songId }, tx);
        Db.Execute(c, "DELETE FROM songs WHERE id = @id", new { id = songId }, tx);
        tx.Commit();
    }

    public int BulkAssignCategory(Tenant t, IEnumerable<string> songIds, string categoryId, bool? isActive = null)
    {
        using var c = _db.Open();
        var cat = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE id = @id AND group_id = @g", new { id = categoryId, g = t.GroupId }) ?? throw new NotFoundException("Category not found");
        using var tx = c.BeginTransaction();
        int updated = 0;
        var now = Db.FormatDateTime(DateTime.UtcNow);
        foreach (var id in songIds)
        {
            var active = isActive ?? (cat.ShortCode != "??" ? true : (bool?)null);
            var n = active is null
                ? Db.Execute(c, "UPDATE songs SET category_id = @cat, updated_at = @now WHERE id = @id AND group_id = @g", new { cat = categoryId, now, id, g = t.GroupId }, tx)
                : Db.Execute(c, "UPDATE songs SET category_id = @cat, is_active = @a, updated_at = @now WHERE id = @id AND group_id = @g", new { cat = categoryId, a = active.Value ? 1 : 0, now, id, g = t.GroupId }, tx);
            updated += n;
        }
        tx.Commit();
        return updated;
    }

    public int BulkSetActive(Tenant t, IEnumerable<string> songIds, bool isActive)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        int updated = 0;
        var now = Db.FormatDateTime(DateTime.UtcNow);
        foreach (var id in songIds)
            updated += Db.Execute(c, "UPDATE songs SET is_active = @a, updated_at = @now WHERE id = @id AND group_id = @g", new { a = isActive ? 1 : 0, now, id, g = t.GroupId }, tx);
        tx.Commit();
        return updated;
    }

    /// <summary>The fields a bulk edit can change. A null field is left alone; everything else is written to every selected song
    /// (a text field set to "" clears it).</summary>
    public sealed class BulkFields
    {
        public string? ArtistName, TitleFind, TitleReplace;
        public string? CategoryId, Album, Genre, Decade, Tempo, Mood, Key, Gender, Language, AutomationCategory, Notes;
        public int? ReleaseYear, Bpm, Energy, MaxPlaysPerDay, MinRestMinutes, PriorityOverride;
        public bool? IsActive, IsHoldback;
        public List<string>? Keywords, SoundCodes;   // replaces the song's list
        /// <summary>Names of existing artists; replaces each song's secondary artists (an empty list clears them).</summary>
        public List<string>? SecondaryArtistNames;

        public bool IsEmpty => ArtistName is null && TitleFind is null && CategoryId is null && Album is null && Genre is null && Decade is null && Tempo is null
            && Mood is null && Key is null && Gender is null && Language is null && AutomationCategory is null && Notes is null && ReleaseYear is null && Bpm is null
            && Energy is null && MaxPlaysPerDay is null && MinRestMinutes is null && PriorityOverride is null && IsActive is null && IsHoldback is null
            && Keywords is null && SoundCodes is null && SecondaryArtistNames is null;
    }

    public int BulkEditFields(Tenant t, IEnumerable<string> songIds, string? artistName, string? titleFind, string? titleReplace)
        => BulkApplyFields(t, songIds, new BulkFields { ArtistName = artistName, TitleFind = titleFind, TitleReplace = titleReplace });

    /// <summary>Apply the chosen fields to every song, all or nothing.</summary>
    public int BulkApplyFields(Tenant t, IEnumerable<string> songIds, BulkFields f)
    {
        bool doReplace = f.TitleFind is not null || f.TitleReplace is not null;
        if (doReplace && string.IsNullOrEmpty(f.TitleFind)) throw new DomainException("Enter the text to find in titles.");
        if (f.Bpm is int bpm) CheckBpm(bpm);
        if (f.Energy is int en && (en < 1 || en > 10)) throw new DomainException("Energy must be between 1 and 10.");
        if (f.ReleaseYear is int yr && yr != 0 && (yr < 1900 || yr > 2100)) throw new DomainException("Year must be between 1900 and 2100 (or 0 for none).");
        if ((f.MaxPlaysPerDay ?? 0) < 0 || (f.MinRestMinutes ?? 0) < 0 || (f.PriorityOverride ?? 0) < 0) throw new DomainException("Plays per day, rest minutes and priority cannot be negative.");
        string? musicalKey = f.Key is null ? null : CheckKey(f.Key);
        if (f.Tempo is not null && f.Tempo.Trim().Length == 0) throw new DomainException("Choose a tempo.");
        if (f.Mood is not null && f.Mood.Trim().Length == 0) throw new DomainException("Choose a mood.");
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        string? artistId = null;   // found or created for the first song that needs it, so a selection of unknown ids leaves no stray artist
        var name = CleanArtistName(f.ArtistName ?? "");
        if (f.ArtistName is not null && name.Length == 0) throw new DomainException("Enter the artist name.");
        Category? newCategory = null;
        if (f.CategoryId is not null)
            newCategory = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE id = @id AND group_id = @g", new { id = f.CategoryId, g = t.GroupId }, tx) ?? throw new NotFoundException("Category not found");
        List<string>? secondaryIds = null;
        if (f.SecondaryArtistNames is not null)
        {
            secondaryIds = new();
            foreach (var n in f.SecondaryArtistNames.Select(CleanArtistName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
                secondaryIds.Add((FindArtistByName(c, n, t.GroupId, tx) ?? throw new DomainException($"There is no artist named '{n}'. Add the artist first.")).Id);
        }
        int updated = 0;
        foreach (var id in songIds)
        {
            var song = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id, g = t.GroupId }, tx);
            if (song is null) continue;
            if (name.Length > 0 && artistId is null)
            {
                var artist = FindArtistByName(c, name, t.GroupId, tx);
                if (artist is null)
                {
                    artist = new Artist { GroupId = t.GroupId, Name = name };
                    Db.Insert(c, artist, tx);
                }
                artistId = artist.Id;
            }
            if (artistId is not null) song.ArtistId = artistId;
            if (doReplace)
            {
                song.Title = (song.Title ?? "").Replace(f.TitleFind!, f.TitleReplace ?? "").Trim();
                if (song.Title.Length == 0) throw new DomainException("That replacement would leave a song without a title. Nothing was changed.");
            }
            if (newCategory is not null)
            {
                song.CategoryId = newCategory.Id;
                // like "assign category": a song that gets a real category becomes active unless Active was chosen explicitly
                if (f.IsActive is null && newCategory.ShortCode != "??") song.IsActive = true;
            }
            if (f.Album is not null) song.Album = f.Album.Trim();
            if (f.Genre is not null) song.Genre = f.Genre.Trim();
            if (f.Decade is not null) song.Decade = f.Decade.Trim();
            if (f.Tempo is not null) song.Tempo = f.Tempo;
            if (f.Mood is not null) song.Mood = f.Mood;
            if (musicalKey is not null) song.Key = musicalKey;
            if (f.Gender is not null) song.Gender = f.Gender;
            if (f.Language is not null) song.Language = f.Language.Trim();
            if (f.AutomationCategory is not null) song.AutomationCategory = f.AutomationCategory.Trim();
            if (f.Notes is not null) song.Notes = f.Notes;
            if (f.ReleaseYear is int y) song.ReleaseYear = y;
            if (f.Bpm is int b) song.Bpm = b;
            if (f.Energy is int e) song.Energy = e;
            if (f.MaxPlaysPerDay is int mp) song.MaxPlaysPerDay = mp;
            if (f.MinRestMinutes is int mr) song.MinRestMinutes = mr;
            if (f.PriorityOverride is int po) song.PriorityOverride = po;
            if (f.IsActive is bool ia) song.IsActive = ia;
            if (f.IsHoldback is bool ih) song.IsHoldback = ih;
            if (f.Keywords is not null) song.Keywords = f.Keywords.ToList();
            if (f.SoundCodes is not null) song.SoundCodes = f.SoundCodes.ToList();
            if (secondaryIds is not null) song.SecondaryArtistIds = secondaryIds.Where(a => a != song.ArtistId).ToList();
            song.UpdatedAt = DateTime.UtcNow;
            Db.Update(c, song, tx);
            updated++;
        }
        tx.Commit();
        return updated;
    }

    /// <summary>One play of a song. Unscheduled: it aired without being scheduled (from the as-played log, or put in by hand).</summary>
    public sealed record PlayRow(DateOnly Date, DateTime? Time, bool Unscheduled = false);

    public List<PlayRow> SongPlays(Tenant t, string songId)
    {
        using var c = _db.Open();
        var plays = Db.Rows(c, "SELECT l.schedule_date, COALESCE(e.played_at, e.scheduled_time) FROM schedule_entries e JOIN schedule_logs l ON e.log_id = l.id WHERE e.song_id = @s AND l.station_id = @st AND COALESCE(e.air_status, '') <> 'missed' ORDER BY l.schedule_date, e.position",
                new { s = songId, st = t.StationId })
            .Select(r => new PlayRow(Db.ParseDate(r[0]) ?? default, Db.ParseDateTime(r[1]))).ToList();
        foreach (var r in Db.Rows(c, "SELECT played_at FROM air_extras WHERE song_id = @s AND station_id = @st ORDER BY played_at", new { s = songId, st = t.StationId }))
            if (Db.ParseDateTime(r[0]) is { } at) plays.Add(new PlayRow(DateOnly.FromDateTime(at), at, true));
        return plays.OrderBy(p => p.Date).ThenBy(p => p.Time).ToList();
    }

    public sealed record FindPathsResult(int Scanned, int Found, int Updated, int Ambiguous, int Conflicts);

    public const int FindPathsMaxFiles = 500_000;

    /// <summary>Scan a folder inside the music folder for WAV files and fix missing/broken file
    /// paths by basename, then by cut id (DA1234 -> SP1234.WAV), then by title.</summary>
    public FindPathsResult FindPaths(Tenant t, string root, string musicFolder)
    {
        if (string.IsNullOrEmpty(musicFolder) || !Directory.Exists(musicFolder))
            throw new DomainException("Set the music folder in Settings before searching for files.");
        root = string.IsNullOrWhiteSpace(root) ? musicFolder : root.Trim();
        if (!AudioPaths.IsUnder(root, musicFolder)) throw new DomainException("The search folder must be inside the configured music folder.");
        if (!Directory.Exists(root)) throw new NotFoundException("Directory not found.");

        var wavMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        int seen = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        foreach (var f in Directory.EnumerateFiles(root, "*.*", opts))
        {
            if (!AudioFormats.IsSupported(f)) continue;
            var name = Path.GetFileName(f);
            if (!wavMap.TryGetValue(name, out var l)) wavMap[name] = l = new List<string>();
            l.Add(f);
            if (++seen >= FindPathsMaxFiles) break;
        }
        int scanned = wavMap.Values.Sum(v => v.Count);
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? Lookup(string name)
        {
            if (!wavMap.TryGetValue(name, out var paths)) return null;
            if (paths.Count > 1) { ambiguous.Add(name); return null; }
            return paths[0];
        }

        using var c = _db.Open();
        var songs = Db.Query<Song>(c, "SELECT * FROM songs");
        var held = new Dictionary<string, string>();
        foreach (var s in songs) if (s.FilePath.Length > 0) held.TryAdd(AudioPaths.NormalizePathKey(s.FilePath), s.Id);
        string RealKey(string p) => AudioPaths.NormalizePathKey(Path.GetFullPath(p));
        var claims = new Dictionary<string, List<Song>>();
        foreach (var song in songs)
        {
            var resolved = song.FilePath.Length > 0 ? AudioPaths.ResolveAudioFile(song.FilePath, musicFolder) : null;
            if (resolved is not null) { held.TryAdd(RealKey(resolved), song.Id); continue; }
            if (song.GroupId != t.GroupId) continue;
            string? candidate = null;
            if (song.FilePath.Length > 0)
            {
                var b = AudioPaths.Basename(song.FilePath);
                if (b.Length > 0) candidate = Lookup(b);
            }
            if (candidate is null && song.CutId.Trim().Length > 2 && song.CutId.Trim().StartsWith("DA", StringComparison.OrdinalIgnoreCase))
                candidate = Lookup("SP" + song.CutId.Trim()[2..] + ".wav");
            if (candidate is null && song.Title.Trim().Length > 0) candidate = Lookup(song.Title.Trim() + ".wav");
            if (candidate is not null)
            {
                if (!claims.TryGetValue(candidate, out var l)) claims[candidate] = l = new List<Song>();
                l.Add(song);
            }
        }
        int found = 0, updated = 0, conflicts = 0;
        using var tx = c.BeginTransaction();
        foreach (var (candidate, claimants) in claims)
        {
            string? owner = held.GetValueOrDefault(AudioPaths.NormalizePathKey(candidate)) ?? held.GetValueOrDefault(RealKey(candidate));
            if (claimants.Count > 1 || (owner is not null && owner != claimants[0].Id)) { conflicts += claimants.Count; continue; }
            found++;
            var song = claimants[0];
            if (song.FilePath != candidate)
            {
                Db.Execute(c, "UPDATE songs SET file_path = @p, updated_at = @now WHERE id = @id", new { p = candidate, now = Db.FormatDateTime(DateTime.UtcNow), id = song.Id }, tx);
                updated++;
            }
        }
        tx.Commit();
        return new FindPathsResult(scanned, found, updated, ambiguous.Count, conflicts);
    }

    // ── Events ────────────────────────────────────────────────────────────────

    public List<Event> ListEvents(Tenant t, string? eventType = null, bool activeOnly = false)
    {
        using var c = _db.Open();
        var sql = "SELECT * FROM events WHERE group_id = @g";
        if (eventType is not null) sql += " AND event_type = @et";
        if (activeOnly) sql += " AND is_active = 1";
        sql += " ORDER BY event_type, event_id";
        return Db.Query<Event>(c, sql, new { g = t.GroupId, et = eventType ?? "" });
    }

    public Event? LookupEvent(Tenant t, string eventId)
    {
        using var c = _db.Open();
        return Db.QueryOne<Event>(c, "SELECT * FROM events WHERE group_id = @g AND event_id = @e", new { g = t.GroupId, e = eventId });
    }

    public static string NextEventId(SqliteConnection c, string groupId, string eventType)
    {
        var prefix = EventTypes.Prefixes.GetValueOrDefault(eventType, "EV");
        var nums = Db.Rows(c, "SELECT event_id FROM events WHERE group_id = @g AND event_id LIKE @p", new { g = groupId, p = prefix + "%" })
            .Select(r => r[0]!.ToString()![prefix.Length..])
            .Where(s => s.Length > 0 && s.All(char.IsAsciiDigit))
            .Select(int.Parse).ToList();
        return $"{prefix}{(nums.Count == 0 ? 0 : nums.Max()) + 1:0000}";
    }

    public Event CreateEvent(Tenant t, Event ev)
    {
        using var c = _db.Open();
        var eid = (ev.EventId ?? "").Trim();
        if (eid.Length == 0) eid = NextEventId(c, t.GroupId, ev.EventType);
        if (Db.Scalar(c, "SELECT 1 FROM events WHERE group_id = @g AND event_id = @e", new { g = t.GroupId, e = eid }) is not null)
            throw new DomainException($"Event ID '{eid}' is already in use");
        ev.EventId = eid;
        ev.GroupId = t.GroupId;
        Db.Insert(c, ev);
        return ev;
    }

    public void UpdateEvent(Tenant t, Event ev)
    {
        using var c = _db.Open();
        var cur = Db.QueryOne<Event>(c, "SELECT * FROM events WHERE id = @id AND group_id = @g", new { id = ev.Id, g = t.GroupId }) ?? throw new NotFoundException("Event not found");
        if (ev.EventId != cur.EventId && Db.Scalar(c, "SELECT 1 FROM events WHERE group_id = @g AND event_id = @e", new { g = t.GroupId, e = ev.EventId }) is not null)
            throw new DomainException($"Event ID '{ev.EventId}' is already in use");
        ev.GroupId = cur.GroupId;
        Db.Update(c, ev);
    }

    public void DeleteEvent(Tenant t, string id)
    {
        using var c = _db.Open();
        _ = Db.QueryOne<Event>(c, "SELECT id FROM events WHERE id = @id AND group_id = @g", new { id, g = t.GroupId }) ?? throw new NotFoundException("Event not found");
        Db.Execute(c, "DELETE FROM events WHERE id = @id", new { id });
    }
}
