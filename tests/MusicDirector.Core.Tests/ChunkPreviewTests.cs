using System.Security.Cryptography;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The read-only preview lists exactly what a sync would write, and changes nothing while doing it.</summary>
public class ChunkPreviewTests
{
    private static readonly DateTime Past = new(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private sealed class Lib : IDisposable
    {
        public TestEnv Env = new();
        public Category Cat; public Artist Art;
        public Lib() { Cat = Env.Cat("Gold", 0, 60); Art = Env.Artist("The Artist"); }
        public Song Wav(string title, string file, int year = 0)
        {
            var path = Path.Combine(Env.Dir, file);
            using (var w = new WaveFileWriter(path, new WaveFormat(44100, 16, 1))) for (int i = 0; i < 3 * 44100; i++) w.WriteSample(0.1f);
            Assert.True(RiffParser.EnsureChunks(path, new RiffParser.CartSeed(title, Art.Name, "7001", year, 3000)).CartAdded);
            File.SetLastWriteTimeUtc(path, Past);
            return Env.Song(Cat, Art, title, s => { s.FilePath = path; s.CutId = "7001"; s.ReleaseYear = year; });
        }
        public Song Mp3(string title, string file)
        {
            var path = Path.Combine(Env.Dir, file);
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "untagged.mp3"), path);
            Assert.True(AudioTags.WriteTags(path, title, Art.Name, "Album", "Soul", 1980, 100).Ok);
            File.SetLastWriteTimeUtc(path, Past);
            return Env.Song(Cat, Art, title, s => { s.FilePath = path; s.Album = "Album"; s.Genre = "Soul"; s.ReleaseYear = 1980; s.Bpm = 100; });
        }
        public void Dispose() => Env.Dispose();
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public void ThePreviewListsWhatASyncWritesAndNothingElse_PreviewSyncPreviewIsEmpty()
    {
        using var l = new Lib();
        var a = l.Wav("Old One", "a.wav", 1979); var b = l.Wav("Old Two", "b.wav", 1979); var same = l.Wav("Agreeing", "c.wav", 1979);
        var m = l.Mp3("Old Mp3", "m.mp3"); var mSame = l.Mp3("Agreeing Mp3", "n.mp3");
        var ids = new[] { a.Id, b.Id, same.Id, m.Id, mSame.Id };
        var lib = new LibraryService(l.Env.Db);
        lib.BulkApplyFields(l.Env.T, new[] { a.Id, b.Id, m.Id }, new LibraryService.BulkFields { TitleFind = "Old", TitleReplace = "New", Genre = "Funk", ReleaseYear = 1984 });
        var svc = new ChunkSyncService(l.Env.Db);

        var p = svc.PreviewDifferences(l.Env.T, l.Env.Dir, ids);
        Assert.Equal(5, p.Checked); Assert.Empty(p.Unreadable);
        Assert.Equal(new[] { "New One", "New Two", "New Mp3" }.OrderBy(x => x), p.Differences.Select(d => d.Title).OrderBy(x => x));
        var wavDiff = p.Differences.First(d => d.Title == "New One");
        Assert.Equal("WAV chunks", wavDiff.Kind);
        Assert.Contains(wavDiff.Fields, f => f.Field == "title (CART)" && f.FileSays == "Old One" && f.LibrarySays == "New One");
        Assert.Contains(wavDiff.Fields, f => f.Field == "title (SCOT)"); Assert.Contains(wavDiff.Fields, f => f.Field == "year (SCOT)" && f.FileSays == "1979" && f.LibrarySays == "1984");
        var mp3Diff = p.Differences.First(d => d.Title == "New Mp3");
        Assert.Equal("MP3 tag", mp3Diff.Kind);
        Assert.Contains(mp3Diff.Fields, f => f.Field == "genre" && f.FileSays == "Soul" && f.LibrarySays == "Funk");
        Assert.Contains(mp3Diff.Fields, f => f.Field == "year" && f.LibrarySays == "1984");
        Assert.DoesNotContain(p.Differences, d => d.Title.StartsWith("Agreeing"));

        // a sync of exactly those songs writes exactly those files; then nothing differs
        var w = svc.SyncSongs(l.Env.T, p.Differences.Select(d => d.SongId).ToList(), l.Env.Dir);
        Assert.Equal(3, w.Written); Assert.Equal(0, w.Failed);
        var again = svc.PreviewDifferences(l.Env.T, l.Env.Dir, ids);
        Assert.Empty(again.Differences); Assert.Empty(again.Unreadable);
        Assert.Equal(Past, File.GetLastWriteTimeUtc(same.FilePath));                     // an agreeing file was never touched by any of it
    }

    [Fact]
    public void ThePreviewChangesNoByteAndNoModifiedTime_ForWavAndMp3()
    {
        using var l = new Lib();
        var a = l.Wav("Old One", "a.wav", 1979); var m = l.Mp3("Old Mp3", "m.mp3");
        new LibraryService(l.Env.Db).BulkApplyFields(l.Env.T, new[] { a.Id, m.Id }, new LibraryService.BulkFields { TitleFind = "Old", TitleReplace = "Different" });
        var files = new[] { a.FilePath, m.FilePath };
        var hashes = files.Select(Hash).ToArray();
        var p = new ChunkSyncService(l.Env.Db).PreviewDifferences(l.Env.T, l.Env.Dir);
        Assert.Equal(2, p.Differences.Count);
        for (int i = 0; i < files.Length; i++) { Assert.Equal(hashes[i], Hash(files[i])); Assert.Equal(Past, File.GetLastWriteTimeUtc(files[i])); }
        // a file another program has open for writing is still previewed (it is opened shared, read-only)
        using (var held = new FileStream(m.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal(2, new ChunkSyncService(l.Env.Db).PreviewDifferences(l.Env.T, l.Env.Dir).Differences.Count);
    }

    [Fact]
    public void UnreadableFilesAreListedSeparatelyWithAReason()
    {
        using var l = new Lib();
        var ok = l.Wav("Fine", "ok.wav");
        var missing = l.Env.Song(l.Cat, l.Art, "Missing", s => s.FilePath = Path.Combine(l.Env.Dir, "nope.wav"));
        var outside = Path.Combine(Path.GetTempPath(), $"md-outside-{Guid.NewGuid():N}.wav");
        File.Copy(ok.FilePath, outside);
        var outsideSong = l.Env.Song(l.Cat, l.Art, "Outside", s => s.FilePath = outside);
        var badPath = Path.Combine(l.Env.Dir, "bad.mp3"); File.WriteAllText(badPath, "not an mp3");
        var bad = l.Env.Song(l.Cat, l.Art, "Corrupt", s => s.FilePath = badPath);
        var lockedPath = Path.Combine(l.Env.Dir, "locked.wav"); File.Copy(ok.FilePath, lockedPath);
        var locked = l.Env.Song(l.Cat, l.Art, "Locked", s => s.FilePath = lockedPath);
        try
        {
            ChunkPreview p;
            using (new FileStream(lockedPath, FileMode.Open, FileAccess.Read, FileShare.None))
                p = new ChunkSyncService(l.Env.Db).PreviewDifferences(l.Env.T, l.Env.Dir);
            Assert.Empty(p.Differences);
            var reasons = p.Unreadable.ToDictionary(u => u.Title, u => u.Reason);
            Assert.Contains("not found", reasons["Missing"]);
            Assert.Contains("outside the music folder", reasons["Outside"]);
            Assert.NotEmpty(reasons["Corrupt"]); Assert.NotEmpty(reasons["Locked"]);
            Assert.Equal(4, reasons.Count);
        }
        finally { File.Delete(outside); }
    }

    [Fact]
    public void TheCsvQuotesEveryFieldAndListsTheUnreadableFilesToo()
    {
        var p = new ChunkPreview(2,
            new() { new ChunkDiff("1", "Title, with \"quotes\"", @"C:\m\a.wav", "WAV chunks", new() { new ChunkDiffField("title (CART)", "old\nline", "=cmd()") }) },
            new() { new ChunkUnreadable("2", "Gone", "audio file not found") }, false);
        var csv = ChunkSyncService.PreviewToCsv(p);
        Assert.StartsWith("Song,Kind,File,Field,File says,Library says,Conflict\r\n", csv);
        Assert.Contains("\"Title, with \"\"quotes\"\"\",WAV chunks,C:\\m\\a.wav,title (CART),\"old\nline\",'=cmd()", csv);   // quoted, doubled quotes, no formula
        Assert.Contains("Gone,not checked,,,audio file not found,", csv);
    }

    [Fact]
    public void A_conflict_is_a_value_the_file_holds_that_differs_and_the_csv_says_so()
    {
        Assert.True(new ChunkDiffField("title (CART)", "Old", "New").IsConflict);
        Assert.True(new ChunkDiffField("title (CART)", "missing", "New").IsConflict);   // a song really titled "missing" is still a conflict
        Assert.False(new ChunkDiffField("year (SCOT)", "", "1999").IsConflict);          // lacks a value: just filled in
        Assert.False(new ChunkDiffField("CART chunk", "missing", "will be added").IsConflict);
        var p = new ChunkPreview(1, new() { new ChunkDiff("1", "S", @"C:\m.wav", "WAV chunks", new() { new ChunkDiffField("title (CART)", "Old", "New"), new ChunkDiffField("year (SCOT)", "", "1999") }) }, new(), false);
        var csv = ChunkSyncService.PreviewToCsv(p);
        Assert.Contains("title (CART),Old,New,CONFLICT", csv);
        Assert.Contains("year (SCOT),,1999,missing", csv);
    }

    [Fact]
    public void IntroAndEomArePreviewedAndWrittenLikeTitleAndArtist_MissingThenConflict()
    {
        using var l = new Lib();
        var a = l.Wav("Timed", "t.wav", 1979);
        var b = l.Wav("Untimed", "u.wav", 1979);   // the library has no intro/EOM for this one: nothing to write
        var svc = new ChunkSyncService(l.Env.Db);
        using (var c = l.Env.Db.Open()) Db.Execute(c, "UPDATE songs SET intro_duration_ms = 1000, segue_point_ms = 2500 WHERE id = @i", new { i = a.Id });

        var p = svc.PreviewDifferences(l.Env.T, l.Env.Dir, new[] { a.Id, b.Id });
        var d = Assert.Single(p.Differences);
        Assert.Equal("Timed", d.Title);
        Assert.Contains(d.Fields, f => f.Field == "intro (CART)" && f.FileSays == "" && f.LibrarySays == "1 s" && !f.IsConflict);
        Assert.Contains(d.Fields, f => f.Field == "EOM (CART)" && f.FileSays == "" && f.LibrarySays == "2.5 s" && !f.IsConflict);
        Assert.Contains(d.Fields, f => f.Field == "intro (SCOT)" && f.LibrarySays == "1 s");
        Assert.Contains(d.Fields, f => f.Field == "EOM (SCOT)" && f.LibrarySays == "2.5 s");

        Assert.Equal(1, svc.SyncSongs(l.Env.T, new[] { a.Id, b.Id }, l.Env.Dir, timers: true).Written);
        Assert.Empty(svc.PreviewDifferences(l.Env.T, l.Env.Dir, new[] { a.Id, b.Id }).Differences);   // preview, sync, preview = empty

        // the library changes: the file now holds a different value, which is a conflict
        using (var c = l.Env.Db.Open()) Db.Execute(c, "UPDATE songs SET intro_duration_ms = 2000, segue_point_ms = 2200 WHERE id = @i", new { i = a.Id });
        var q = Assert.Single(svc.PreviewDifferences(l.Env.T, l.Env.Dir, new[] { a.Id, b.Id }).Differences);
        Assert.Contains(q.Fields, f => f.Field == "intro (CART)" && f.FileSays == "1 s" && f.LibrarySays == "2 s" && f.IsConflict);
        Assert.Contains(q.Fields, f => f.Field == "EOM (CART)" && f.FileSays == "2.5 s" && f.LibrarySays == "2.2 s" && f.IsConflict);
        Assert.Equal(1, svc.SyncSongs(l.Env.T, new[] { a.Id }, l.Env.Dir, timers: true).Written);
        Assert.Empty(svc.PreviewDifferences(l.Env.T, l.Env.Dir, new[] { a.Id, b.Id }).Differences);
    }

    [Fact]
    public void AnEditsOrTidysSyncLeavesTheFilesTimersAlone_OnlyTheExplicitWriteTouchesThem()
    {
        using var l = new Lib();
        var a = l.Wav("Timed", "t2.wav", 1979);
        using (var c = l.Env.Db.Open()) Db.Execute(c, "UPDATE songs SET intro_duration_ms = 1000 WHERE id = @i", new { i = a.Id });
        var svc = new ChunkSyncService(l.Env.Db);
        Assert.Equal(0, svc.SyncSongs(l.Env.T, new[] { a.Id }, l.Env.Dir).Written);      // the default sync is text only
        Assert.Equal(1, svc.SyncSongs(l.Env.T, new[] { a.Id }, l.Env.Dir, timers: true).Written);
    }
}
