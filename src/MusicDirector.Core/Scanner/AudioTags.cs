namespace MusicDirector.Core.Scanner;

/// <summary>The audio file types Music Director imports and plays.</summary>
public static class AudioFormats
{
    public static readonly string[] Extensions = { ".wav", ".mp3" };
    /// <summary>A WAV or MP3 that is a real file name: macOS AppleDouble stubs (._Song.mp3) are not audio.</summary>
    public static bool IsSupported(string? path) =>
        Extensions.Any(e => (path ?? "").EndsWith(e, StringComparison.OrdinalIgnoreCase)) && !Path.GetFileName(path!).StartsWith("._", StringComparison.Ordinal);
    public static bool IsWav(string? path) => (path ?? "").EndsWith(".wav", StringComparison.OrdinalIgnoreCase);
    public static bool IsMp3(string? path) => (path ?? "").EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);

    /// <summary>All supported files under a folder, recursively.</summary>
    public static IEnumerable<string> EnumerateIn(string folder) =>
        Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories).Where(IsSupported)
            .Where(f => { try { return !File.GetAttributes(f).HasFlag(FileAttributes.Hidden); } catch { return true; } });
}

/// <summary>What an MP3's ID3 tags and stream header say about it.</summary>
public sealed class AudioTagInfo
{
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string Genre { get; init; } = "";
    public int Year { get; init; }
    public int Bpm { get; init; }
    public string Comment { get; init; } = "";
    public int DurationMs { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitrateKbps { get; init; }
    public string TagTypes { get; init; } = "";
}

/// <summary>What WriteTags did: Ok false = the file could not be written (Detail says why); Changed = the file's tags were rewritten (an agreeing file is left alone).</summary>
public sealed record TagWriteResult(bool Ok, bool Changed, string Detail);

/// <summary>One ID3 field that differs: the tag's value ("" = none) and the library's.</summary>
public sealed record TagDiff(string Field, string FileValue, string LibraryValue);

public static class AudioTags
{
    // TagLib's ID3v2 version is a static setting: it is changed only while this lock is held and is always put back
    private static readonly object WriteLock = new();

    /// <summary>
    /// Bring an MP3's ID3 tags in line with the library: title, artist, album, genre, release year and BPM (the fields the importer reads). The tag is written as ID3v2.3;
    /// an ID3v1 tag the file already has is updated too, none is added; every other frame (cover art, comments, ReplayGain, TXXX ...) and the audio are untouched.
    /// A file whose tags already agree is not written, so its modified time stays. An empty library value never blanks a tag that has one
    /// (with <paramref name="onlyIfEmpty"/> no tag that already has a value is replaced). <paramref name="dryRun"/> only reports what would change.
    /// </summary>
    public static TagWriteResult WriteTags(string path, string title, string artist, string album, string genre, int year, int bpm, bool onlyIfEmpty = false, bool dryRun = false)
    {
        lock (WriteLock)
        {
            var oldVersion = TagLib.Id3v2.Tag.DefaultVersion; var oldForce = TagLib.Id3v2.Tag.ForceDefaultVersion;
            try
            {
                TagLib.Id3v2.Tag.DefaultVersion = 3; TagLib.Id3v2.Tag.ForceDefaultVersion = true;
                using var f = TagLib.File.Create(path);
                var changed = Diffs(f, title, artist, album, genre, year, bpm, onlyIfEmpty).Select(d => d.Field).ToList();
                bool wTitle = changed.Contains("title"), wArtist = changed.Contains("artist"), wAlbum = changed.Contains("album"), wGenre = changed.Contains("genre"), wYear = changed.Contains("year"), wBpm = changed.Contains("BPM");
                if (changed.Count == 0) return new(true, false, "tags already agree");
                if (dryRun) return new(true, true, "would change " + string.Join(", ", changed));

                var v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                // TagLib shows an empty ID3v1 tag on every MP3 and would write it on save: only a v1 tag that is really on disk is touched, none is added
                bool hadV1 = f.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v1);
                var v1 = hadV1 ? f.GetTag(TagLib.TagTypes.Id3v1, false) : null;
                if (!hadV1) f.RemoveTags(TagLib.TagTypes.Id3v1);
                foreach (var tag in new TagLib.Tag?[] { v2, v1 })
                {
                    if (tag is null) continue;
                    if (wTitle) tag.Title = title.Trim();
                    if (wArtist) tag.Performers = new[] { artist.Trim() };
                    if (wAlbum) tag.Album = album.Trim();
                    if (wGenre && (tag != v1 || TagLib.Genres.AudioToIndex(genre.Trim()) != 255)) tag.Genres = new[] { genre.Trim() };   // ID3v1 only has a fixed genre list
                    if (wYear) tag.Year = (uint)year;
                    if (wBpm && tag == v2) tag.BeatsPerMinute = (uint)bpm;                       // ID3v1 has no BPM
                }
                f.Save();
                return new(true, true, "ID3v2.3: " + string.Join(", ", changed));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, false, "the file is in use or read-only (" + e.Message + ")"); }
            catch (Exception e) when (e is TagLib.CorruptFileException or TagLib.UnsupportedFormatException) { return new(false, false, "the file's tags could not be read (" + e.Message + ")"); }
            catch (Exception e) { return new(false, false, e.Message); }
            finally { TagLib.Id3v2.Tag.DefaultVersion = oldVersion; TagLib.Id3v2.Tag.ForceDefaultVersion = oldForce; }
        }
    }

    /// <summary>The one comparison the writer, the dry run and the preview all use: which of the six fields differ, with the tag's value and the library's.</summary>
    private static List<TagDiff> Diffs(TagLib.File f, string title, string artist, string album, string genre, int year, int bpm, bool onlyIfEmpty)
    {
        var now = f.Tag;
        string Clean(string? x) => (x ?? "").Replace('\0', ' ').Trim();
        var heldArtist = Clean(now.FirstPerformer); if (heldArtist.Length == 0) heldArtist = Clean(now.FirstAlbumArtist);
        var list = new List<TagDiff>();
        void Text(string name, string lib, string held)
        {
            lib = lib.Trim();
            if (lib.Length == 0) return;                       // an empty library value never blanks a tag
            if (onlyIfEmpty && held.Length > 0) return;        // the file's own value stays
            if (string.Equals(lib, held, StringComparison.Ordinal)) return;
            list.Add(new TagDiff(name, held, lib));
        }
        Text("title", title, Clean(now.Title)); Text("artist", artist, heldArtist); Text("album", album, Clean(now.Album)); Text("genre", genre, Clean(now.FirstGenre));
        var heldYear = (int)Math.Min(now.Year, 9999);
        if (year is >= 1000 and <= 9999 && (!onlyIfEmpty || now.Year == 0) && heldYear != year) list.Add(new TagDiff("year", heldYear == 0 ? "" : heldYear.ToString(), year.ToString()));
        var heldBpm = (int)Math.Min(now.BeatsPerMinute, 400);
        if (bpm is > 0 and <= 400 && (!onlyIfEmpty || now.BeatsPerMinute == 0) && heldBpm != bpm) list.Add(new TagDiff("BPM", heldBpm == 0 ? "" : heldBpm.ToString(), bpm.ToString()));
        return list;
    }

    /// <summary>What WriteTags would change, with both values. Never writes, never touches the file's modified time: the file is opened read-only and shared.</summary>
    public static List<TagDiff> CompareTags(string path, string title, string artist, string album, string genre, int year, int bpm, bool onlyIfEmpty = false)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var f = TagLib.File.Create(new ReadOnlyFile(Path.GetFileName(path), fs));
        return Diffs(f, title, artist, album, genre, year, bpm, onlyIfEmpty);
    }

    /// <summary>A file handed to TagLib through a stream the caller opened read-only; it cannot be written through this.</summary>
    private sealed class ReadOnlyFile : TagLib.File.IFileAbstraction
    {
        private readonly Stream _stream;
        public ReadOnlyFile(string name, Stream stream) { Name = name; _stream = stream; }
        public string Name { get; }
        public Stream ReadStream => _stream;
        public Stream WriteStream => throw new InvalidOperationException("opened read-only");
        public void CloseStream(Stream stream) { }   // the caller disposes it
    }

    /// <summary>Read ID3 (v1/v2) tags and stream properties. Throws if the file cannot be read as audio at all.</summary>
    public static AudioTagInfo Read(string path)
    {
        using var f = TagLib.File.Create(path);
        var t = f.Tag;
        var p = f.Properties;
        string Clean(string? s) => (s ?? "").Replace('\0', ' ').Trim();
        var artist = Clean(t.FirstPerformer);
        if (artist.Length == 0) artist = Clean(t.FirstAlbumArtist);
        return new AudioTagInfo
        {
            Title = Clean(t.Title), Artist = artist, Album = Clean(t.Album), Genre = Clean(t.FirstGenre),
            Year = (int)Math.Min(t.Year, 9999), Bpm = (int)Math.Min(t.BeatsPerMinute, 400), Comment = Clean(t.Comment),
            DurationMs = (int)Math.Round(p.Duration.TotalMilliseconds), SampleRate = p.AudioSampleRate, Channels = p.AudioChannels,
            BitrateKbps = p.AudioBitrate, TagTypes = f.TagTypes.ToString(),
        };
    }
}
