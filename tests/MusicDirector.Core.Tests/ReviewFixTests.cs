using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Regressions found by the adversarial review of the desktop port.</summary>
public class ReviewFixTests
{
    [Fact]
    public void Empty_rule_lists_fall_through_like_python()
    {
        // station rules JSON "[]" is falsy in Python → legacy columns are used
        var sr = new StationRules { Rules = new JsonArray(), MaxTempoRow = 3 };
        var list = RuleLists.Build(sr, null, null, "cat");
        Assert.Contains(list, r => r.Type == "run_limit" && r.Attr == "tempo" && r.Max == 3);
        // clock rules "[]" → station rules, not an empty override
        sr.Rules = new JsonArray(TestEnv.Rule("bpm_change", 1, maxPct: 12));
        var viaClock = RuleLists.Build(sr, new JsonArray(), null, "cat");
        Assert.Contains(viaClock, r => r.Type == "bpm_change" && r.MaxPct == 12);
        // a non-empty clock list still overrides
        var over = RuleLists.Build(sr, new JsonArray(TestEnv.Rule("keyword_sep", 1, minutes: 5)), null, "cat");
        Assert.DoesNotContain(over, r => r.Type == "bpm_change");
        Assert.Contains(over, r => r.Type == "keyword_sep");
    }

    [Fact]
    public void Explicit_null_enabled_is_disabled()
    {
        var o = new JsonObject { ["enabled"] = null };
        Assert.False(Rule.Bool(o, "enabled", true));
        Assert.True(Rule.Bool(new JsonObject(), "enabled", true));
    }

    [Fact]
    public void Daypart_items_without_day_or_hour_never_match()
    {
        var song = new Song { DaypartRestrictions = new List<DaypartRestriction> { new() { Day = null, Hour = null } } };
        Assert.True(RuleChecks.PassesDaypart(song, new DateTime(2026, 12, 14, 0, 0, 0)));   // a Monday, 00:00
        song.DaypartRestrictions = new List<DaypartRestriction> { new() { Day = 0, Hour = 0 } };
        Assert.False(RuleChecks.PassesDaypart(song, new DateTime(2026, 12, 14, 0, 0, 0)));
    }

    [Fact]
    public void UnscheduleMusic_recomputes_history_at_once()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var songs = Enumerable.Range(0, 4).Select(i => env.Song(a, env.Artist($"a{i}"))).ToList();
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        Assert.True(songs.Any(s => env.GetSong(s.Id).PlayCountTotal > 0));
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        var cleared = sched.UnscheduleMusic(env.T, log!.Id);
        Assert.True(cleared > 0);
        foreach (var s in songs)
        {
            var fresh = env.GetSong(s.Id);
            Assert.Equal(0, fresh.PlayCountTotal);
            Assert.Null(fresh.LastScheduledAt);
        }
    }

    [Fact]
    public void Tenancy_migration_does_not_guess_between_groups()
    {
        using var env = new TestEnv();
        env.Song(env.Cat("AAA"), env.Artist("a"));
        using (var c = env.Db.Open())
        {
            Db.Insert(c, new BroadcastGroup { Name = "Second", ShortCode = "SEC" });
            Db.Execute(c, "UPDATE app_settings SET tenancy_migrated = 0");
            Db.Execute(c, "UPDATE songs SET group_id = NULL");
        }
        var report = Schema.Initialize(env.Db);
        Assert.Contains(report.Notes, n => n.Contains("not run"));
        using (var c = env.Db.Open())
        {
            Assert.Equal(0L, Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE group_id IS NOT NULL"));
            Assert.Equal("0", Db.Scalar(c, "SELECT tenancy_migrated FROM app_settings")?.ToString());
        }
    }
}
