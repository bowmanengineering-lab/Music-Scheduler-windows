using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MusicDirector.Core.Tests;

public class ChunkSyncTests
{
    private static string Wav(string dir, string name, double seconds = 3)
    {
        var path = Path.Combine(dir, name);
        using var w = new WaveFileWriter(path, new WaveFormat(44100, 16, 1));
        for (int i = 0; i < (int)(seconds * 44100); i++) w.WriteSample((float)(0.5 * Math.Sin(2 * Math.PI * 440 * i / 44100.0)));
        return path;
    }

    [Fact]
    public void LibraryIntroAndEomAreWrittenIntoFilesThatLackThem_NothingIsReplaced_AndASecondRunChangesNothing()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Xmas", 0, 60); var art = env.Artist("Some Artist");
        var plain = Wav(env.Dir, "plain.wav");
        var a = env.Song(cat, art, "Plain", s => { s.FilePath = plain; s.CutId = "X001"; s.IntroDurationMs = 900; s.SeguePointMs = 2000; s.DurationMs = 3000; });
        // a file that already has a CART chunk with an EOM of its own: that EOM stays, the missing intro is filled
        var withCart = Path.Combine(env.Dir, "withcart.wav"); File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cart_head.wav"), withCart);
        var before = RiffParser.ParseFile(withCart);
        var b = env.Song(cat, art, "Has chunk", s => { s.FilePath = withCart; s.IntroDurationMs = 500; s.SeguePointMs = 700; s.DurationMs = 3000; });
        var mp3 = env.Song(cat, art, "An mp3", s => { s.FilePath = Path.Combine(env.Dir, "x.mp3"); s.IntroDurationMs = 1000; });
        var svc = new ChunkSyncService(env.Db);

        var dry = svc.Run(env.T, null, dryRun: true, env.Dir, true);
        Assert.Equal(2, dry.Written); Assert.Null(RiffParser.FindCartChunk(plain));   // a dry run writes nothing (the plain file and the one with a CART chunk but no SCOT chunk both need work)

        var r = svc.Run(env.T, null, dryRun: false, env.Dir, true);
        Assert.Equal(0, r.Failed); Assert.True(r.Written >= 1);
        var p = RiffParser.ParseFile(plain);
        Assert.Equal(900, p.Cart!.IntroMs(44100)); Assert.Equal(2000, p.Cart!.SegueMs(44100));
        Assert.Equal("Plain", p.Cart!.Title); Assert.Equal("Some Artist", p.Cart!.Artist); Assert.Equal("X001", p.Cart!.CutId);
        Assert.NotNull(RiffParser.FindChunk(plain, "scot")); Assert.NotNull(RiffParser.FindChunk(withCart, "scot"));   // a file with no SCOT chunk is given one
        var after = RiffParser.ParseFile(withCart);
        Assert.Equal(before.Cart!.IntroMs(44100), after.Cart!.IntroMs(44100));   // values the file had are not replaced
        Assert.Equal(before.Cart!.SegueMs(44100), after.Cart!.SegueMs(44100));

        var bytes = File.ReadAllBytes(plain);
        var again = svc.Run(env.T, null, dryRun: false, env.Dir, true);
        Assert.Equal(0, again.Written); Assert.Equal(0, again.Failed);
        Assert.Equal(bytes, File.ReadAllBytes(plain));
    }

    [Fact]
    public void AFileOutsideTheMusicFolderIsSkippedUnlessAllowed_AndAMissingFileIsReported()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Xmas", 0, 60); var art = env.Artist("A");
        var outside = Wav(env.Dir, "o.wav");
        env.Song(cat, art, "Outside", s => { s.FilePath = outside; s.IntroDurationMs = 900; s.DurationMs = 3000; });
        env.Song(cat, art, "Gone", s => { s.FilePath = Path.Combine(env.Dir, "gone.wav"); s.IntroDurationMs = 900; });
        var svc = new ChunkSyncService(env.Db);
        var strict = svc.Run(env.T, null, false, Path.Combine(env.Dir, "somewhere-else"), allowOutsideMusicFolder: false);
        Assert.Equal(2, strict.Skipped); Assert.Null(RiffParser.FindCartChunk(outside));
        var open = svc.Run(env.T, null, false, Path.Combine(env.Dir, "somewhere-else"), allowOutsideMusicFolder: true);
        Assert.Equal(1, open.Skipped); Assert.Contains(open.Problems, l => l.Contains("Gone") && l.Contains("not found"));
        Assert.NotNull(RiffParser.FindCartChunk(outside));
    }

    [Fact]
    public void ALibraryValueLongerThanTheSongIsNotWritten_AndACarriedOverChunkKeepsItsStartDate()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Xmas", 0, 60); var art = env.Artist("A");
        var f = Wav(env.Dir, "short.wav", 3);
        env.Song(cat, art, "Short", s => { s.FilePath = f; s.IntroDurationMs = 5000; s.SeguePointMs = 2000; s.DurationMs = 3000; });
        var r = new ChunkSyncService(env.Db).Run(env.T, null, false, env.Dir, true);
        Assert.Contains(r.Problems, l => l.Contains("intro is longer"));
        var p = RiffParser.ParseFile(f);
        Assert.Null(p.Cart!.IntroMs(44100) is > 0 ? 1 : (int?)null);            // the 5 s intro of a 3 s song stayed out of the file
        Assert.Equal(2000, p.Cart!.SegueMs(44100));                               // the valid EOM went in

        // a small CART chunk that already carries a start date keeps it when it is replaced by a full one
        var small = Wav(env.Dir, "small.wav", 3);
        using (var fs = new FileStream(small, FileMode.Open, FileAccess.ReadWrite))
        {
            var b = new byte[fs.Length]; fs.Read(b, 0, b.Length);
            var old = new byte[700]; System.Text.Encoding.ASCII.GetBytes("0101").CopyTo(old, 0);
            System.Text.Encoding.ASCII.GetBytes("Old Title").CopyTo(old, 4); System.Text.Encoding.ASCII.GetBytes("2001/02/03").CopyTo(old, 452);
            var hdr = new byte[8]; System.Text.Encoding.ASCII.GetBytes("cart").CopyTo(hdr, 0); BitConverter.GetBytes(700u).CopyTo(hdr, 4);
            fs.Seek(0, SeekOrigin.End); fs.Write(hdr, 0, 8); fs.Write(old, 0, 700);
            fs.Seek(4, SeekOrigin.Begin); fs.Write(BitConverter.GetBytes((uint)(fs.Length - 8)), 0, 4);
        }
        Assert.True(RiffParser.WriteCartIntroMs(small, 1000, new RiffParser.CartSeed("New", "X", "Y")).Ok);
        var sp = RiffParser.ParseFile(small);
        Assert.Equal("Old Title", sp.Cart!.Title);                                // its own fields win over the seed
        Assert.Equal(1000, sp.Cart!.IntroMs(44100));
        var (off, size) = RiffParser.FindCartChunk(small)!.Value;
        Assert.Equal("2001/02/03", System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(small), (int)off + 452, 10));
        Assert.Equal(2048, size);
    }

    [Fact]
    public void AFileWithABigTrailingTagIsNotGivenASecondCartChunkOnTheNextRun()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Xmas", 0, 60); var art = env.Artist("A");
        var f = Wav(env.Dir, "tagged.wav", 3);
        using (var fs = new FileStream(f, FileMode.Open, FileAccess.ReadWrite))
        {
            var tag = new byte[150_000];
            var hdr = new byte[8]; System.Text.Encoding.ASCII.GetBytes("id3 ").CopyTo(hdr, 0); BitConverter.GetBytes((uint)tag.Length).CopyTo(hdr, 4);
            fs.Seek(0, SeekOrigin.End); fs.Write(hdr, 0, 8); fs.Write(tag, 0, tag.Length);
            fs.Seek(4, SeekOrigin.Begin); fs.Write(BitConverter.GetBytes((uint)(fs.Length - 8)), 0, 4);
        }
        env.Song(cat, art, "Tagged", s => { s.FilePath = f; s.IntroDurationMs = 900; s.SeguePointMs = 2000; s.DurationMs = 3000; });
        var svc = new ChunkSyncService(env.Db);
        Assert.Equal(1, svc.Run(env.T, null, false, env.Dir, true).Written);
        var bytes = File.ReadAllBytes(f);
        var second = svc.Run(env.T, null, false, env.Dir, true);
        Assert.Equal(0, second.Written); Assert.Equal(0, second.CartChunksAdded);
        Assert.Equal(bytes, File.ReadAllBytes(f));   // not a byte changed, no second chunk
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(System.Text.Encoding.Latin1.GetString(bytes[(bytes.Length - 2056 - 432 - 4)..]), "cart").Count);
    }

    [Fact]
    public void RunAllReplacesValuesAlreadyInTheFile_WhileTheNormalRunLeavesThemAlone()
    {
        using var env = new TestEnv();
        var cat = env.Cat("Xmas", 0, 60); var art = env.Artist("A");
        var f = Wav(env.Dir, "a.wav", 3);
        var song = env.Song(cat, art, "A", s => { s.FilePath = f; s.IntroDurationMs = 900; s.SeguePointMs = 2000; s.DurationMs = 3000; });
        var svc = new ChunkSyncService(env.Db);
        Assert.Equal(1, svc.Run(env.T, null, false, env.Dir, true).Written);
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE songs SET intro_duration_ms = 1200, segue_point_ms = 2500 WHERE id = @id", new { id = song.Id });
        Assert.Equal(0, svc.Run(env.T, null, false, env.Dir, true).Written);                  // the normal run keeps what the file has
        Assert.Equal(900, RiffParser.ParseFile(f).Cart!.IntroMs(44100));
        Assert.Equal(1, svc.Run(env.T, null, true, env.Dir, true, replaceAll: true).Written);   // a dry run of "all" says it would
        Assert.Equal(900, RiffParser.ParseFile(f).Cart!.IntroMs(44100));                        // ...and changes nothing
        Assert.Equal(1, svc.Run(env.T, null, false, env.Dir, true, replaceAll: true).Written);
        var p = RiffParser.ParseFile(f);
        Assert.Equal(1200, p.Cart!.IntroMs(44100)); Assert.Equal(2500, p.Cart!.SegueMs(44100));
        Assert.Equal(0, svc.Run(env.T, null, false, env.Dir, true, replaceAll: true).Written);  // already matching: nothing to rewrite
    }

    [Fact]
    public void TheWhisperModelCheckSeesMissingAndIncompleteFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "whisper-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var d = new IntroDetector(dir);
            Assert.Equal("missing", d.ModelProblem("base"));
            File.WriteAllBytes(d.ModelPath("base"), new byte[1_000_000]);
            Assert.Equal("incomplete", d.ModelProblem("base"));
            using (var f = File.OpenWrite(d.ModelPath("base"))) f.SetLength(IntroDetector.ExpectedModelBytes["base"]);
            Assert.Null(d.ModelProblem("base"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
