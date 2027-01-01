using MusicDirector.Core.Import;

namespace MusicDirector.Core.Tests;

public class BreaknoteLineTests
{
    [Fact]
    public void A_spot_break_takes_its_time_sync_and_length()
    {
        Assert.True(BreaknoteLine.TryParse("30:00,#,,:30:00 Spots,,,,,,,03:00", out var b));
        Assert.Equal(1800, b.StartsAtSeconds); Assert.Equal("hard", b.Sync); Assert.Equal(":30:00 Spots", b.Title); Assert.Equal(180, b.LengthSeconds); Assert.Equal("spot_break", b.Kind);
    }

    [Theory]
    [InlineData("00:20,*,,Weather Break,,,,,,,00:45", 20, "soft", "Weather Break", 45, "faai")]
    [InlineData("57:30,,,News,,,,,,,02:00", 3450, "", "News", 120, "news")]
    [InlineData("57:30,,,:57:30 News,,,,,,,02:00", 3450, "", ":57:30 News", 120, "news")]
    [InlineData("10:00, ,,Promo,,,,,,,30", 600, "", "Promo", 30, "faai")]
    [InlineData("12:00,*,..,clip-test-1943098211,,,,,,,00:30", 720, "soft", "clip-test-1943098211", 30, "faai")]   // a breaknote's category can read ".." (none)
    [InlineData("05:00,*,,Title,,,,,,,", 300, "soft", "Title", 0, "faai")]
    [InlineData("05:00,*,ignored,Title", 300, "soft", "Title", 0, "faai")]
    [InlineData("00:00,,,Hello, World,,,,,,,00:30", 0, "", "Hello, World", 30, "faai")]
    [InlineData("00:00,,,\"Quoted\",,,,,,,00:30", 0, "", "Quoted", 30, "faai")]
    [InlineData("20:00,,,:20:00 Spots,,,,,,,120:00", 1200, "", ":20:00 Spots", 7200, "spot_break")]
    [InlineData("20:00,,,Hot Spots Weather,,,,,,,00:30", 1200, "", "Hot Spots Weather", 30, "faai")]
    [InlineData("20:00,,,Commercial Free Hour,,,,,,,00:30", 1200, "", "Commercial Free Hour", 30, "faai")]
    [InlineData("20:00,,,Spotlight,,,,,,,00:30", 1200, "", "Spotlight", 30, "faai")]
    public void Fields_land_where_they_belong(string text, int at, string sync, string title, int len, string kind)
    {
        Assert.True(BreaknoteLine.TryParse(text, out var b));
        Assert.Equal((at, sync, title, len, kind), (b.StartsAtSeconds, b.Sync, b.Title, b.LengthSeconds, b.Kind));
    }

    [Theory]
    [InlineData("")] [InlineData("Weather Break")] [InlineData("xx:yy,*,,Title")] [InlineData("00:20,?,,Title")] [InlineData("00:20,*,,")] [InlineData("61:00,*,,Title")] [InlineData("00:20,*")]
    [InlineData("٠٠:٢٠,*,,Title")] [InlineData("00:20,*,,Title,,,,,,,٣٠:٠٠")]
    public void Text_that_is_not_the_structure_is_left_alone_and_never_throws(string text)
    {
        var ok = BreaknoteLine.TryParse(text, out var b);
        // a length that is not ASCII digits is not a length: the line still parses, with no length
        if (ok) { Assert.Equal(0, b.LengthSeconds); Assert.Contains("Title", b.Title); } else Assert.Null(b);
    }
}
