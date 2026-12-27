using MusicDirector.Core.Scanner;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>What a third-party player/automation watching the music folder sees when a song is edited and saved: the CART and SCOT chunks hold the new
/// title, artist, intro and EOM, and the file's last-modified time moves forward so the file is rescanned.</summary>
public class ChunkWriteTouchesFileTests
{
    private static string MakeWavWithBothChunks(out int sampleRate)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"md-touch-{Guid.NewGuid():N}.wav");
        var data = new byte[44100 * 2 * 30];   // thirty seconds of 16-bit mono silence
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + data.Length); w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(44100); w.Write(44100 * 2); w.Write((short)2); w.Write((short)16);
            w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(data.Length); w.Write(data);
            File.WriteAllBytes(tmp, ms.ToArray());
        }
        var seed = new RiffParser.CartSeed("Old Title", "Old Artist", "1001", 1999, 30000, 2000, 25000);
        var r = RiffParser.EnsureChunks(tmp, seed);
        Assert.True(r.CartAdded && r.ScotAdded, r.Problem);
        sampleRate = 44100;
        return tmp;
    }

    private static readonly DateTime Past = new(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static void AgeTheFile(string path) => File.SetLastWriteTimeUtc(path, Past);

    [Fact]
    public void Title_and_artist_edits_reach_both_chunks_and_the_file_is_touched()
    {
        var tmp = MakeWavWithBothChunks(out _);
        try
        {
            AgeTheFile(tmp);
            var r = RiffParser.WriteTextFields(tmp, "The New Title", "The Commodores", "1001", 1999);
            Assert.True(r.Ok, r.Detail);
            Assert.Contains("CART", r.Detail); Assert.Contains("SCOT", r.Detail);
            var p = RiffParser.ParseFile(tmp);
            Assert.Equal("The New Title", p.Cart!.Title); Assert.Equal("The Commodores", p.Cart.Artist);
            Assert.Equal("The New Title", p.Scot!.Title); Assert.Equal("The Commodores", p.Scot.Artist);
            Assert.True(File.GetLastWriteTimeUtc(tmp) > Past.AddYears(1), "the file's last-modified time did not move");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void An_intro_edit_reaches_cart_and_scot_and_the_file_is_touched()
    {
        var tmp = MakeWavWithBothChunks(out var sr);
        try
        {
            AgeTheFile(tmp);
            var r = RiffParser.WriteCartIntroMs(tmp, 3500);
            Assert.True(r.Ok, r.Detail);
            Assert.Equal(3500, RiffParser.ParseFile(tmp).Cart!.IntroMs(sr));
            Assert.InRange(RiffParser.ScotTimerMs(tmp, "INT") ?? 0, 3000, 4000);   // SCOT keeps the intro in whole seconds; CART has the exact value
            Assert.True(File.GetLastWriteTimeUtc(tmp) > Past.AddYears(1), "the file's last-modified time did not move");
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void An_eom_edit_reaches_cart_and_scot_and_the_file_is_touched()
    {
        var tmp = MakeWavWithBothChunks(out var sr);
        try
        {
            AgeTheFile(tmp);
            var r = RiffParser.WriteCartSegueMs(tmp, 27000);
            Assert.True(r.Ok, r.Detail);
            Assert.Equal(27000, RiffParser.ParseFile(tmp).Cart!.SegueMs(sr));
            Assert.Equal(27000, RiffParser.ScotTimerMs(tmp, "SEG"));
            Assert.True(File.GetLastWriteTimeUtc(tmp) > Past.AddYears(1), "the file's last-modified time did not move");
        }
        finally { File.Delete(tmp); }
    }
}
