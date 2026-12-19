using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

/// <summary>Import WAV files: parse CART/SCOT metadata, then create Song and Artist rows. Port of
/// the import router plus the file-naming rules the web page applied client side.</summary>
public sealed class ImportService
{
    private readonly Db _db;
    public ImportService(Db db) => _db = db;

    /// <summary>A scanned file the user reviews before importing.</summary>
    public sealed class ScannedRow
    {
        public string FilePath { get; set; } = "";       // where the file is on this machine
        public string FileName { get; set; } = "";
        public string Title { get; set; } = "";
        public string ArtistName { get; set; } = "";
        public string CutId { get; set; } = "";
        public string AutomationCategory { get; set; } = "";
        public string CategoryHint { get; set; } = "";
        public string OutCue { get; set; } = "";
        public int DurationMs { get; set; }
        public int IntroMs { get; set; }
        public int SegueMs { get; set; }
        public int ReleaseYear { get; set; }
        public int SampleRate { get; set; } = 44100;
        public int BitsPerSample { get; set; } = 16;
        public int NumChannels { get; set; } = 2;
        public List<string> ChunksFound { get; set; } = new();
        public List<string> ParseErrors { get; set; } = new();
        public RiffParser.ParsedAudioFile? Raw { get; set; }
        // Editable before import
        public string? CategoryId { get; set; }
        public string Album { get; set; } = "";
        public string Genre { get; set; } = "";
        public int Bpm { get; set; }
        public string Tempo { get; set; } = "medium";
        public int Energy { get; set; } = 5;
        public string Mood { get; set; } = "neutral";
        public string Gender { get; set; } = "";
        public string Decade { get; set; } = "";
        public List<string> SoundCodes { get; set; } = new();
        public string Notes { get; set; } = "";
        public bool Selected { get; set; } = true;
        /// <summary>Import as inactive even with a category (a watched folder keeps the song out of the scheduler until its analysis is done).</summary>
        public bool HoldInactive { get; set; }
        public bool HasError => ParseErrors.Count > 0;
        // MP3 only: which fields the ID3 tags supplied (those are never overwritten by the file name)
        public bool IsMp3 { get; set; }
        /// <summary>Title, artist and album missing from the file's own data are read from its file name by the chosen pattern.</summary>
        public bool UsesFilenamePattern { get; set; }
        public bool TagHasTitle { get; set; }
        public bool TagHasArtist { get; set; }
        public bool TagHasAlbum { get; set; }
    }

    public const string NoArtistNote = "No artist in the ID3 tags or the file name.";

    private static readonly Regex ThreeChar = new("^[A-Za-z0-9]{3}$", RegexOptions.Compiled);
    private static readonly Regex SpCart = new(@"^sp(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The nearest ancestor folder whose name is exactly three letters/digits (the
    /// station's automation category folder), or "".</summary>
    public static string ExtractAutoCat(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 2; i >= 0; i--)
            if (ThreeChar.IsMatch(parts[i]) && !parts[i].Equals("mp3", StringComparison.OrdinalIgnoreCase) && !parts[i].Equals("wav", StringComparison.OrdinalIgnoreCase)) return parts[i];
        return "";
    }

    /// <summary>Station naming rules: a 3-character folder gives the automation category; a cart file
    /// named SP + digits (SP1179.WAV) gets cut id "DA" + digits ("Spice Girls.wav" is left alone).</summary>
    public static (string AutomationCategory, string CutId) ApplyNamingRules(string fileName, string fullPath, string categoryHint, string embeddedCutId)
    {
        var auto = ExtractAutoCat(fullPath);
        if (auto.Length == 0) auto = categoryHint ?? "";
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var sp = SpCart.Match(stem);
        var embedded = (embeddedCutId ?? "").Trim();
        var cutId = embedded;
        if (sp.Success) cutId = embedded.StartsWith("DA", StringComparison.OrdinalIgnoreCase) ? embedded : "DA" + (embedded.Length > 0 ? embedded : sp.Groups[1].Value);
        return (auto, cutId);
    }

    public ScannedRow Scan(string path, FilenamePattern pattern = FilenamePattern.ArtistTitle)
    {
        var row = new ScannedRow { FilePath = path, FileName = Path.GetFileName(path) };
        if (AudioFormats.IsMp3(path)) return ScanMp3(row, path, pattern);
        try
        {
            var parsed = RiffParser.ParseFile(path);
            row.Raw = parsed;
            row.Title = parsed.Title; row.ArtistName = parsed.Artist; row.CategoryHint = parsed.CategoryHint; row.OutCue = parsed.OutCue;
            row.DurationMs = parsed.DurationMs; row.IntroMs = parsed.IntroMs; row.SegueMs = parsed.SegueMs; row.ReleaseYear = parsed.ReleaseYear;
            row.SampleRate = parsed.Fmt?.SampleRate ?? 44100; row.BitsPerSample = parsed.Fmt?.BitsPerSample ?? 16; row.NumChannels = parsed.Fmt?.NumChannels ?? 2;
            row.ChunksFound = parsed.ChunksFound; row.ParseErrors = parsed.ParseErrors;
            var (auto, cut) = ApplyNamingRules(row.FileName, path, parsed.CategoryHint, parsed.CutId);
            row.AutomationCategory = auto; row.CutId = cut;
            // title / artist the cart or INFO data carries win; anything missing is read from the file name
            // the parser already falls back to the file name when a WAV has no title, so a title equal to it counts as none
            row.UsesFilenamePattern = true;
            row.TagHasTitle = row.Title.Length > 0 && !row.Title.Equals(Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase);
            row.TagHasArtist = row.ArtistName.Length > 0; row.TagHasAlbum = row.Album.Length > 0;
            ApplyFilenamePattern(row, pattern);
        }
        catch (Exception e)
        {
            row.Title = Path.GetFileNameWithoutExtension(path);
            row.ParseErrors = new List<string> { "Could not read this file: " + e.Message };
        }
        return row;
    }

    /// <summary>MP3: title, artist, album, genre, year and BPM come from the ID3 tags; whatever the tags lack
    /// is read from the file name by the chosen pattern. Length comes from the decoder the player uses.
    /// There is no cart data in an MP3, so intro and EOM start empty (set them in the song editor).</summary>
    private static ScannedRow ScanMp3(ScannedRow row, string path, FilenamePattern pattern)
    {
        row.IsMp3 = true; row.UsesFilenamePattern = true;
        row.ChunksFound = new List<string> { "MP3" };
        try
        {
            var tag = AudioTags.Read(path);
            row.TagHasTitle = tag.Title.Length > 0; row.TagHasArtist = tag.Artist.Length > 0; row.TagHasAlbum = tag.Album.Length > 0;
            row.Title = tag.Title; row.ArtistName = tag.Artist; row.Album = tag.Album; row.Genre = tag.Genre; row.ReleaseYear = tag.Year;
            if (tag.Bpm > 0) { row.Bpm = tag.Bpm; row.Tempo = BpmDetector.TempoLabel(tag.Bpm); }
            row.DurationMs = tag.DurationMs; row.SampleRate = tag.SampleRate > 0 ? tag.SampleRate : 44100;
            row.NumChannels = tag.Channels > 0 ? tag.Channels : 2; row.BitsPerSample = 16;
            row.ChunksFound.Add(tag.TagTypes);
            // the tag reader estimates a variable-bitrate length; the decoder knows it exactly
            if (AudioDecoder.Duration(path) is { } exact && exact.TotalMilliseconds > 0) row.DurationMs = (int)exact.TotalMilliseconds;
        }
        catch (Exception e)
        {
            row.ParseErrors.Add("Could not read this MP3: " + e.Message);
            var d = AudioDecoder.Duration(path);
            if (d is { } ts) row.DurationMs = (int)ts.TotalMilliseconds;
        }
        var (auto, cut) = ApplyNamingRules(row.FileName, path, "", "");
        row.AutomationCategory = auto; row.CutId = cut;
        ApplyFilenamePattern(row, pattern);
        if (row.DurationMs <= 0) row.ParseErrors.Add("The file reports no length; it may be damaged.");
        return row;
    }

    /// <summary>Fill an MP3 row's missing title, artist and album from its file name. Tag values always win.
    /// Safe to call again when the user picks another pattern.</summary>
    public static void ApplyFilenamePattern(ScannedRow row, FilenamePattern pattern)
    {
        if (!row.UsesFilenamePattern) return;
        var stem = Path.GetFileNameWithoutExtension(row.FileName);
        if (!row.IsMp3)
        {
            // Station WAVs (IDs, sweepers, jingles) are named in many ways: a file that carries its own title is left alone,
            // and a name that does not split stays exactly as it was (the raw file name, no clean-up).
            if (row.TagHasTitle) { row.ParseErrors.RemoveAll(e => e == NoArtistNote); return; }
            var split = FilenameParser.Parse(stem, pattern);
            var did = split.Artist.Length > 0 || split.Album.Length > 0;
            row.Title = did && split.Title.Length > 0 ? split.Title : stem;
            if (!row.TagHasArtist) row.ArtistName = did ? split.Artist : "";
            if (!row.TagHasAlbum) row.Album = did ? split.Album : "";
            row.ParseErrors.RemoveAll(e => e == NoArtistNote);
            return;
        }
        var parts = FilenameParser.Parse(stem, pattern);
        string stemTitle = FilenameParser.Clean(stem);
        row.Title = row.TagHasTitle ? row.Title : (parts.Title.Length > 0 ? parts.Title : stemTitle);
        if (!row.TagHasArtist) row.ArtistName = parts.Artist;
        if (!row.TagHasAlbum) row.Album = parts.Album;
        row.ParseErrors.RemoveAll(e => e == NoArtistNote);
        // an MP3 should carry an artist; station WAVs (carts, jingles, spots) often have none and are not flagged for it
        if (row.IsMp3 && row.ArtistName.Length == 0) row.ParseErrors.Add(NoArtistNote);
    }

    /// <param name="ExistingSongId">Set when the row was refused because this file is already a song in the library (it can be updated from the file instead).</param>
    public sealed record ImportResult(string FileName, string? SongId, string? ArtistId, bool ArtistCreated, string? Error, string? ExistingSongId = null);

    /// <summary>Save the rows. Each row is its own transaction, so one failure never undoes the
    /// others. Songs without a category go to the "??" category inactive.</summary>
    public List<ImportResult> Confirm(Tenant t, IEnumerable<ScannedRow> rows)
    {
        var results = new List<ImportResult>();
        using var c = _db.Open();
        foreach (var r in rows)
        {
            try
            {
                using var tx = c.BeginTransaction(deferred: false);   // the "already in the library" check and the insert are one step, even with two copies of the program watching the same folder
                var res = ImportOne(c, tx, t, r);
                tx.Commit();
                results.Add(res);
            }
            catch (SqliteException) { results.Add(new ImportResult(r.FileName, null, null, false, "Duplicate or invalid record")); }
            catch (Exception e) { results.Add(new ImportResult(r.FileName, null, null, false, "Could not save this song: " + e.Message)); }
        }
        return results;
    }

    /// <summary>For rows whose file is already a song: refresh that song's title, artist, album, year and (when it has none) cut number from the
    /// file, leaving category, markers, rotation settings and history alone. Each row is its own transaction.</summary>
    public List<ImportResult> UpdateExisting(Tenant t, IEnumerable<ScannedRow> rows)
    {
        var results = new List<ImportResult>();
        using var c = _db.Open();
        foreach (var r in rows)
        {
            try
            {
                using var tx = c.BeginTransaction(deferred: false);
                var path = (r.FilePath ?? "").Trim();
                var song = path.Length == 0 ? null : LibraryService.FindSongByFilePath(c, path, groupId: t.GroupId, tx: tx);
                if (song is null) { results.Add(new ImportResult(r.FileName, null, null, false, "This file is not in the library")); continue; }
                bool artistCreated = false;
                // only what the file itself says (tags, CART/SCOT) or what was typed on the row; a guess from the file name never replaces a library value
                if (r.TagHasTitle && r.Title.Trim().Length > 0) song.Title = r.Title.Trim();
                if (r.TagHasArtist && LibraryService.CleanArtistName(r.ArtistName).Length > 0)
                {
                    var artist = LibraryService.FindArtistByName(c, r.ArtistName, t.GroupId, tx);
                    if (artist is null) { artist = new Artist { GroupId = t.GroupId, Name = LibraryService.CleanArtistName(r.ArtistName) }; Db.Insert(c, artist, tx); artistCreated = true; }
                    song.ArtistId = artist.Id;
                }
                if (r.TagHasAlbum && (r.Album ?? "").Trim().Length > 0) song.Album = r.Album!.Trim();
                if (r.ReleaseYear > 0) song.ReleaseYear = r.ReleaseYear;
                var cut = (r.CutId ?? "").Trim();
                if (cut.Length > 0 && string.IsNullOrWhiteSpace(song.CutId)
                    && Db.Scalar(c, "SELECT 1 FROM songs WHERE group_id = @g AND trim(cut_id) = @cut AND id != @id", new { g = t.GroupId, cut, id = song.Id }, tx) is null)
                    song.CutId = cut;
                song.UpdatedAt = DateTime.UtcNow;
                Db.Update(c, song, tx);
                tx.Commit();
                results.Add(new ImportResult(r.FileName, song.Id, song.ArtistId, artistCreated, null));
            }
            catch (Exception e) { results.Add(new ImportResult(r.FileName, null, null, false, "Could not update this song: " + e.Message)); }
        }
        return results;
    }

    private static ImportResult ImportOne(SqliteConnection c, SqliteTransaction tx, Tenant t, ScannedRow r)
    {
        var cutId = (r.CutId ?? "").Trim();
        var filePath = (r.FilePath ?? "").Trim();
        if (r.DurationMs <= 0 && filePath.Length > 0) return new ImportResult(r.FileName, null, null, false, "The file has no readable length (damaged or not audio)");
        if (!string.IsNullOrEmpty(r.CategoryId) && Db.Scalar(c, "SELECT 1 FROM categories WHERE id = @id AND group_id = @g", new { id = r.CategoryId, g = t.GroupId }, tx) is null)
            return new ImportResult(r.FileName, null, null, false, "Unknown category");
        if (filePath.Length > 0)
        {
            var existing = LibraryService.FindSongByFilePath(c, filePath, tx: tx);
            if (existing is not null)
                return new ImportResult(r.FileName, null, null, false, existing.GroupId == t.GroupId ? $"Already in the library as \"{existing.Title}\"" : "File path is already used by another song", existing.GroupId == t.GroupId ? existing.Id : null);
        }
        if (cutId.Length > 0)
        {
            var existing = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND trim(cut_id) = @cut", new { g = t.GroupId, cut = cutId }, tx);
            if (existing is not null) return new ImportResult(r.FileName, null, null, false, $"Cut # {cutId} already exists ({existing.Title})");
        }
        bool artistCreated = false;
        string? artistId = null;
        if (LibraryService.CleanArtistName(r.ArtistName).Length > 0)
        {
            var artist = LibraryService.FindArtistByName(c, r.ArtistName, t.GroupId, tx);
            if (artist is null)
            {
                artist = new Artist { GroupId = t.GroupId, Name = LibraryService.CleanArtistName(r.ArtistName) };
                Db.Insert(c, artist, tx);
                artistCreated = true;
            }
            artistId = artist.Id;
        }
        if (artistId is null)
        {
            var unknown = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE group_id = @g AND name = 'Unknown Artist'", new { g = t.GroupId }, tx);
            if (unknown is null) { unknown = new Artist { GroupId = t.GroupId, Name = "Unknown Artist" }; Db.Insert(c, unknown, tx); }
            artistId = unknown.Id;
        }
        var song = new Song
        {
            GroupId = t.GroupId, Title = r.Title.Length > 0 ? r.Title : r.FileName, ArtistId = artistId,
            CategoryId = string.IsNullOrEmpty(r.CategoryId) ? LibraryService.GetOrCreateUncategorized(c, t.GroupId, tx) : r.CategoryId,
            CutId = cutId, AutomationCategory = r.AutomationCategory ?? "", FilePath = filePath, Album = r.Album ?? "",
            DurationMs = r.DurationMs, IntroDurationMs = r.IntroMs > 0 ? r.IntroMs : null, SeguePointMs = r.SegueMs,
            ReleaseYear = r.ReleaseYear, Genre = r.Genre ?? "", Notes = r.Notes ?? "", IsActive = !string.IsNullOrEmpty(r.CategoryId) && !r.HoldInactive,
            Bpm = r.Bpm, Tempo = r.Tempo, Energy = r.Energy, Mood = r.Mood, Gender = r.Gender ?? "", Decade = r.Decade ?? "", SoundCodes = r.SoundCodes ?? new(),
        };
        Db.Insert(c, song, tx);
        return new ImportResult(r.FileName, song.Id, artistId, artistCreated, null);
    }

    /// <summary>Detect BPM for freshly imported songs with files; each result is saved on its own.</summary>
    public void DetectBpmForSongs(Tenant t, IEnumerable<(string SongId, string FilePath)> work, string musicFolder, CancellationToken ct)
    {
        foreach (var (songId, filePath) in work)
        {
            if (ct.IsCancellationRequested) return;
            var path = AudioPaths.ResolveAudioFile(filePath, musicFolder);
            if (path is null) continue;
            var bpm = BpmDetector.Detect(path);
            if (bpm is null) continue;
            using var c = _db.Open();
            Db.Execute(c, "UPDATE songs SET bpm = @b, tempo = @t WHERE id = @id AND group_id = @g", new { b = bpm.Value, t = BpmDetector.TempoLabel(bpm.Value), id = songId, g = t.GroupId });
        }
    }
}
