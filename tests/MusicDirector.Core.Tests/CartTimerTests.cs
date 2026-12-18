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
}
