using MusicDirector.Core.Ai;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The database and the audio files' chunks agree after a bulk edit, an artist rename and an AI clean-up: every WAV that differs is rewritten (CART and SCOT) and its
/// modified time moves, a file that already agrees is not touched, MP3s are library-only, and a locked file is reported without stopping the others.</summary>
public class ChunkSyncOnEditTests
{
    private static readonly DateTime Past = new(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static string WavWithChunks(string dir, string name, Song s, string artistName)
    {
        var path = Path.Combine(dir, name);
        using (var w = new WaveFileWriter(path, new WaveFormat(44100, 16, 1)))
            for (int i = 0; i < 3 * 44100; i++) w.WriteSample((float)(0.4 * Math.Sin(2 * Math.PI * 440 * i / 44100.0)));
        var r = RiffParser.EnsureChunks(path, new RiffParser.CartSeed(s.Title, artistName, s.CutId ?? "", s.ReleaseYear, 3000));
        Assert.True(r.CartAdded && r.ScotAdded, r.Problem);
        File.SetLastWriteTimeUtc(path, Past);
        return path;
    }

    private sealed class Lib
    {
        public TestEnv Env = new();
        public Category Cat; public Artist Art;
        public Lib() { Cat = Env.Cat("Gold", 0, 60); Art = Env.Artist("Commorores"); }
        public Song Add(string title, string file, Artist? artist = null, int year = 0)
        {
            var a = artist ?? Art;
            var s = Env.Song(Cat, a, title, x => { x.FilePath = Path.Combine(Env.Dir, file); x.CutId = "1" + Math.Abs(title.GetHashCode() % 900 + 100); x.ReleaseYear = year; });
            if (file.EndsWith(".wav")) WavWithChunks(Env.Dir, file, s, a.Name);
            else File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "untagged.mp3"), Path.Combine(Env.Dir, file));
            return s;
        }
        public string P(Song s) => s.FilePath;
    }

    [Fact]
    public void BulkTitleChange_RewritesEveryAffectedWavAndMp3_MovesTheirDates_LeavesAnAgreeingFileAlone()
    {
        var l = new Lib(); using var _ = l.Env;
        var a = l.Add("Old Song One", "a.wav"); var b = l.Add("Old Song Two", "b.wav"); var c = l.Add("Different Tune", "c.wav"); var m = l.Add("Old Mp3 Song", "m.mp3");
        var ids = new[] { a.Id, b.Id, c.Id, m.Id };
        var cBytes = File.ReadAllBytes(l.P(c));
        new LibraryService(l.Env.Db).BulkApplyFields(l.Env.T, ids, new LibraryService.BulkFields { TitleFind = "Old", TitleReplace = "New" });

        var r = new ChunkSyncService(l.Env.Db).SyncSongs(l.Env.T, ids, l.Env.Dir);

        Assert.Equal(0, r.Failed); Assert.Equal(3, r.Written); Assert.Equal(0, r.NotWav);   // the MP3 gets its tag too
        foreach (var (s, title) in new[] { (a, "New Song One"), (b, "New Song Two") })
        {
            var p = RiffParser.ParseFile(l.P(s));
            Assert.Equal(title, p.Cart!.Title); Assert.Equal(title, p.Scot!.Title);
            Assert.True(File.GetLastWriteTimeUtc(l.P(s)) > Past.AddYears(1), "modified time did not move");
        }
        Assert.Equal(Past, File.GetLastWriteTimeUtc(l.P(c)));           // already agreeing: not touched
        Assert.Equal(cBytes, File.ReadAllBytes(l.P(c)));
        // the Utils chunk sync with 'every song' finds nothing left to do: the same agreement
        var utils = new ChunkSyncService(l.Env.Db).Run(l.Env.T, null, false, l.Env.Dir, true, replaceAll: true);
        Assert.Equal(0, utils.Written); Assert.Equal(0, utils.Failed);
        Assert.Equal(0, new ChunkSyncService(l.Env.Db).SyncSongs(l.Env.T, ids, l.Env.Dir).Written);   // idempotent
    }

    [Fact]
    public void BulkArtistChange_AndYear_ReachBothChunks()
    {
        var l = new Lib(); using var _ = l.Env;
        var a = l.Add("First", "a.wav", year: 1979); var b = l.Add("Second", "b.wav", year: 1979);
        var ids = new[] { a.Id, b.Id };
        new LibraryService(l.Env.Db).BulkApplyFields(l.Env.T, ids, new LibraryService.BulkFields { ArtistName = "The Commodores", ReleaseYear = 1984 });
        var r = new ChunkSyncService(l.Env.Db).SyncSongs(l.Env.T, ids, l.Env.Dir);
        Assert.Equal(0, r.Failed); Assert.Equal(2, r.Written);
        foreach (var s in new[] { a, b })
        {
            var p = RiffParser.ParseFile(l.P(s));
            Assert.Equal("The Commodores", p.Cart!.Artist); Assert.Equal("The Commodores", p.Scot!.Artist);
            Assert.Equal("1984", p.Scot.Year);
        }
        // a year alone (the artist already agrees) is enough to rewrite a file
        new LibraryService(l.Env.Db).BulkApplyFields(l.Env.T, ids, new LibraryService.BulkFields { ReleaseYear = 1985 });
        File.SetLastWriteTimeUtc(l.P(a), Past);
        Assert.Equal(2, new ChunkSyncService(l.Env.Db).SyncSongs(l.Env.T, ids, l.Env.Dir).Written);
        Assert.Equal("1985", RiffParser.ParseFile(l.P(a)).Scot!.Year);
    }

    [Fact]
    public void ALockedFile_IsReportedAndTheOthersAreStillDone_AndTheNextRunRepairsIt()
    {
        var l = new Lib(); using var _ = l.Env;
        var a = l.Add("Old A", "a.wav"); var b = l.Add("Old B", "b.wav"); var c = l.Add("Old C", "c.wav");
        var ids = new[] { a.Id, b.Id, c.Id };
        new LibraryService(l.Env.Db).BulkApplyFields(l.Env.T, ids, new LibraryService.BulkFields { TitleFind = "Old", TitleReplace = "New" });
        var svc = new ChunkSyncService(l.Env.Db);

        ChunkSyncResult r;
        using (new FileStream(l.P(b), FileMode.Open, FileAccess.Read, FileShare.None))   // held open, as a player would
            r = svc.SyncSongs(l.Env.T, ids, l.Env.Dir);
        Assert.Equal(1, r.Failed); Assert.Equal(2, r.Written);
        Assert.Contains(r.Problems, p => p.Contains("New B") || p.Contains("in use") || p.Contains("read-only"));
        Assert.Equal("New A", RiffParser.ParseFile(l.P(a)).Cart!.Title); Assert.Equal("New C", RiffParser.ParseFile(l.P(c)).Cart!.Title);
        Assert.Equal("Old B", RiffParser.ParseFile(l.P(b)).Cart!.Title);                 // still disagrees, and the library keeps its new title
        Assert.Equal("New B", l.Env.GetSong(b.Id).Title);
        Assert.Contains("could not be written", ChunkSyncService.Summarize(r));

        var again = svc.SyncSongs(l.Env.T, ids, l.Env.Dir);
        Assert.Equal(1, again.Written); Assert.Equal(0, again.Failed);
        Assert.Equal("New B", RiffParser.ParseFile(l.P(b)).Cart!.Title);
    }

    [Fact]
    public void ArtistRename_RewritesAllOfThatArtistsSongs_ANotesOnlyEditTouchesNoFile()
    {
        var l = new Lib(); using var _ = l.Env;
        var other = l.Env.Artist("Someone Else");
        var a = l.Add("One", "a.wav"); var b = l.Add("Two", "b.wav"); var x = l.Add("Other Song", "x.wav", other);
        var lib = new LibraryService(l.Env.Db); var svc = new ChunkSyncService(l.Env.Db);
        var artist = lib.ListArtists(l.Env.T).First(z => z.Id == l.Art.Id);

        // aliases / notes only: nothing differs, no file is written
        artist.Notes = "just a note"; artist.Aliases = new() { "Commodores" };
        lib.UpdateArtist(l.Env.T, artist);
        var ids = svc.SongIdsOfArtist(l.Env.T, l.Art.Id);
        Assert.Equal(2, ids.Count);
        var quiet = svc.SyncSongs(l.Env.T, ids, l.Env.Dir);
        Assert.Equal(0, quiet.Written); Assert.Equal(Past, File.GetLastWriteTimeUtc(l.P(a))); Assert.Equal(Past, File.GetLastWriteTimeUtc(l.P(b)));

        // the rename
        artist.Name = "The Commodores"; lib.UpdateArtist(l.Env.T, artist);
        var r = svc.SyncSongs(l.Env.T, svc.SongIdsOfArtist(l.Env.T, l.Art.Id), l.Env.Dir);
        Assert.Equal(2, r.Written); Assert.Equal(0, r.Failed);
        foreach (var s in new[] { a, b })
        {
            var p = RiffParser.ParseFile(l.P(s));
            Assert.Equal("The Commodores", p.Cart!.Artist); Assert.Equal("The Commodores", p.Scot!.Artist);
            Assert.True(File.GetLastWriteTimeUtc(l.P(s)) > Past.AddYears(1));
        }
        Assert.Equal(Past, File.GetLastWriteTimeUtc(l.P(x)));   // another artist's song: untouched
        Assert.Equal(2, svc.CountWavFiles(l.Env.T, ids));
    }

    [Fact]
    public void AiCleanup_NamesTheSongsWhoseFilesMustFollow()
    {
        var l = new Lib(); using var _ = l.Env;
        var a = l.Add("messy title", "a.wav"); var b = l.Add("Other", "b.wav");
        var apply = new AiApplyService(l.Env.Db);
        var res = apply.ApplyNormalization(l.Env.T, new[] { new AiApplyService.SongChange(a.Id, "Messy Title") }, new[] { new AiApplyService.ArtistChange(l.Art.Id, "The Commodores") });
        Assert.NotNull(res.SongIdsToSync);
        Assert.Contains(a.Id, res.SongIdsToSync!); Assert.Contains(b.Id, res.SongIdsToSync);   // the renamed title, and every song of the renamed artist
        var r = new ChunkSyncService(l.Env.Db).SyncSongs(l.Env.T, res.SongIdsToSync, l.Env.Dir);
        Assert.Equal(2, r.Written);
        Assert.Equal("Messy Title", RiffParser.ParseFile(l.P(a)).Cart!.Title);
        Assert.Equal("The Commodores", RiffParser.ParseFile(l.P(b)).Cart!.Artist);
    }
}
