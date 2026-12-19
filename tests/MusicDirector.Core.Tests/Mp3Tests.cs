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
    [InlineData("102.5 The Fox ID", FilenamePattern.ArtistTitle, "", "102.5 The Fox ID", "")]
    [InlineData("7-Eleven Spot", FilenamePattern.ArtistTitle, "", "7-Eleven Spot", "")]
    [InlineData("24.7 Rock", FilenamePattern.ArtistTitle, "", "24.7 Rock", "")]
    [InlineData("07) AC-DC - Thunderstruck", FilenamePattern.ArtistTitle, "AC-DC", "Thunderstruck", "")]
    [InlineData("12_Foreigner - Head Games", FilenamePattern.ArtistTitle, "Foreigner", "Head Games", "")]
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

public class WavFilenameTests
{
    private static readonly TestEnv Env = new();
    private static string Fx(string n) => Path.Combine(AppContext.BaseDirectory, "Fixtures", n);

    /// <summary>A valid 1-second mono 8 kHz PCM WAV with no cart, INFO or other metadata.</summary>
    private static byte[] BareWav()
    {
        var data = new byte[8000];
        using var ms = new MemoryStream(); using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8.ToArray()); w.Write(36 + data.Length); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(8000); w.Write(8000); w.Write((short)1); w.Write((short)8);
        w.Write("data"u8.ToArray()); w.Write(data.Length); w.Write(data);
        return ms.ToArray();
    }

    private static string Temp(string name, byte[] bytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-wav-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, name); File.WriteAllBytes(f, bytes); return f;
    }

    [Fact]
    public void BareWav_TakesArtistAndTitleFromTheFileName_AndRepatterns()
    {
        var f = Temp("Led Zeppelin - Black Dog.wav", BareWav());
        try
        {
            var svc = new ImportService(Env.Db);
            var row = svc.Scan(f, FilenamePattern.ArtistTitle);
            Assert.Equal(("Led Zeppelin", "Black Dog"), (row.ArtistName, row.Title));
            Assert.Empty(row.ParseErrors.Where(e => e == ImportService.NoArtistNote));
            ImportService.ApplyFilenamePattern(row, FilenamePattern.TitleArtist);
            Assert.Equal(("Black Dog", "Led Zeppelin"), (row.ArtistName, row.Title));
            ImportService.ApplyFilenamePattern(row, FilenamePattern.TitleOnly);
            Assert.Equal(("", "Led Zeppelin - Black Dog"), (row.ArtistName, row.Title));
        }
        finally { Directory.Delete(Path.GetDirectoryName(f)!, true); }
    }

    [Fact]
    public void StationWavWithNoArtist_IsNotFlagged_AndKeepsItsPlainName()
    {
        var f = Temp("Sweeper One.wav", BareWav());
        try
        {
            var row = new ImportService(Env.Db).Scan(f);
            Assert.Equal("Sweeper One", row.Title); Assert.Equal("", row.ArtistName);
            Assert.DoesNotContain(row.ParseErrors, e => e == ImportService.NoArtistNote);
        }
        finally { Directory.Delete(Path.GetDirectoryName(f)!, true); }
    }

    [Theory]
    [InlineData("102.5 The Fox ID.wav", "102.5 The Fox ID")]
    [InlineData("Sweeper_One.wav", "Sweeper_One")]
    [InlineData("7-Eleven Spot.wav", "7-Eleven Spot")]
    public void StationNamesThatDoNotSplit_KeepTheRawName(string file, string expectedTitle)
    {
        var f = Temp(file, BareWav());
        try
        {
            var row = new ImportService(Env.Db).Scan(f);
            Assert.Equal(expectedTitle, row.Title); Assert.Equal("", row.ArtistName);
        }
        finally { Directory.Delete(Path.GetDirectoryName(f)!, true); }
    }

    [Fact]
    public void WavWithItsOwnTitle_NeverGetsAnArtistGuessedFromTheName()
    {
        // a cart-titled cut with no artist in "Sweeper 1 - Rock.wav" must not become artist "Sweeper 1"
        var dir = Path.Combine(Path.GetTempPath(), "md-wav-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "Sweeper 1 - Rock.wav"); File.Copy(Fx("cart_head.wav"), f);
        try
        {
            using (var fs = File.Open(f, FileMode.Open, FileAccess.ReadWrite))
            {   // blank the cart's artist field (bytes 68..131 of the CART data), keep the title
                var bytes = new byte[fs.Length]; fs.Read(bytes, 0, bytes.Length);
                var i = IndexOf(bytes, "cart"u8.ToArray()); Assert.True(i > 0);
                for (var k = 0; k < 64; k++) bytes[i + 8 + 68 + k] = 0;
                fs.Position = 0; fs.Write(bytes, 0, bytes.Length);
            }
            var row = new ImportService(Env.Db).Scan(f);
            Assert.Equal("Head Song", row.Title);
            Assert.Equal("", row.ArtistName);
        }
        finally { Directory.Delete(dir, true); }
    }

    private static int IndexOf(byte[] hay, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= hay.Length; i++) { var ok = true; for (var j = 0; j < needle.Length; j++) if (hay[i + j] != needle[j]) { ok = false; break; } if (ok) return i; }
        return -1;
    }

    [Fact]
    public void EmbeddedCartTitle_WinsOverTheFileName()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-wav-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var f = Path.Combine(dir, "Wrong Artist - Wrong Title.wav"); File.Copy(Fx("cart_head.wav"), f);
        try
        {
            var embedded = RiffParser.ParseFile(f);
            var realTitle = embedded.Scot?.Title is { Length: > 0 } st ? st : embedded.Cart?.Title ?? "";
            var realArtist = embedded.Scot?.Artist is { Length: > 0 } sa ? sa : embedded.Cart?.Artist ?? "";
            var row = new ImportService(Env.Db).Scan(f, FilenamePattern.ArtistTitle);
            Assert.True(realTitle.Length > 0, "the fixture is expected to carry an embedded title");
            Assert.Equal(realTitle, row.Title);
            if (realArtist.Length > 0) Assert.Equal(realArtist, row.ArtistName);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ReImportOfAKnownFile_IsRefusedWithItsSongId_AndUpdateExistingRefreshesTagsOnly()
    {
        using var env = new TestEnv();
        var imp = new ImportService(env.Db);
        var cat = env.Cat("Cat", 1, 120);
        var row = imp.Scan(Fx("tagged.mp3")); row.CategoryId = cat.Id;
        var first = imp.Confirm(env.T, new[] { row }).Single();
        Assert.Null(first.Error);
        // the song was imported earlier with the file name as its title, and has been hand-tuned since
        using (var c = env.Db.Open())
            MusicDirector.Core.Data.Db.Execute(c, "UPDATE songs SET title = 'Fixture Artist - Fixture Song', intro_duration_ms = 4321, album = '' WHERE id = @id", new { id = first.SongId });
        var again = imp.Scan(Fx("tagged.mp3")); again.CategoryId = "";
        var refused = imp.Confirm(env.T, new[] { again }).Single();
        Assert.Null(refused.SongId); Assert.Equal(first.SongId, refused.ExistingSongId);
        var upd = imp.UpdateExisting(env.T, new[] { again }).Single();
        Assert.Null(upd.Error); Assert.Equal(first.SongId, upd.SongId);
        var song = env.GetSong(first.SongId!);
        Assert.Equal("Fixture Song", song.Title); Assert.Equal("Fixture Album", song.Album);
        Assert.Equal(4321, song.IntroDurationMs);          // markers untouched
        Assert.Equal(cat.Id, song.CategoryId);             // category untouched even though the re-scan had none
        Assert.Single(new LibraryService(env.Db).ListSongs(env.T, null).Where(x => x.Id == first.SongId));
        // a file that is not in the library is reported, not created
        var other = imp.Scan(Fx("untagged.mp3"));
        Assert.Equal("This file is not in the library", imp.UpdateExisting(env.T, new[] { other }).Single().Error);
    }

    [Fact]
    public void UpdateExisting_NeverUsesAGuessFromTheFileName_AndCutNumberDoesNotHideTheKnownFile()
    {
        using var env = new TestEnv();
        var imp = new ImportService(env.Db);
        var cat = env.Cat("Cat2", 2, 120);
        var untagged = imp.Scan(Fx("untagged.mp3")); untagged.CategoryId = cat.Id; untagged.CutId = "CUT9"; untagged.ArtistName = "Hand Typed";
        var first = imp.Confirm(env.T, new[] { untagged }).Single(); Assert.Null(first.Error);
        using (var c = env.Db.Open()) MusicDirector.Core.Data.Db.Execute(c, "UPDATE songs SET title = 'Good Hand Edited Title' WHERE id = @id", new { id = first.SongId });
        var again = imp.Scan(Fx("untagged.mp3")); again.CutId = "CUT9";          // same file, same cut number, no tags: only a file-name guess
        var refused = imp.Confirm(env.T, new[] { again }).Single();
        Assert.Equal(first.SongId, refused.ExistingSongId);                       // recognised as the same file even though the cut number matches too
        Assert.Null(imp.UpdateExisting(env.T, new[] { again }).Single().Error);
        var song = env.GetSong(first.SongId!);
        Assert.Equal("Good Hand Edited Title", song.Title);                       // a name guess never replaces it
        Assert.Equal(env.GetSong(first.SongId!).ArtistId, song.ArtistId);
    }
}
