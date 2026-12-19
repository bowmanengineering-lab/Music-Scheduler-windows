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

public static class AudioTags
{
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
