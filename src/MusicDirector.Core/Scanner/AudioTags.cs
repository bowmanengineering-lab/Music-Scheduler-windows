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
    /// <summary>The "/" TagLib splits ID3v2.3 artist and genre text on, put back together: "AC/DC" and "R&amp;B/Soul" are one value, not two.</summary>
    private static string Joined(IEnumerable<string>? values) => string.Join("/", (values ?? Array.Empty<string>()).Select(v => (v ?? "").Replace('\0', ' ').Trim()).Where(v => v.Length > 0));

    /// <summary>
    /// Bring an MP3's ID3 tags in line with the library: title, artist, album, genre, release year and BPM (the fields the importer reads).
    /// An existing ID3v2 tag keeps its own version (2.2, 2.3 or 2.4: nothing is downgraded, every other frame is kept); a file with no ID3v2 tag gets 2.3.
    /// An ID3v1 tag the file already has is updated too, none is added. The audio is never touched. A file whose tags already agree is not written, so its modified time stays.
    /// An empty library value never blanks a tag that has one (with <paramref name="onlyIfEmpty"/> no tag that already has a value is replaced). <paramref name="dryRun"/> only reports what would change.
    /// Every write is checked afterwards (the file re-opens, the audio bytes and length are unchanged, the tags read back). When the new tag does not fit in the old one's space the
    /// audio would have to move: that save is made on a copy, checked, and only then replaces the original, so an interrupted or failed save never leaves a damaged file.
    /// </summary>
    public static TagWriteResult WriteTags(string path, string title, string artist, string album, string genre, int year, int bpm, bool onlyIfEmpty = false, bool dryRun = false)
    {
        string? tmp = null;
        try
        {
            List<TagDiff> diffs; long oldStart, oldEnd, lengthBefore; DateTime mtimeBefore; TimeSpan durationBefore;
            using (var probe = TagLib.File.Create(path))
            {
                diffs = Diffs(probe, title, artist, album, genre, year, bpm, onlyIfEmpty);
                if (diffs.Count == 0) return new(true, false, "tags already agree");
                if (dryRun) return new(true, true, "would change " + string.Join(", ", diffs.Select(d => d.Field)));
                oldStart = probe.InvariantStartPosition; oldEnd = probe.InvariantEndPosition; durationBefore = probe.Properties.Duration;
            }
            var info = new FileInfo(path); lengthBefore = info.Length; mtimeBefore = info.LastWriteTimeUtc;
            var audioHash = HashRange(path, oldStart, oldEnd);
            var names = diffs.Select(d => d.Field).ToList();
            bool wTitle = names.Contains("title"), wArtist = names.Contains("artist"), wAlbum = names.Contains("album"), wGenre = names.Contains("genre"), wYear = names.Contains("year"), wBpm = names.Contains("BPM");

            void Edit(TagLib.File f)
            {
                bool hadV2 = f.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v2), hadV1 = f.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v1);
                var v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                if (!hadV2) v2.Version = 3;                               // a new ID3v2 tag is 2.3; an existing one keeps the version it has (set on this tag only, never a static default)
                // TagLib shows an empty ID3v1 tag on every MP3 and would write it on save: only a v1 tag that is really on disk is touched, none is added
                var v1 = hadV1 ? f.GetTag(TagLib.TagTypes.Id3v1, false) : null;
                if (!hadV1) f.RemoveTags(TagLib.TagTypes.Id3v1);
                foreach (var tag in new TagLib.Tag?[] { v2, v1 })
                {
                    if (tag is null) continue;
                    if (wTitle) tag.Title = title.Trim();
                    if (wArtist) tag.Performers = new[] { artist.Trim() };           // one value: a "/" in it is part of the name
                    if (wAlbum) tag.Album = album.Trim();
                    if (wGenre && (tag != v1 || TagLib.Genres.AudioToIndex(genre.Trim()) != 255)) tag.Genres = new[] { genre.Trim() };   // ID3v1 only has a fixed genre list
                    if (wYear) tag.Year = (uint)year;
                    if (wBpm && tag == v2) tag.BeatsPerMinute = (uint)bpm;                       // ID3v1 has no BPM
                }
            }

            // will the new tag fit in the space the old one has? Try it on a copy of just the head of the file
            bool movesAudio = EditsMoveAudio(path, oldStart, lengthBefore, Edit);
            string target = path;
            if (movesAudio)
            {
                tmp = path + ".md-tmp";                                   // beside the original (same volume), so the final replace is atomic
                File.Copy(path, tmp, overwrite: true);
                target = tmp;
            }
            using (var f = TagLib.File.Create(target, "taglib/mp3", TagLib.ReadStyle.Average)) { Edit(f); f.Save(); }

            var bad = VerifyWritten(target, audioHash, durationBefore, out var version, g => Diffs(g, title, artist, album, genre, year, bpm, onlyIfEmpty));
            if (bad is not null)
            {
                if (movesAudio) return new(false, false, "NOT WRITTEN: the checked copy failed (" + bad + "); the original file is untouched");
                return new(false, false, "FAILED: the file was written but did not check out (" + bad + "): restore it from a backup");
            }
            if (movesAudio)
            {
                var now = new FileInfo(path);
                if (now.Length != lengthBefore || now.LastWriteTimeUtc != mtimeBefore) return new(false, false, "NOT WRITTEN: the file changed while it was being updated; try again");
                File.Replace(tmp!, path, null, ignoreMetadataErrors: true);
                tmp = null;
            }
            return new(true, true, $"ID3v2.{version}: " + string.Join(", ", names) + (movesAudio ? " (the tag had to grow: written as a checked copy that replaced the file)" : ""));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, false, "the file is in use or read-only (" + e.Message + ")"); }
        catch (Exception e) when (e is TagLib.CorruptFileException or TagLib.UnsupportedFormatException) { return new(false, false, "the file's tags could not be read (" + e.Message + ")"); }
        catch (Exception e) { return new(false, false, e.Message); }
        finally { if (tmp is not null) { try { File.Delete(tmp); } catch { } } }
    }

    /// <summary>Would these edits make the tag area grow, so the audio has to move? Found by saving them on a copy of the file's first bytes (the tag plus 256 KB of audio).</summary>
    private static bool EditsMoveAudio(string path, long oldStart, long length, Action<TagLib.File> edit)
    {
        var trial = Path.Combine(Path.GetTempPath(), "md-trial-" + Guid.NewGuid().ToString("N") + ".mp3");
        try
        {
            var take = Math.Min(length, oldStart + 262144);
            using (var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = File.Create(trial))
            {
                var buf = new byte[81920]; long left = take;
                while (left > 0) { int n = src.Read(buf, 0, (int)Math.Min(buf.Length, left)); if (n <= 0) break; dst.Write(buf, 0, n); left -= n; }
            }
            using (var f = TagLib.File.Create(trial, "taglib/mp3", TagLib.ReadStyle.Average)) { edit(f); f.Save(); }
            using var g = TagLib.File.Create(trial, "taglib/mp3", TagLib.ReadStyle.Average);
            return g.InvariantStartPosition != oldStart;
        }
        catch { return true; }                                           // when in doubt, the safe way
        finally { try { File.Delete(trial); } catch { } }
    }

    private static byte[] HashRange(string path, long start, long end)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        fs.Seek(start, SeekOrigin.Begin);
        using var sha = System.Security.Cryptography.SHA256.Create();
        var buf = new byte[81920]; var left = Math.Max(0, end - start);
        while (left > 0) { int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, left)); if (n <= 0) break; sha.TransformBlock(buf, 0, n, null, 0); left -= n; }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return sha.Hash!;
    }

    /// <summary>After a write: the file re-opens, its audio bytes and length are what they were, and the tags read back as written. Null when all is well.</summary>
    private static string? VerifyWritten(string path, byte[] audioHash, TimeSpan duration, out byte version, Func<TagLib.File, List<TagDiff>> remaining)
    {
        version = 0;
        try
        {
            using var g = TagLib.File.Create(path, "taglib/mp3", TagLib.ReadStyle.Average);
            if (!HashRange(path, g.InvariantStartPosition, g.InvariantEndPosition).SequenceEqual(audioHash)) return "the audio data changed";
            if (Math.Abs((g.Properties.Duration - duration).TotalMilliseconds) > 1) return "the audio length changed";
            var left = remaining(g);
            if (left.Count > 0) return "these tags did not read back: " + string.Join(", ", left.Select(d => d.Field));
            if (g.GetTag(TagLib.TagTypes.Id3v2, false) is TagLib.Id3v2.Tag v2) version = v2.Version;
            return null;
        }
        catch (Exception e) { return "it could not be re-opened (" + e.Message + ")"; }
    }

    /// <summary>The one comparison the writer, the dry run and the preview all use: which of the six fields differ, with the tag's value and the library's.</summary>
    private static List<TagDiff> Diffs(TagLib.File f, string title, string artist, string album, string genre, int year, int bpm, bool onlyIfEmpty)
    {
        var now = f.Tag;
        string Clean(string? x) => (x ?? "").Replace('\0', ' ').Trim();
        var heldArtist = Joined(now.Performers); if (heldArtist.Length == 0) heldArtist = Joined(now.AlbumArtists);
        var list = new List<TagDiff>();
        void Text(string name, string lib, string held)
        {
            lib = lib.Trim();
            if (lib.Length == 0) return;                       // an empty library value never blanks a tag
            if (onlyIfEmpty && held.Length > 0) return;        // the file's own value stays
            if (string.Equals(lib, held, StringComparison.Ordinal)) return;
            list.Add(new TagDiff(name, held, lib));
        }
        Text("title", title, Clean(now.Title)); Text("artist", artist, heldArtist); Text("album", album, Clean(now.Album)); Text("genre", genre, Joined(now.Genres));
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
