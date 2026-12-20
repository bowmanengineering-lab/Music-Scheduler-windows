using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class PlayMapTests
{
    private static (TestEnv Env, ScheduleService Svc, Song First, Category Cat) Setup()
    {
        var env = new TestEnv();
        var cat = env.Cat("MUS", 0, 60);
        var songs = Enumerable.Range(0, 10).Select(i => env.Song(cat, env.Artist("art" + i), "song " + i)).ToList();
        env.Clock(new[] { ("music", (Category?)cat, 0), ("music", (Category?)cat, 1800) });   // two music positions every hour
        return (env, new ScheduleService(env.Db, new SettingsService(env.Db)), songs[0], cat);
    }

    [Fact]
    public void ASongPlayedTwiceInOneHourIsFlagged_AndComingDaysShowTheProjectedRotation()
    {
        var (env, svc, first, cat) = Setup();
        using var _ = env;
        var clk = env.Clock(new[] { ("music", (Category?)cat, 0), ("music", (Category?)cat, 1800) }, name: "two an hour");
        var log = env.Gen(clk, TestEnv.Day).Log!;
        // the same song twice in hour 5 of that day
        var hour5 = env.Entries(log.Id).Where(e => e.Hour == 5).Take(2).ToList();
        using (var c = env.Db.Open()) foreach (var e in hour5) Db.Execute(c, "UPDATE schedule_entries SET song_id = @s WHERE id = @id", new { s = first.Id, id = e.Id });
        var map = new PlayMapService(env.Db, svc);

        var today = TestEnv.Day.AddDays(1);
        var cells = map.Map(env.T, first.Id, TestEnv.Day, TestEnv.Day.AddDays(3), today, byArtist: false);
        var twice = Assert.Single(cells, x => x.Date == TestEnv.Day && x.Hour == 5);
        Assert.Equal(2, twice.Value); Assert.True(twice.Problem); Assert.Equal("history", twice.Kind);

        // a day with no log yet: expected plays = positions in the hour / songs in the pool = 2 / 10
        var future = cells.Where(x => x.Date == TestEnv.Day.AddDays(3)).ToList();
        Assert.Equal(24, future.Count);
        Assert.All(future, x => { Assert.Equal("projected", x.Kind); Assert.Equal(0.2, x.Value, 3); Assert.False(x.Problem); });
    }

    [Fact]
    public void ASongNotAllowedInAnHourHasNoProjectedPlayThere_AndTheArtistViewAddsUpItsSongs()
    {
        var (env, svc, first, cat) = Setup();
        using var _ = env;
        using (var c = env.Db.Open())
        {
            // not allowed on the day after tomorrow at 03:00
            var restr = new List<DaypartRestriction> { new() { Day = MusicDirector.Core.Scheduler.RuleChecks.Weekday(TestEnv.Day.AddDays(2).ToDateTime(TimeOnly.MinValue)), Hour = 3 } };
            var f = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id", new { id = first.Id })!; f.DaypartRestrictions = restr; Db.Update(c, f);
        }
        var map = new PlayMapService(env.Db, svc);
        var day = TestEnv.Day.AddDays(2);
        var cells = map.Map(env.T, first.Id, day, day, TestEnv.Day, byArtist: false);
        Assert.DoesNotContain(cells, x => x.Hour == 3);
        Assert.Contains(cells, x => x.Hour == 4);
        var estimate = map.Estimate(env.T, cat.Id)!;
        Assert.Equal(10, estimate.Songs); Assert.Equal(48, estimate.PlaysPerDay, 1);
        Assert.Equal(10 / 48.0 * 24 * 60, estimate.SongRepeatMinutes, 1);   // every song about every five hours
    }

    [Fact]
    public void ThePoolAndTheStationWideEstimateCountActiveSongsAndArtists_TightestCategoryFirst()
    {
        var (env, svc, first, cat) = Setup();
        using var _ = env;
        var small = env.Cat("TINY", 0, 60);
        var solo = env.Artist("solo"); env.Song(small, solo, "a"); env.Song(small, solo, "b");   // two songs by one artist
        env.Clock(new[] { ("music", (Category?)small, 0) }, name: "tiny clock");
        var map = new PlayMapService(env.Db, svc);
        Assert.Equal((10, 10), map.Pool(env.T, cat.Id));
        Assert.Equal((2, 1), map.Pool(env.T, small.Id));
        // the grid falls back to the first clock (two music positions an hour, all in MUS), so TINY has no plays and is left out
        var all = map.EstimateAll(env.T);
        Assert.Contains(all, x => x.Category.Id == cat.Id);
        Assert.DoesNotContain(all, x => x.Category.Id == small.Id);
    }
}
