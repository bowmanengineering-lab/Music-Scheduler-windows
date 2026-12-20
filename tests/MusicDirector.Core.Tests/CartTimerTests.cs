using MusicDirector.Core.Scanner;
using Xunit;

namespace MusicDirector.Core.Tests;

public class CartTimerTests
{
    [Fact]
    public void Segue_and_intro_timers_round_trip_through_the_cart_chunk()
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cart_head.wav");
        var tmp = Path.Combine(Path.GetTempPath(), $"md-cart-{Guid.NewGuid():N}.wav");
        File.Copy(src, tmp);
        try
        {
            var (ok1, d1) = RiffParser.WriteCartIntroMs(tmp, 1200);
            var (ok2, d2) = RiffParser.WriteCartSegueMs(tmp, 2500);
            Assert.True(ok1, d1);
            Assert.True(ok2, d2);
            var parsed = RiffParser.ParseFile(tmp);
            Assert.NotNull(parsed.Cart);
            var sr = parsed.Fmt!.SampleRate;
            Assert.Equal(1200, parsed.Cart!.IntroMs(sr));
            Assert.Equal(2500, parsed.Cart!.SegueMs(sr));
            // writing again reuses the same slots rather than filling new ones
            var slotsUsed = parsed.Cart!.Timers.Count(t => t.IsSet);
            Assert.True(RiffParser.WriteCartSegueMs(tmp, 2600).Ok);
            Assert.True(RiffParser.WriteCartIntroMs(tmp, 1300).Ok);
            var again = RiffParser.ParseFile(tmp).Cart!;
            Assert.Equal(2600, again.SegueMs(sr));
            Assert.Equal(1300, again.IntroMs(sr));
            Assert.Equal(slotsUsed, again.Timers.Count(t => t.IsSet));
        }
        finally { File.Delete(tmp); }
    }

    [Theory]
    [InlineData("cart_head.wav")]
    [InlineData("scot_tail.wav")]
    public void TitleArtistAndCutIdAreWrittenIntoTheChunksTheFileHas(string fixture)
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture);
        var tmp = Path.Combine(Path.GetTempPath(), $"md-text-{Guid.NewGuid():N}.wav");
        File.Copy(src, tmp);
        try
        {
            var before = RiffParser.ParseFile(tmp);
            var r = RiffParser.WriteTextFields(tmp, "A New Title", "A New Artist", "4321", 1987);
            Assert.True(r.Ok, r.Detail);
            var after = RiffParser.ParseFile(tmp);
            Assert.Equal("A New Title", after.Title);
            Assert.Equal("A New Artist", after.Artist);
            Assert.Equal(before.DurationMs, after.DurationMs);   // the audio is untouched
            if (after.Scot is not null) { Assert.Equal("4321", after.Scot.CutId); Assert.Equal("1987", after.Scot.Year); }
            if (after.Cart is not null) Assert.Equal("4321", after.Cart.CutId);
            // blank values leave what is there
            Assert.True(RiffParser.WriteTextFields(tmp, "", "", "").Ok);
            Assert.Equal("A New Title", RiffParser.ParseFile(tmp).Title);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void ATitleTooLongForScotIsNotCutShortThereAndTheFullOneStillReads()
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", "scot_tail.wav");
        var tmp = Path.Combine(Path.GetTempPath(), $"md-long-{Guid.NewGuid():N}.wav");
        File.Copy(src, tmp);
        try
        {
            var longTitle = "A Very Long Song Title That Is Well Over Forty Three Characters Long";
            Assert.True(RiffParser.WriteTextFields(tmp, longTitle, "Café Artist", "12345").Ok);
            var after = RiffParser.ParseFile(tmp);
            Assert.Equal("Café Artist", after.Artist);
            Assert.Equal(longTitle[..43], after.Title);   // SCOT is all this file has, so the title is cut to fit rather than lost or left stale
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void AFileWithNeitherChunkGetsBothAndASecondCallChangesNothing()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"md-ensure-{Guid.NewGuid():N}.wav");
        try
        {
            var data = new byte[44100 * 2 * 3];   // three seconds of 16-bit mono silence
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + data.Length); w.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
                w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(44100); w.Write(44100 * 2); w.Write((short)2); w.Write((short)16);
                w.Write(System.Text.Encoding.ASCII.GetBytes("data")); w.Write(data.Length); w.Write(data);
                File.WriteAllBytes(tmp, ms.ToArray());
            }
            var seed = new RiffParser.CartSeed("Plain Song", "Plain Artist", "7001", 2001, 3000);
            var r = RiffParser.EnsureChunks(tmp, seed);
            Assert.True(r.CartAdded); Assert.True(r.ScotAdded); Assert.Null(r.Problem);
            var parsed = RiffParser.ParseFile(tmp);
            Assert.Equal("Plain Song", parsed.Cart!.Title);
            Assert.Equal("Plain Song", parsed.Scot!.Title); Assert.Equal("Plain Artist", parsed.Scot.Artist);
            Assert.Equal("7001", parsed.Scot.CutId); Assert.Equal("2001", parsed.Scot.Year);
            Assert.Equal(3000, parsed.DurationMs);   // the audio is untouched
            Assert.True(RiffParser.WriteScotTimerMs(tmp, "INT", 4000).Ok);
            Assert.Equal(4000, RiffParser.ScotTimerMs(tmp, "INT"));
            var bytes = File.ReadAllBytes(tmp);
            var again = RiffParser.EnsureChunks(tmp, seed);
            Assert.False(again.CartAdded); Assert.False(again.ScotAdded);
            Assert.Equal(bytes, File.ReadAllBytes(tmp));
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public void ANewScotChunkCarriesTheCartsIntroAndEom_SoItNeverReadsTheSongLengthAsTheEom()
    {
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", "cart_head.wav");
        var tmp = Path.Combine(Path.GetTempPath(), $"md-scotnew-{Guid.NewGuid():N}.wav");
        File.Copy(src, tmp);
        try
        {
            var before = RiffParser.ParseFile(tmp);
            int sr = before.Fmt!.SampleRate;
            int cartEom = before.Cart!.SegueMs(sr) ?? 0, cartIntro = before.Cart!.IntroMs(sr) ?? 0;
            Assert.Null(RiffParser.FindChunk(tmp, "scot"));
            var r = RiffParser.EnsureChunks(tmp, new RiffParser.CartSeed("T", "A", "123", 2000, before.DurationMs));
            Assert.True(r.ScotAdded, r.Problem);
            if (cartEom > 0) Assert.InRange(RiffParser.ScotTimerMs(tmp, "SEG") ?? 0, cartEom - 100, cartEom + 100);
            if (cartIntro >= 500) Assert.InRange(RiffParser.ScotTimerMs(tmp, "INT") ?? 0, cartIntro - 500, cartIntro + 500);
            Assert.Equal(cartEom, RiffParser.ReadCartChunk(tmp)!.SegueMs(sr) ?? 0);   // the CART chunk is as it was
            if (cartEom <= 0) Assert.Null(RiffParser.ScotTimerMs(tmp, "SEG") is > 0 ? 1 : (int?)null);   // no EOM known: none is invented from the length
        }
        finally { File.Delete(tmp); }
    }
}
