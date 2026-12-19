using System.Text.RegularExpressions;

namespace MusicDirector.Core.Scanner;

/// <summary>How to read artist, title and album out of a file name when a file has no usable tags.</summary>
public enum FilenamePattern { ArtistTitle, TitleArtist, ArtistAlbumTitle, TitleOnly, Off }

public sealed record FilenameParts(string Artist, string Title, string Album);

public static class FilenameParser
{
    private static readonly Regex TrackNumber = new(@"^\s*\d{1,3}(?:\s+-\s+|\.\s+|\)\s+|_)(?=\S)", RegexOptions.Compiled);   // "01 - ", "01. ", "01) ", "01_": never "102.5 The Fox", "7-Eleven", "24.7 Rock"
    private static readonly Regex Separator = new(@"\s+[-–—]\s+", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s{2,}", RegexOptions.Compiled);

    public static readonly (FilenamePattern Pattern, string Key, string Label)[] Choices =
    {
        (FilenamePattern.ArtistTitle, "artist-title", "Artist - Title"),
        (FilenamePattern.TitleArtist, "title-artist", "Title - Artist"),
        (FilenamePattern.ArtistAlbumTitle, "artist-album-title", "Artist - Album - Title"),
        (FilenamePattern.TitleOnly, "title-only", "Whole name is the title"),
        (FilenamePattern.Off, "off", "Don't read file names"),
    };

    public static FilenamePattern FromKey(string? key) => Choices.FirstOrDefault(c => c.Key == key).Key is null ? FilenamePattern.ArtistTitle : Choices.First(c => c.Key == key).Pattern;
    public static string KeyOf(FilenamePattern p) => Choices.First(c => c.Pattern == p).Key;

    /// <summary>The file name (no extension) with any leading track number removed, underscores as spaces.
    /// Splits only on a spaced dash, so names like "Jay-Z" or "AC-DC" stay whole.</summary>
    public static string Clean(string stem)
    {
        var s = TrackNumber.Replace(stem ?? "", "");
        s = s.Replace('_', ' ');
        return Spaces.Replace(s, " ").Trim();
    }

    public static FilenameParts Parse(string stem, FilenamePattern pattern)
    {
        var clean = Clean(stem);
        if (clean.Length == 0) clean = (stem ?? "").Trim();
        if (pattern == FilenamePattern.Off) return new FilenameParts("", (stem ?? "").Trim(), "");
        if (pattern == FilenamePattern.TitleOnly) return new FilenameParts("", clean, "");
        var parts = Separator.Split(clean).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (parts.Count < 2) return new FilenameParts("", clean, "");
        const string join = " - ";
        switch (pattern)
        {
            case FilenamePattern.TitleArtist:
                return new FilenameParts(string.Join(join, parts.Skip(1)), parts[0], "");
            case FilenamePattern.ArtistAlbumTitle when parts.Count >= 3:
                return new FilenameParts(parts[0], string.Join(join, parts.Skip(2)), parts[1]);
            default:   // Artist - Title (and Artist - Album - Title with only two parts)
                return new FilenameParts(parts[0], string.Join(join, parts.Skip(1)), "");
        }
    }
}
