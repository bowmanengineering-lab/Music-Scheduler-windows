using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MusicDirector.Core.Tests;

public class EomTests
{
    /// <summary>tone for toneSec at about -3 dBFS, then silence, then noise at noiseAmp, 16-bit WAV.</summary>
    private static string MakeWav(double toneSec, double silenceSec, double tailSec, double noiseAmp, int channels = 1, string? dir = null)
    {
        var path = Path.Combine(dir ?? Path.GetTempPath(), "eom-" + Guid.NewGuid().ToString("N") + ".wav");
        const int sr = 44100; var rnd = new Random(7);
        using var w = new WaveFileWriter(path, new WaveFormat(sr, 16, channels));
        void Write(double sec, Func<int, double> f)
        {
            int n = (int)(sec * sr);
            for (int i = 0; i < n; i++) { var v = (short)Math.Clamp(f(i) * short.MaxValue, short.MinValue, short.MaxValue); for (int c = 0; c < channels; c++) w.WriteSample(v / 32768f); }
        }
        Write(toneSec, i => 0.7 * Math.Sin(2 * Math.PI * 440 * i / sr));
        Write(silenceSec, _ => 0);
        Write(tailSec, _ => (rnd.NextDouble() * 2 - 1) * noiseAmp);
        return path;
    }

    [Theory]
    [InlineData(-40, 2000)]   // noise at about -60 dB is below the level: the EOM is where the tone stops
    [InlineData(-80, 4000)]   // a very sensitive level hears the noise tail, so the EOM is the end of the file
    public void EomIsTheLastPointLouderThanTheLevel(double db, int expectedMs)
    {
        var f = MakeWav(2.0, 1.0, 1.0, 0.001);
        try { Assert.InRange(EomDetector.DetectMs(f, db)!.Value, expectedMs - 80, expectedMs + 80); }
        finally { File.Delete(f); }
    }

    [Fact]
    public void StereoAndASilentFile()
    {
        var st = MakeWav(1.5, 0.5, 0, 0, channels: 2);
        var silent = MakeWav(0, 2.0, 0, 0);
        try
        {
            Assert.InRange(EomDetector.DetectMs(st, -40)!.Value, 1450, 1580);
            Assert.Null(EomDetector.DetectMs(silent, -40));            // nothing louder than the level
            Assert.Null(EomDetector.DetectMs(@"C:\no\such\file.wav", -40));   // unreadable is not an error
        }
        finally { File.Delete(st); File.Delete(silent); }
    }

    [Fact]
    public void OnlyTheLast30SecondsAreExamined_AndLevelIsClamped()
    {
        var f = MakeWav(40, 3, 0, 0);       // a 43 s file: the tone ends at 40 s, inside the examined tail
        try { Assert.InRange(EomDetector.DetectMs(f, -40)!.Value, 39900, 40080); }
        finally { File.Delete(f); }
        Assert.Equal(-90, EomDetector.ClampLevel(-500)); Assert.Equal(-6, EomDetector.ClampLevel(3)); Assert.Equal(-11, EomDetector.ClampLevel(double.NaN));
    }

    [Fact]
    public async Task Job_WritesTheEomToTheLibrary_AndLeavesSongsWithoutAudioAlone()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Cat", 1, 120); var art = env.Artist("A");
        var good = MakeWav(2.0, 1.0, 0, 0, dir: env.Dir); var silent = MakeWav(0, 2.0, 0, 0, dir: env.Dir);
        var s1 = env.Song(cat, art, "good", s => { s.FilePath = good; s.DurationMs = 3000; });
        var s2 = env.Song(cat, art, "silent", s => { s.FilePath = silent; s.DurationMs = 2000; s.SeguePointMs = 1234; });
        var job = new EomJob(env.Db, env.T, new() { (s1.Id, good), (s2.Id, silent) }, -40);
        await job.Run();
        Assert.Equal("done", job.Status); Assert.Equal(2, job.Completed);
        Assert.InRange(env.GetSong(s1.Id).SeguePointMs, 1950, 2080);
        Assert.Null(job.Results[s2.Id]);
        Assert.Equal(1234, env.GetSong(s2.Id).SeguePointMs);          // not changed when nothing was found
    }

    private static string CartCopy(string dir)
    {
        var tmp = Path.Combine(dir, "cart-" + Guid.NewGuid().ToString("N") + ".wav");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cart_head.wav"), tmp);
        return tmp;
    }

    /// <summary>A CART WAV whose eight timer slots are all empty.</summary>
    private static string EmptyCartCopy(string dir)
    {
        var f = CartCopy(dir);
        var cart = RiffParser.FindCartChunk(f)!.Value;
        using var fs = new FileStream(f, FileMode.Open, FileAccess.ReadWrite);
        fs.Seek(cart.Offset + RiffParser.CartPostTimerOffset, SeekOrigin.Begin);
        fs.Write(new byte[RiffParser.NumTimers * RiffParser.TimerSize]);
        return f;
    }

    [Fact]
    public void StoreEom_FillsAnEmptyEom_InTheLibraryAndTheCartChunk_AndKeepsTheLibraryValueWhenThereIsNoChunk()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Cat", 1, 120); var art = env.Artist("A");
        var cart = EmptyCartCopy(env.Dir); var plain = MakeWav(2, 0, 0, 0, dir: env.Dir); File.AppendAllText(plain, "xx");   // odd structure: no chunk can be added
        var withCart = env.Song(cat, art, "with cart", s => s.FilePath = cart);
        var noCart = env.Song(cat, art, "plain wav", s => s.FilePath = plain);
        using var c = env.Db.Open();
        var r1 = MusicDirector.Core.Ai.AiApplyService.StoreEom(c, withCart, 2500, true, "");
        Assert.True(r1.Saved, r1.Outcome + ": " + r1.Note); Assert.Null(r1.Note);
        var parsed = RiffParser.ParseFile(cart);
        Assert.Equal(2500, parsed.Cart!.SegueMs(parsed.Fmt!.SampleRate));
        Assert.Equal(2500, env.GetSong(withCart.Id).SeguePointMs);
        var r2 = MusicDirector.Core.Ai.AiApplyService.StoreEom(c, noCart, 1500, true, "");
        Assert.True(r2.Saved); Assert.NotNull(r2.Note);                // no CART chunk in that file
        Assert.Equal(1500, env.GetSong(noCart.Id).SeguePointMs);       // the library value is kept anyway
        withCart.DurationMs = 1000; withCart.SeguePointMs = 0;
        Assert.Equal("refused", MusicDirector.Core.Ai.AiApplyService.StoreEom(c, withCart, 2000, true, "").Outcome);
    }

    [Fact]
    public void StoreEom_NeverReplacesAnExistingEom_NotInTheLibrary_NotInTheFile_NotOneSavedMeanwhile()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Cat", 1, 120); var art = env.Artist("A");
        // 1. the library already has one
        var f1 = EmptyCartCopy(env.Dir); RiffParser.WriteCartSegueMs(f1, 1111);
        var s1 = env.Song(cat, art, "lib", s => { s.FilePath = f1; s.SeguePointMs = 3000; });
        // 2. only the file's chunk has one: it is adopted into the empty library field, the file keeps its value
        var f2 = EmptyCartCopy(env.Dir); RiffParser.WriteCartSegueMs(f2, 1234);
        var s2 = env.Song(cat, art, "file", s => s.FilePath = f2);
        // 3. the song was read as empty, then someone saved an EOM before the job wrote
        var f3 = EmptyCartCopy(env.Dir);
        var s3 = env.Song(cat, art, "race", s => s.FilePath = f3);
        using var c = env.Db.Open();
        Assert.True(MusicDirector.Core.Ai.AiApplyService.StoreEom(c, s1, 9000, true, "").Kept);
        Assert.Equal(3000, env.GetSong(s1.Id).SeguePointMs);
        Assert.InRange(SegueOf(f1, 0), 1108, 1112);                              // file 1 still says 1111
        Assert.True(MusicDirector.Core.Ai.AiApplyService.StoreEom(c, s2, 9000, true, "").Kept);
        Assert.InRange(env.GetSong(s2.Id).SeguePointMs, 1233, 1235);
        Assert.InRange(SegueOf(f2, 0), 1233, 1235);                      // not 9000
        MusicDirector.Core.Data.Db.Execute(c, "UPDATE songs SET segue_point_ms = 4000 WHERE id = @id", new { id = s3.Id });
        Assert.True(MusicDirector.Core.Ai.AiApplyService.StoreEom(c, s3, 9000, true, "").Kept);   // s3 object still says 0: the guarded update refuses
        Assert.Equal(4000, env.GetSong(s3.Id).SeguePointMs);
        Assert.Equal(0, SegueOf(f3, 0));                                  // file 3 was never written
    }

    [Fact]
    public void StoreEom_WhenAskedToReanalyse_ReplacesTheLibraryAndTheFilesValue()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Cat", 1, 120); var art = env.Artist("A");
        var f = EmptyCartCopy(env.Dir); RiffParser.WriteCartSegueMs(f, 1111);
        var song = env.Song(cat, art, "again", s => { s.FilePath = f; s.SeguePointMs = 3000; s.DurationMs = 5000; });
        using var c = env.Db.Open();
        var r = MusicDirector.Core.Ai.AiApplyService.StoreEom(c, song, 2500, true, "", replace: true);
        Assert.True(r.Saved);
        Assert.Equal(2500, env.GetSong(song.Id).SeguePointMs);
        Assert.InRange(SegueOf(f, 0), 2497, 2503);
        // out-of-range values are still refused when replacing
        Assert.Equal("refused", MusicDirector.Core.Ai.AiApplyService.StoreEom(c, env.GetSong(song.Id), 9000, true, "", replace: true).Outcome);
    }

    private static int SegueOf(string path, int fallback)
    {
        var p = RiffParser.ParseFile(path);
        return p.Cart is { } cart && p.Fmt is { } fmt ? (cart.SegueMs(fmt.SampleRate) ?? fallback) : fallback;
    }

    [Fact]
    public void ApplyIntros_CanKeepTheLibraryValueWhenTheChunkIsMissing()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Cat", 1, 120); var art = env.Artist("A");
        var cart = CartCopy(env.Dir); var plain = MakeWav(2, 0, 0, 0, dir: env.Dir); File.AppendAllText(plain, "xx");   // odd structure: no chunk can be added
        var a = env.Song(cat, art, "a", s => s.FilePath = cart); var b = env.Song(cat, art, "b", s => s.FilePath = plain);
        var svc = new MusicDirector.Core.Ai.AiApplyService(env.Db);
        var entries = new[] { new MusicDirector.Core.Ai.AiApplyService.IntroEntry(a.Id, 900), new MusicDirector.Core.Ai.AiApplyService.IntroEntry(b.Id, 800) };
        var strict = svc.ApplyIntros(env.T, entries, true, "");
        Assert.Equal(1, strict.CartWrites); Assert.Single(strict.Errors);
        Assert.Null(env.GetSong(b.Id).IntroDurationMs);               // old behaviour: not applied without the chunk
        var lenient = svc.ApplyIntros(env.T, entries, true, "", keepLibraryValueWhenCartFails: true);
        Assert.Equal(2, lenient.Applied); Assert.Equal(800, env.GetSong(b.Id).IntroDurationMs);
    }

    [Fact]
    public void AWavWithoutACartChunkGetsOne_WhenItsIntroAndEomAreSaved()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Cat", 1, 120); var art = env.Artist("Some Artist");
        var plain = MakeWav(3, 0, 0, 0, dir: env.Dir);
        var s = env.Song(cat, art, "Plain Song", x => { x.FilePath = plain; x.CutId = "XM01"; x.DurationMs = 3000; });
        var svc = new MusicDirector.Core.Ai.AiApplyService(env.Db);
        var r = svc.ApplyIntros(env.T, new[] { new MusicDirector.Core.Ai.AiApplyService.IntroEntry(s.Id, 900) }, true, "");
        Assert.Equal(1, r.CartWrites); Assert.Empty(r.Errors);
        using var c = env.Db.Open();
        Assert.True(MusicDirector.Core.Ai.AiApplyService.StoreEom(c, env.GetSong(s.Id), 2000, true, "").Saved);
        var parsed = RiffParser.ParseFile(plain);
        Assert.Equal(900, parsed.Cart!.IntroMs(parsed.Fmt!.SampleRate));
        Assert.Equal(2000, parsed.Cart!.SegueMs(parsed.Fmt!.SampleRate));
        Assert.Equal("Plain Song", parsed.Cart!.Title); Assert.Equal("Some Artist", parsed.Cart!.Artist); Assert.Equal("XM01", parsed.Cart!.CutId);
    }

    [Fact]
    public void CartWriteOnALockedOrReadOnlyFile_ReturnsAFailureInsteadOfThrowing()
    {
        var f = EmptyCartCopy(Path.GetTempPath());
        try
        {
            using (var held = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read))   // a player holding the file open
            {
                var r = RiffParser.WriteCartSegueMs(f, 2000);
                Assert.False(r.Ok); Assert.Contains("in use", r.Detail);
            }
            File.SetAttributes(f, FileAttributes.ReadOnly);
            Assert.False(RiffParser.WriteCartSegueMs(f, 2000).Ok);
            File.SetAttributes(f, FileAttributes.Normal);
            Assert.True(RiffParser.WriteCartSegueMs(f, 2000).Ok);                                   // and works once it is free
        }
        finally { File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); }
    }

    [Fact]
    public void TheCartWriterRefusesToReplaceATimerThatIsSet_WhenAsked()
    {
        var f = CartCopy(Path.GetTempPath());   // the fixture already carries an EOM
        try
        {
            var before = SegueOf(f, 0); Assert.True(before > 0);
            var r = RiffParser.WriteCartSegueMs(f, before + 3000, onlyIfEmpty: true);
            Assert.False(r.Ok); Assert.Equal(RiffParser.TimerAlreadySet, r.Detail);
            Assert.Equal(before, SegueOf(f, 0));
            Assert.True(RiffParser.WriteCartSegueMs(f, 4000).Ok);   // a deliberate edit still replaces it
        }
        finally { File.Delete(f); }
    }
}
