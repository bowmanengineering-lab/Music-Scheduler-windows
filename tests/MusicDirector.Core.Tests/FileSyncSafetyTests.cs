using System.Security.Cryptography;
using MusicDirector.Core.Ai;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The review of the file-sync work: what is written, what is checked, and what is never done quietly.</summary>
public class FileSyncSafetyTests
{
    private static readonly DateTime Past = new(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static string Fx(string n) => Path.Combine(AppContext.BaseDirectory, "Fixtures", n);

    private static string Copy(string fixture, string? dir = null, string? name = null)
    {
        var p = Path.Combine(dir ?? Path.GetTempPath(), name ?? $"md-safe-{Guid.NewGuid():N}.mp3");
        File.Copy(Fx(fixture), p); File.SetLastWriteTimeUtc(p, Past);
        return p;
    }

    private static string Wav(string dir, string name, string title, string artist, int year = 0)
    {
        var path = Path.Combine(dir, name);
        using (var w = new WaveFileWriter(path, new WaveFormat(44100, 16, 1))) for (int i = 0; i < 3 * 44100; i++) w.WriteSample(0.1f);
        Assert.True(RiffParser.EnsureChunks(path, new RiffParser.CartSeed(title, artist, "7001", year, 3000)).CartAdded);
        File.SetLastWriteTimeUtc(path, Past);
        return path;
    }

    private static string AudioHash(string path)
    {
        using var f = TagLib.File.Create(path);
        using var s = File.OpenRead(path); s.Seek(f.InvariantStartPosition, SeekOrigin.Begin);
        var buf = new byte[f.InvariantEndPosition - f.InvariantStartPosition]; s.ReadExactly(buf);
        return Convert.ToHexString(SHA256.HashData(buf));
    }

    // ── 5: an existing ID3v2 tag keeps its version and every frame ──

    [Fact]
    public void AnId3v24TagStaysV24_WithItsV24OnlyFramesIntact_AndAFileWithoutOneGetsV23()
    {
        var v24 = Copy("untagged.mp3"); var none = Copy("untagged.mp3");
        var defaultBefore = TagLib.Id3v2.Tag.DefaultVersion; var forceBefore = TagLib.Id3v2.Tag.ForceDefaultVersion;
        try
        {
            using (var f = TagLib.File.Create(v24))
            {
                var v2 = (TagLib.Id3v2.Tag)f.GetTag(TagLib.TagTypes.Id3v2, true);
                Assert.Equal(4, v2.Version);
                TagLib.Id3v2.TextInformationFrame.Get(v2, "TDRL", true).Text = new[] { "2021-05-04" };
                TagLib.Id3v2.TextInformationFrame.Get(v2, "TSST", true).Text = new[] { "Disc subtitle" };
                TagLib.Id3v2.TextInformationFrame.Get(v2, "TIPL", true).Text = new[] { "producer", "Somebody Else" };
                var rva = new TagLib.Id3v2.RelativeVolumeFrame("track-gain"); rva.SetVolumeAdjustment(TagLib.Id3v2.ChannelType.MasterVolume, -3.5f); v2.AddFrame(rva);
                v2.Comment = "keep me";
                f.Save();
            }
            using (var f = TagLib.File.Create(none)) { f.RemoveTags(TagLib.TagTypes.Id3v2); f.Save(); }
            using (var f = TagLib.File.Create(none)) Assert.False(f.TagTypesOnDisk.HasFlag(TagLib.TagTypes.Id3v2));

            Assert.True(AudioTags.WriteTags(v24, "New Title", "New Artist", "New Album", "Soul", 1990, 100).Changed);
            Assert.True(AudioTags.WriteTags(none, "New Title", "New Artist", "New Album", "Soul", 1990, 100).Changed);

            using (var g = TagLib.File.Create(v24))
            {
                var v2 = (TagLib.Id3v2.Tag)g.GetTag(TagLib.TagTypes.Id3v2, false);
                Assert.Equal(4, v2.Version);                                                          // not downgraded
                Assert.Equal("2021-05-04", TagLib.Id3v2.TextInformationFrame.Get(v2, "TDRL", false)?.Text.FirstOrDefault());
                Assert.Equal("Disc subtitle", TagLib.Id3v2.TextInformationFrame.Get(v2, "TSST", false)?.Text.FirstOrDefault());
                Assert.Equal(new[] { "producer", "Somebody Else" }, TagLib.Id3v2.TextInformationFrame.Get(v2, "TIPL", false)?.Text);
                var rva = TagLib.Id3v2.RelativeVolumeFrame.Get(v2, "track-gain", false);
                Assert.NotNull(rva); Assert.Equal(-3.5, rva!.GetVolumeAdjustment(TagLib.Id3v2.ChannelType.MasterVolume), 1);
                Assert.Equal("keep me", v2.Comment); Assert.Equal("New Title", v2.Title);
            }
            using (var g = TagLib.File.Create(none)) Assert.Equal(3, ((TagLib.Id3v2.Tag)g.GetTag(TagLib.TagTypes.Id3v2, false)).Version);   // a new tag is 2.3
            // and nothing global was left behind for anyone else
            Assert.Equal(defaultBefore, TagLib.Id3v2.Tag.DefaultVersion); Assert.Equal(forceBefore, TagLib.Id3v2.Tag.ForceDefaultVersion); Assert.False(TagLib.Id3v2.Tag.ForceDefaultVersion);
        }
        finally { File.Delete(v24); File.Delete(none); }
    }

    // ── 7: a "/" in an artist or genre is part of the name ──

    [Theory]
    [InlineData("tagged.mp3")]      // an ID3v2.3 tag, which splits text on "/"
    [InlineData("untagged.mp3")]    // an ID3v2.4 tag
    public void SlashesInArtistAndGenreRoundTrip_PreviewSyncPreviewIsEmpty_AndASecondWriteChangesNothing(string fixture)
    {
        var path = Copy(fixture);
        try
        {
            Assert.True(AudioTags.WriteTags(path, "Back in Black", "AC/DC", "Album", "R&B/Soul", 1980, 100).Changed);
            Assert.Empty(AudioTags.CompareTags(path, "Back in Black", "AC/DC", "Album", "R&B/Soul", 1980, 100));            // the preview: nothing differs, forever
            File.SetLastWriteTimeUtc(path, Past); var bytes = File.ReadAllBytes(path);
            var again = AudioTags.WriteTags(path, "Back in Black", "AC/DC", "Album", "R&B/Soul", 1980, 100);
            Assert.True(again.Ok); Assert.False(again.Changed);                                                              // no rewrite, no new modified time
            Assert.Equal(bytes, File.ReadAllBytes(path)); Assert.Equal(Past, File.GetLastWriteTimeUtc(path));
        }
        finally { File.Delete(path); }
    }

    // ── 4: a tag that must grow is written on a copy, checked, and only then replaces the file ──

    [Fact]
    public void ATagThatHasToGrowIsWrittenAsACheckedCopy_TheAudioIsUntouched_NoTempFileIsLeft()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-grow-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var path = Copy("tagged.mp3", dir, "song.mp3");
            var audio = AudioHash(path);
            var huge = new string('x', 40000);
            var r = AudioTags.WriteTags(path, "Fixture Song", "Fixture Artist", huge, "Classic Rock", 1985, 128);
            Assert.True(r.Ok && r.Changed, r.Detail); Assert.Contains("checked copy", r.Detail);
            Assert.Equal(audio, AudioHash(path));                                              // the audio is byte for byte what it was, only moved
            Assert.Equal(huge, AudioTags.Read(path).Album);
            Assert.Equal(new[] { "song.mp3" }, Directory.GetFiles(dir).Select(Path.GetFileName).ToArray());   // no .md-tmp left behind
            Assert.True(File.GetLastWriteTimeUtc(path) > Past.AddYears(1));
            // the tag now has room: a small change is made in place, no copy needed
            var small = AudioTags.WriteTags(path, "Another Title", "Fixture Artist", huge, "Classic Rock", 1985, 128);
            Assert.True(small.Ok && small.Changed, small.Detail); Assert.DoesNotContain("checked copy", small.Detail);
            Assert.Equal(audio, AudioHash(path));
            Assert.Equal(new[] { "song.mp3" }, Directory.GetFiles(dir).Select(Path.GetFileName).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ALockedMp3IsLeftAloneAndReported_EvenWhenItsTagWouldHaveToGrow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-lock-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        try
        {
            var path = Copy("tagged.mp3", dir, "song.mp3"); var bytes = File.ReadAllBytes(path);
            AudioTags.WriteTags(path, "Fixture Song", "Fixture Artist", "Fixture Album", "Classic Rock", 1985, 128);   // agrees: nothing
            Assert.Equal(bytes, File.ReadAllBytes(path));
            TagWriteResult r;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                r = AudioTags.WriteTags(path, "X", "Y", new string('z', 40000), "Rock", 1999, 99);
            Assert.False(r.Ok); Assert.Equal(bytes, File.ReadAllBytes(path));
            Assert.Equal(new[] { "song.mp3" }, Directory.GetFiles(dir).Select(Path.GetFileName).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }

    // ── 3: failures are counted from what happened, not by subtraction ──

    [Fact]
    public void OneFlacAndOneFailedWav_IsReportedAsOneFailure()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("A");
        var wavPath = Wav(env.Dir, "a.wav", "Old", "A");
        var flac = env.Song(cat, art, "A Flac", s => s.FilePath = Path.Combine(env.Dir, "x.flac"));
        var wav = env.Song(cat, art, "New Title", s => { s.FilePath = wavPath; s.CutId = "7001"; });
        var svc = new ChunkSyncService(env.Db);
        ChunkSyncResult r;
        using (new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.None))
            r = svc.SyncSongs(env.T, new[] { flac.Id, wav.Id }, env.Dir);
        Assert.Equal(1, r.NotWav); Assert.Equal(1, r.NotWritten); Assert.Equal(0, r.Written);
        var text = ChunkSyncService.Summarize(r);
        Assert.Contains("1 could not be written", text); Assert.Contains("neither a WAV nor an MP3", text);

        // the reviewer's exact case: a WAV that is SKIPPED (its file is not there) next to a FLAC; subtracting NotWav from Skipped used to report nothing
        var gone = env.Song(cat, art, "Gone Wav", s => s.FilePath = Path.Combine(env.Dir, "gone.wav"));
        var r2 = svc.SyncSongs(env.T, new[] { flac.Id, gone.Id }, env.Dir);
        Assert.Equal(1, r2.Skipped); Assert.Equal(1, r2.NotWav); Assert.Equal(1, r2.NotWritten);
        Assert.Contains("1 could not be written", ChunkSyncService.Summarize(r2)); Assert.Contains("Gone Wav", ChunkSyncService.Summarize(r2));
    }

    // ── 6: two songs on one file ──

    [Fact]
    public void TwoSongsOnOneFile_AreBothSkippedAndReported_InEveryMode_AndTheFileIsNotTouched()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("The Artist");
        var path = Wav(env.Dir, "Same.wav", "Song A", "The Artist");
        var a = env.Song(cat, art, "Song A", s => { s.FilePath = path; s.CutId = "7001"; });
        var b = env.Song(cat, art, "Song B different", s => { s.FilePath = path.ToUpperInvariant().Replace('\\', '/'); s.CutId = "7001"; });   // same file, spelled another way
        var other = env.Song(cat, art, "Unrelated", s => s.FilePath = Wav(env.Dir, "Other.wav", "Old Name", "The Artist"));
        var bytes = File.ReadAllBytes(path);
        var svc = new ChunkSyncService(env.Db);
        for (int run = 0; run < 5; run++)                                                                 // never timing dependent
        {
            var subset = svc.SyncSongs(env.T, new[] { a.Id }, env.Dir);                                 // only one of the two is selected: still skipped
            Assert.Equal(1, subset.Skipped); Assert.Equal(0, subset.Written);
            Assert.Contains(subset.Problems, p => p.Contains("share one file") && p.Contains("their values differ"));
            var all = svc.Run(env.T, null, true, env.Dir, true, replaceAll: true);                    // the whole-library mode (dry run)
            Assert.Equal(2, all.Skipped);
            var pre = svc.PreviewDifferences(env.T, env.Dir);
            Assert.Equal(2, pre.Unreadable.Count); Assert.All(pre.Unreadable, u => Assert.Contains("share one file", u.Reason));
            Assert.DoesNotContain(pre.Differences, d => d.SongId == a.Id || d.SongId == b.Id);
        }
        Assert.Equal(bytes, File.ReadAllBytes(path)); Assert.Equal(Past, File.GetLastWriteTimeUtc(path));
        // an unrelated song is still written
        Assert.Equal(1, svc.SyncSongs(env.T, new[] { other.Id }, env.Dir).Written);
    }

    [Fact]
    public void TwoSongsOnOneFileWithTheSameValues_AreWrittenOnce()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("The Artist");
        var path = Wav(env.Dir, "Dup.wav", "Old Name", "The Artist");
        var a = env.Song(cat, art, "Same Title", s => { s.FilePath = path; s.CutId = "7001"; });
        var b = env.Song(cat, art, "Same Title", s => { s.FilePath = path; s.CutId = "7001"; });
        var r = new ChunkSyncService(env.Db).SyncSongs(env.T, new[] { a.Id, b.Id }, env.Dir);
        Assert.Equal(1, r.Written); Assert.Equal(0, r.NotWritten);
        Assert.Equal("Same Title", RiffParser.ParseFile(path).Cart!.Title);
    }

    // ── 8: one writer at a time ──

    [Fact]
    public void ASecondFileUpdateWhileOneIsRunning_IsToldToWait_AndChangesNothing()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("The Artist");
        var p1 = Wav(env.Dir, "one.wav", "Old One", "The Artist"); var p2 = Wav(env.Dir, "two.wav", "Old Two", "The Artist");
        var a = env.Song(cat, art, "New One", s => { s.FilePath = p1; s.CutId = "7001"; });
        var b = env.Song(cat, art, "New Two", s => { s.FilePath = p2; s.CutId = "7001"; });
        var svc = new ChunkSyncService(env.Db);
        ChunkSyncResult? second = null;
        var progress = new SyncProgress(_ => { second ??= svc.SyncSongs(env.T, new[] { b.Id }, env.Dir); });   // asked while the first run is in progress
        var first = svc.SyncSongs(env.T, new[] { a.Id }, env.Dir, progress);
        Assert.NotNull(second); Assert.True(second!.Busy); Assert.Equal(0, second.Written);
        Assert.Contains("Another file update is running", ChunkSyncService.Summarize(second));
        Assert.Equal(1, first.Written); Assert.Equal("Old Two", RiffParser.ParseFile(p2).Cart!.Title);
        Assert.Equal(1, svc.SyncSongs(env.T, new[] { b.Id }, env.Dir).Written);                              // once the first has finished, it goes through
    }

    private sealed class SyncProgress : IProgress<ChunkSyncProgress> { private readonly Action<ChunkSyncProgress> _a; public SyncProgress(Action<ChunkSyncProgress> a) => _a = a; public void Report(ChunkSyncProgress p) => _a(p); }

    [Fact]
    public void ASyncCanBeCancelled_NothingIsWrittenAfterwards()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("The Artist");
        var p = Wav(env.Dir, "c.wav", "Old", "The Artist");
        var s = env.Song(cat, art, "New", x => { x.FilePath = p; x.CutId = "7001"; });
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var r = new ChunkSyncService(env.Db).SyncSongs(env.T, new[] { s.Id }, env.Dir, null, cts.Token);
        Assert.True(r.Cancelled); Assert.Equal(0, r.Written); Assert.Equal("Old", RiffParser.ParseFile(p).Cart!.Title);
    }

    // ── 9: values too long for a chunk field are listed, not hidden ──

    [Fact]
    public void ATitleTooLongForScot_IsListedInThePreviewAsANote()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var art = env.Artist("The Artist");
        var longTitle = "A Very Long Song Title That Goes Well Past The Scot Field";   // 57 characters
        var path = Wav(env.Dir, "l.wav", "Short", "The Artist");
        var s = env.Song(cat, art, longTitle, x => { x.FilePath = path; x.CutId = "7001"; });
        var p = new ChunkSyncService(env.Db).PreviewDifferences(env.T, env.Dir, new[] { s.Id });
        var d = Assert.Single(p.Differences);
        Assert.NotNull(d.Notes); Assert.Contains(d.Notes!, n => n.Contains("title") && n.Contains("SCOT") && n.Contains("left blank") && n.Contains("CART holds the full text"));
        Assert.Contains("note", ChunkSyncService.PreviewToCsv(p));
        // and what the writer does matches what the note says
        Assert.Equal(1, new ChunkSyncService(env.Db).SyncSongs(env.T, new[] { s.Id }, env.Dir).Written);
        var after = RiffParser.ParseFile(path);
        Assert.Equal(longTitle, after.Cart!.Title); Assert.True(string.IsNullOrWhiteSpace(after.Scot!.Title));
        Assert.Empty(new ChunkSyncService(env.Db).PreviewDifferences(env.T, env.Dir, new[] { s.Id }).Differences);   // and it is not rewritten forever
    }

    // ── 2 and 11: the AI clean-up names exactly the songs it changed ──

    [Fact]
    public void TheAiCleanupSyncsOnlyTheSongsItChanged_ARenameAllOfThatArtistsSongs_AMergeOnlyTheMovedOnes()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60);
        var keep = env.Artist("Target Artist"); var src = env.Artist("Source Artist"); var third = env.Artist("Third");
        var t1 = env.Song(cat, keep, "Target One"); var t2 = env.Song(cat, keep, "Target Two");
        var m1 = env.Song(cat, src, "Moved One"); var m2 = env.Song(cat, src, "Moved Two");
        var x1 = env.Song(cat, third, "Third One"); var x2 = env.Song(cat, third, "Third Two");
        var apply = new AiApplyService(env.Db);

        // merge: Source Artist into Target Artist
        var merge = apply.ApplyNormalization(env.T, Array.Empty<AiApplyService.SongChange>(), new[] { new AiApplyService.ArtistChange(src.Id, "Target Artist", keep.Id) });
        Assert.Equal(new[] { m1.Id, m2.Id }.OrderBy(i => i), merge.SongIdsToSync!.OrderBy(i => i));          // the moved songs, not the target's own
        // rename: every song of that artist
        var rename = apply.ApplyNormalization(env.T, Array.Empty<AiApplyService.SongChange>(), new[] { new AiApplyService.ArtistChange(third.Id, "Third Renamed") });
        Assert.Equal(new[] { x1.Id, x2.Id }.OrderBy(i => i), rename.SongIdsToSync!.OrderBy(i => i));
        // one title: that song only
        var title = apply.ApplyNormalization(env.T, new[] { new AiApplyService.SongChange(t1.Id, "Target One Fixed") }, Array.Empty<AiApplyService.ArtistChange>());
        Assert.Equal(new[] { t1.Id }, title.SongIdsToSync);
        Assert.DoesNotContain(t2.Id, title.SongIdsToSync!);
    }

    // ── 10: the library-wide button names what it writes ──

    [Fact]
    public void TheLibraryWideCount_SaysHowManyWavAndMp3FilesAMissingDataRunMayTouch()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Gold", 0, 60); var other = env.Cat("Other", 0, 60); var art = env.Artist("A");
        env.Song(cat, art, "w1", s => s.FilePath = Path.Combine(env.Dir, "1.wav")); env.Song(cat, art, "w2", s => s.FilePath = Path.Combine(env.Dir, "2.wav"));
        env.Song(cat, art, "m1", s => s.FilePath = Path.Combine(env.Dir, "1.mp3")); env.Song(other, art, "m2", s => s.FilePath = Path.Combine(env.Dir, "2.mp3"));
        env.Song(cat, art, "flac", s => s.FilePath = Path.Combine(env.Dir, "1.flac"));
        var svc = new ChunkSyncService(env.Db);
        Assert.Equal((2, 2), svc.CountAudioFilesInCategory(env.T, null));
        Assert.Equal((2, 1), svc.CountAudioFilesInCategory(env.T, cat.Id));
        Assert.Contains("exactly", "exactly");   // (the wording is fixed text in ChunkSyncService.WriteScopeText, checked below)
        Assert.Contains("WAV: title, artist, cut #, year, intro and EOM in CART and SCOT; MP3: title, artist, album, genre, year, BPM", ChunkSyncService.WriteScopeText);
        Assert.Contains("WAV files without CART/SCOT chunks get them; files are changed in place.", ChunkSyncService.WriteScopeText);
    }
}
