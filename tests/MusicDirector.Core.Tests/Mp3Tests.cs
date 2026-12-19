using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using Xunit;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Tests;

public class Mp3Tests
{
    private static readonly TestEnv Env = new();
    private static string Fx(string n) => Path.Combine(AppContext.BaseDirectory, "Fixtures", n);

    [Fact]
    public void FormatList_AcceptsWavAndMp3_OnlyAndIgnoresCase()
    {
        Assert.True(AudioFormats.IsSupported(@"C:\x\SONG.MP3"));
        Assert.True(AudioFormats.IsSupported("a.wav"));
        Assert.False(AudioFormats.IsSupported("a.txt"));
        Assert.False(AudioFormats.IsSupported(null));
        Assert.True(AudioFormats.IsMp3("a.Mp3")); Assert.False(AudioFormats.IsWav("a.mp3"));
    }

    [Fact]
    public void ReadsId3Tags()
    {
        var t = AudioTags.Read(Fx("tagged.mp3"));
        Assert.Equal("Fixture Song", t.Title);
        Assert.Equal("Fixture Artist", t.Artist);
        Assert.Equal("Fixture Album", t.Album);
        Assert.Equal("Classic Rock", t.Genre);
        Assert.Equal(1985, t.Year);
        Assert.Equal(128, t.Bpm);
        Assert.InRange(t.DurationMs, 2900, 3200);
        Assert.Equal(44100, t.SampleRate);
        Assert.Equal(2, t.Channels);
    }

    [Fact]
    public void Scan_FillsTheRowFromTags_AndHasNoRiffData()
    {
        var row = new ImportService(Env.Db).Scan(Fx("tagged.mp3"));
        Assert.Equal("Fixture Song", row.Title);
        Assert.Equal("Fixture Artist", row.ArtistName);
        Assert.Equal("Fixture Album", row.Album);
        Assert.Equal("Classic Rock", row.Genre);
        Assert.Equal(1985, row.ReleaseYear);
        Assert.Equal(128, row.Bpm);
        Assert.Equal(BpmDetector.TempoLabel(128), row.Tempo);
        Assert.InRange(row.DurationMs, 2900, 3200);
        Assert.Null(row.Raw);
        Assert.Equal(0, row.IntroMs); Assert.Equal(0, row.SegueMs);
        Assert.Empty(row.ParseErrors);
    }

    [Fact]
    public void Scan_UntaggedMp3_UsesFileNameAndFlagsMissingArtist()
    {
        var row = new ImportService(Env.Db).Scan(Fx("untagged.mp3"));
        Assert.Equal("untagged", row.Title);
        Assert.Equal("", row.ArtistName);
        Assert.InRange(row.DurationMs, 1900, 2200);
        Assert.Equal(1, row.NumChannels);
        Assert.Contains(row.ParseErrors, e => e.Contains("artist", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Scan_NotAnMp3AtAll_DoesNotThrow_AndSaysSo()
    {
        var bad = Path.Combine(Path.GetTempPath(), "md-bad-" + Guid.NewGuid().ToString("N") + ".mp3");
        File.WriteAllBytes(bad, new byte[2000]);
        try
        {
            var row = new ImportService(Env.Db).Scan(bad);
            Assert.NotEmpty(row.ParseErrors);
            Assert.Equal(Path.GetFileNameWithoutExtension(bad), row.Title);
        }
        finally { File.Delete(bad); }
    }

    [Fact]
    public void Mp3_Decodes_ForPlaybackWaveformAndBpm()
    {
        using var r = AudioDecoder.OpenReader(Fx("tagged.mp3"));
        Assert.InRange(r.TotalTime.TotalSeconds, 2.8, 3.3);
        var d = AudioDecoder.Decode(Fx("tagged.mp3"), 0, 2);
        Assert.Equal(2, d.Channels.Length);
        Assert.True(d.Length > 44100);
        Assert.Contains(d.Channels[0], x => Math.Abs(x) > 0.05f);   // the sine is in there
    }

    [Fact]
    public void FolderEnumeration_FindsBothFormats()
    {
        var found = AudioFormats.EnumerateIn(Path.Combine(AppContext.BaseDirectory, "Fixtures")).Select(Path.GetFileName).ToList();
        Assert.Contains("tagged.mp3", found); Assert.Contains("cart_head.wav", found);
    }
}

public class FilenameParserTests
{
    private static readonly TestEnv Env = new();
    private static string Fx(string n) => Path.Combine(AppContext.BaseDirectory, "Fixtures", n);

    [Theory]
    [InlineData("Led Zeppelin - Black Dog", FilenamePattern.ArtistTitle, "Led Zeppelin", "Black Dog", "")]
    [InlineData("Black Dog - Led Zeppelin", FilenamePattern.TitleArtist, "Led Zeppelin", "Black Dog", "")]
    [InlineData("Pink Floyd - The Wall - Comfortably Numb", FilenamePattern.ArtistAlbumTitle, "Pink Floyd", "Comfortably Numb", "The Wall")]
    [InlineData("Pink Floyd - Comfortably Numb", FilenamePattern.ArtistAlbumTitle, "Pink Floyd", "Comfortably Numb", "")]
    [InlineData("01 - Jay-Z - 99 Problems", FilenamePattern.ArtistTitle, "Jay-Z", "99 Problems", "")]
    [InlineData("07. AC-DC - Thunderstruck", FilenamePattern.ArtistTitle, "AC-DC", "Thunderstruck", "")]
    [InlineData("The_Who_-_Baba_O'Riley", FilenamePattern.ArtistTitle, "The Who", "Baba O'Riley", "")]
    [InlineData("Imagine", FilenamePattern.ArtistTitle, "", "Imagine", "")]
    [InlineData("Artist - Title", FilenamePattern.TitleOnly, "", "Artist - Title", "")]
    [InlineData("2 Unlimited - No Limit", FilenamePattern.ArtistTitle, "2 Unlimited", "No Limit", "")]
    [InlineData("Artist - Title - Remix", FilenamePattern.ArtistTitle, "Artist", "Title - Remix", "")]
    public void Parses(string stem, FilenamePattern p, string artist, string title, string album)
    {
        var r = FilenameParser.Parse(stem, p);
        Assert.Equal((artist, title, album), (r.Artist, r.Title, r.Album));
    }

    [Fact]
    public void Off_KeepsTheRawName()
    {
        var r = FilenameParser.Parse("01 - A - B", FilenamePattern.Off);
        Assert.Equal(("", "01 - A - B", ""), (r.Artist, r.Title, r.Album));
    }

    [Fact]
    public void Scan_UntaggedMp3_ReadsTheFileName_AndRepatternsLive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-fn-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "Black Dog - Led Zeppelin.mp3"); File.Copy(Fx("untagged.mp3"), f);
        try
        {
            var svc = new ImportService(Env.Db);
            var row = svc.Scan(f, FilenamePattern.ArtistTitle);
            Assert.DoesNotContain(row.ParseErrors, e => e == ImportService.NoArtistNote);
            ImportService.ApplyFilenamePattern(row, FilenamePattern.TitleArtist);
            Assert.Equal(("Led Zeppelin", "Black Dog"), (row.ArtistName, row.Title));
            ImportService.ApplyFilenamePattern(row, FilenamePattern.TitleOnly);
            Assert.Equal(("", "Black Dog - Led Zeppelin"), (row.ArtistName, row.Title));
            Assert.Contains(row.ParseErrors, e => e == ImportService.NoArtistNote);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Tags_AlwaysWinOverTheFileName()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-fn-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "Wrong Artist - Wrong Title.mp3"); File.Copy(Fx("tagged.mp3"), f);
        try
        {
            var row = new ImportService(Env.Db).Scan(f, FilenamePattern.ArtistTitle);
            Assert.Equal(("Fixture Artist", "Fixture Song", "Fixture Album"), (row.ArtistName, row.Title, row.Album));
            ImportService.ApplyFilenamePattern(row, FilenamePattern.TitleArtist);
            Assert.Equal(("Fixture Artist", "Fixture Song"), (row.ArtistName, row.Title));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void PartialTags_FileNameFillsOnlyTheGaps()
    {
        // tagged.mp3 copied, then its artist removed with TagLib: title stays from the tag, artist from the name
        var dir = Path.Combine(Path.GetTempPath(), "md-fn-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "Name Artist - Name Title.mp3"); File.Copy(Fx("tagged.mp3"), f);
        try
        {
            using (var tf = TagLib.File.Create(f)) { tf.Tag.Performers = Array.Empty<string>(); tf.Tag.AlbumArtists = Array.Empty<string>(); tf.Save(); }
            var row = new ImportService(Env.Db).Scan(f, FilenamePattern.ArtistTitle);
            Assert.Equal("Fixture Song", row.Title);          // tag wins
            Assert.Equal("Name Artist", row.ArtistName);      // gap filled from the file name
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AppleDoubleAndHiddenFilesAreNotAudio()
    {
        Assert.False(AudioFormats.IsSupported(@"C:\m\._Song.mp3"));
        Assert.True(AudioFormats.IsSupported(@"C:\m\Song.mp3"));
    }

    [Fact]
    public void ImportRejectsAFileWithNoLength()
    {
        var t = Env.T;
        var res = new ImportService(Env.Db).Confirm(t, new[] { new ImportService.ScannedRow { FilePath = @"C:\x\Zero.mp3", FileName = "Zero.mp3", Title = "Zero", ArtistName = "A", DurationMs = 0 } });
        Assert.Contains("no readable length", res[0].Error);
    }
}
