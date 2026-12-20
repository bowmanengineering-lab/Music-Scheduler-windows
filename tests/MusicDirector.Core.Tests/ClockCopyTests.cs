using System.Text.Json.Nodes;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class ClockCopyTests
{
    [Fact]
    public void ACopiedClockHasItsOwnPositionsAndTheSameRulesAndSettings_AndSurvivesDeletingTheOriginal()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60); var lin = env.Cat("LIN", 0, 60, type: "non_music");
        var rule = new JsonObject { ["id"] = "title_sep", ["type"] = "title_sep", ["label"] = "Title Separation", ["enabled"] = true, ["is_hard"] = true, ["minutes"] = 90 };
        var orig = env.Clock(new[] { ("music", (Category?)mus, 0), ("liner", (Category?)lin, 0), ("timesync", (Category?)null, 3450) }, name: "Original", categoryRules: new JsonObject { [lin.Id] = new JsonArray(rule) });
        var svc = new ClockService(env.Db);
        var copy = svc.CopyClock(env.T, orig.Id, "Copy of Original");
        Assert.NotEqual(orig.Id, copy.Id);
        Assert.Equal("Copy of Original", copy.Name);
        Assert.Equal(3, copy.Positions.Count);
        Assert.Equal(orig.Positions.Select(p => (p.OrderIndex, p.PositionType, p.CategoryId, p.OffsetSeconds)), copy.Positions.OrderBy(p => p.OrderIndex).Select(p => (p.OrderIndex, p.PositionType, p.CategoryId, p.OffsetSeconds)));
        Assert.Empty(copy.Positions.Select(p => p.Id).Intersect(orig.Positions.Select(p => p.Id)));   // new position ids: editing one never touches the other
        Assert.Equal(90, copy.CategoryRules![lin.Id]!.AsArray()[0]!["minutes"]!.GetValue<int>());
        // the rules are a copy too, not shared
        svc.UpdateClock(env.T, copy.Id, new ClockService.ClockUpdate { CategoryRules = new JsonObject() });
        Assert.NotNull(svc.GetClock(env.T, orig.Id)!.CategoryRules![lin.Id]);
        svc.DeleteClock(env.T, orig.Id);
        Assert.Equal(3, svc.GetClock(env.T, copy.Id)!.Positions.Count);
        Assert.Throws<DomainException>(() => svc.CopyClock(env.T, copy.Id, "  "));
    }

    [Fact]
    public void TheLogListCountsEmptyMusicPositions_ButNotEmptyLinerPositions()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 240); var lin = env.Cat("LIN", 0, 60, type: "non_music");
        env.Song(mus, env.Artist("a"), "only song");   // one song and a four hour rest: most hours cannot be filled
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0), ("liner", (Category?)lin, 0) });
        var (log, _) = env.Gen(clk);
        var empty = env.Entries(log!.Id).Count(e => e.SongId is null && e.ClockPositionType == "music");
        Assert.True(empty > 0);
        var counts = new ScheduleService(env.Db, new SettingsService(env.Db)).UnscheduledCounts(env.T);
        Assert.Equal(empty, counts[log.Id]);
    }
}
