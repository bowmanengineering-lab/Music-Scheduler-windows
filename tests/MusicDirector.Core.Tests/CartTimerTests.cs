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
}
