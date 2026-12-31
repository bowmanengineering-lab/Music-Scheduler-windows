using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class ClockHiddenTests
{
    [Fact]
    public void AClockIsNotHiddenUntilSaidSo_AndHidingItKeepsItsPositionsAndSurvivesALoad()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0) }, name: "Morning");
        var svc = new ClockService(env.Db);
        Assert.False(svc.GetClock(env.T, clk.Id)!.IsHidden);
        svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { IsHidden = true });
        var hidden = svc.GetClock(env.T, clk.Id)!;
        Assert.True(hidden.IsHidden);
        Assert.Equal("Morning", hidden.Name);
        Assert.Single(hidden.Positions);
        Assert.Contains(svc.ListClocks(env.T), c => c.Id == clk.Id && c.IsHidden);   // listed, flagged: the screens do the filtering
        svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { Name = "Morning 2" });   // an unrelated edit leaves the flag alone
        Assert.True(svc.GetClock(env.T, clk.Id)!.IsHidden);
        svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { IsHidden = false });
        Assert.False(svc.GetClock(env.T, clk.Id)!.IsHidden);
    }
}
