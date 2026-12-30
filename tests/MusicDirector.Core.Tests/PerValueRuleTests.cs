using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The per-value rule kinds (value_run, no_segue, value_sep, value_per_hour, yesterday_window, artist_yesterday): engine, adjacency, audit, serialization.</summary>
public class PerValueRuleTests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 10, 0, 0);

    private static Song S(string artist = "a", string gender = "", string tempo = "medium", params string[] keywords)
        => new() { Title = "t" + Guid.NewGuid().ToString("N")[..4], ArtistId = artist, Gender = gender, Tempo = tempo, Keywords = keywords.ToList() };

    private static Rule R(string type, bool hard, Action<Rule> set) { var r = new Rule { Id = type, Type = type, Enabled = true, IsHard = hard, Priority = hard ? 1000 : 10 }; set(r); return r; }

    /// <summary>A history with filled slots at one-minute-apart times, seq = index.</summary>
    private static History Hist(params Song?[] slots)
    {
        var h = new History(null, null);
        for (int i = 0; i < slots.Length; i++)
        {
            h.RegisterSlot(T0.AddMinutes(i * 4), i);
            if (slots[i] is { } s) h.Add(T0.AddMinutes(i * 4), i, s, "c");
        }
        return h;
    }

    private static List<Violation> Check(Song song, History h, int seq, params Rule[] rules)
        => RuleChecks.CheckConfigurableRules(song, h, T0.AddMinutes(seq * 4), rules.ToList(), null, null, seq);

    // ── value_run ──

    [Fact]
    public void A_value_run_counts_only_songs_with_that_value_on_both_sides()
    {
        var rule = R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; });
        var h = Hist(S(gender: "female"), S(gender: "female"), null);
        Assert.Single(Check(S(gender: "female"), h, 2, rule));                // a third in a row
        Assert.Empty(Check(S(gender: "male"), h, 2, rule));                   // another value is not what the rule is about
        var h2 = Hist(null, S(gender: "female"), S(gender: "female"));
        Assert.Single(Check(S(gender: "female"), h2, 0, rule));               // the run also counts the songs AFTER the slot
        var h3 = Hist(S(gender: "female"), S(gender: "male"), null);
        Assert.Empty(Check(S(gender: "female"), h3, 2, rule));                // the run is broken
        var v = Check(S(gender: "female"), h, 2, rule).Single();
        Assert.StartsWith("value_run:gender=female:2:hard", v.RuleName); Assert.True(v.IsHard);
    }

    [Fact]
    public void A_run_stops_at_an_empty_slot()
    {
        var rule = R("value_run", true, r => { r.Attr = "tempo"; r.Value = "slow"; r.Max = 2; });
        var h = Hist(S(tempo: "slow"), S(tempo: "slow"), null, null);        // seq 2 is a gap between the pair and seq 3
        Assert.Empty(Check(S(tempo: "slow"), h, 3, rule));
    }

    [Fact]
    public void A_keyword_attribute_matches_a_keyword_the_song_carries()
    {
        var rule = R("value_run", true, r => { r.Attr = "keyword"; r.Value = "Long songs"; r.Max = 1; });
        var h = Hist(S(keywords: new[] { "long songs" }), null);
        Assert.Single(Check(S(keywords: new[] { "long songs", "x" }), h, 1, rule));
        Assert.Empty(Check(S(keywords: new[] { "short songs" }), h, 1, rule));
    }

    // ── no_segue ──

    [Fact]
    public void No_segue_is_one_way_and_looks_at_both_neighbours()
    {
        var rule = R("no_segue", true, r => { r.Attr = "tempo"; r.Value = "slow"; r.To = "fast"; });
        Assert.Single(Check(S(tempo: "fast"), Hist(S(tempo: "slow"), null), 1, rule));    // fast right after slow
        Assert.Empty(Check(S(tempo: "slow"), Hist(S(tempo: "fast"), null), 1, rule));     // slow after fast is fine
        Assert.Single(Check(S(tempo: "slow"), Hist(null, S(tempo: "fast")), 0, rule));    // slow right before fast
        Assert.Empty(Check(S(tempo: "fast"), Hist(null, S(tempo: "slow")), 0, rule));
        Assert.Empty(Check(S(tempo: "fast"), Hist(S(tempo: "slow"), S(tempo: "medium"), null), 2, rule));   // not directly next to it
    }

    [Fact]
    public void No_segue_does_not_see_across_an_empty_slot()
    {
        var rule = R("no_segue", true, r => { r.Attr = "tempo"; r.Value = "slow"; r.To = "fast"; });
        var h = Hist(S(tempo: "slow"), null, null);                                       // seq 1 is empty: the slow song is not the neighbour of seq 2
        Assert.Empty(Check(S(tempo: "fast"), h, 2, rule));
        Assert.Single(Check(S(tempo: "fast"), h, 1, rule));                               // but it is of seq 1
    }

    // ── value_sep ──

    [Fact]
    public void Value_separation_needs_that_many_other_songs_between()
    {
        var rule = R("value_sep", true, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 3; });
        var h = Hist(S(gender: "duet"), S(), S(), null, null);
        Assert.Single(Check(S(gender: "duet"), h, 3, rule));                              // two songs between: too close
        Assert.Empty(Check(S(gender: "duet"), Hist(S(gender: "duet"), S(), S(), S(), null), 4, rule));   // three between
        Assert.Empty(Check(S(gender: "male"), h, 3, rule));
        Assert.Single(Check(S(gender: "duet"), Hist(null, null, null, null, S(gender: "duet")), 3, rule));   // and the songs after count too
    }

    // ── value_per_hour ──

    [Fact]
    public void A_value_can_be_limited_per_clock_hour()
    {
        var rule = R("value_per_hour", true, r => { r.Attr = "keyword"; r.Value = "long songs"; r.Max = 1; });
        var h = new History(null, null);
        h.Add(T0.AddMinutes(5), 0, S(keywords: new[] { "long songs" }), "c");            // 10:05
        Assert.Single(RuleChecks.CheckConfigurableRules(S(keywords: new[] { "long songs" }), h, T0.AddMinutes(45), new() { rule }, null, null, 5));
        Assert.Empty(RuleChecks.CheckConfigurableRules(S(keywords: new[] { "long songs" }), h, T0.AddMinutes(60), new() { rule }, null, null, 5));   // 11:00 is another hour
        Assert.Empty(RuleChecks.CheckConfigurableRules(S(), h, T0.AddMinutes(45), new() { rule }, null, null, 5));
    }

    // ── prior-day rules ──

    [Fact]
    public void A_song_may_not_come_round_at_about_the_same_time_the_day_before_or_after()
    {
        var rule = R("yesterday_window", true, r => r.Minutes = 54);
        var played = S();
        var h = new History(null, null);
        h.Add(T0.AddDays(-1).AddMinutes(-20), 0, played, "c");                             // yesterday 09:40
        Assert.Single(RuleChecks.CheckConfigurableRules(played, h, T0, new() { rule }, null, null, 1));       // 20 minutes off the same time
        Assert.Single(RuleChecks.CheckConfigurableRules(played, h, T0.AddMinutes(30), new() { rule }, null, null, 1));  // 10:30 is 50 minutes from 09:40: still within 54
        Assert.Empty(RuleChecks.CheckConfigurableRules(played, h, T0.AddMinutes(45), new() { rule }, null, null, 1));   // 10:45 is 65 minutes off
        var h2 = new History(null, null);
        h2.Add(T0.AddDays(1).AddMinutes(10), 0, played, "c");                              // tomorrow, already scheduled
        Assert.Single(RuleChecks.CheckConfigurableRules(played, h2, T0, new() { rule }, null, null, 1));
        var h3 = new History(null, null);
        h3.Add(T0.AddDays(-1).AddMinutes(-90), 0, played, "c");
        Assert.Empty(RuleChecks.CheckConfigurableRules(played, h3, T0, new() { rule }, null, null, 1));
    }

    [Fact]
    public void The_artist_prior_day_rule_counts_the_artist_and_the_same_song()
    {
        var rule = R("artist_yesterday", true, r => r.Minutes = 37);
        var h = new History(null, null);
        h.Add(T0.AddDays(-1).AddMinutes(10), 0, S("abba"), "c");                           // another song by the artist, yesterday 10:10
        Assert.Single(RuleChecks.CheckConfigurableRules(S("abba"), h, T0, new() { rule }, null, null, 1));
        Assert.Empty(RuleChecks.CheckConfigurableRules(S("cher"), h, T0, new() { rule }, null, null, 1));
        var same = S("abba");
        var h2 = new History(null, null);
        h2.Add(T0.AddDays(-1), 0, same, "c");
        Assert.Single(RuleChecks.CheckConfigurableRules(same, h2, T0, new() { rule }, null, null, 1));   // the very same song counts for its artist
    }

    // ── hard / soft, first pass, adjacency ──

    [Fact]
    public void A_hard_value_rule_is_never_broken_and_a_soft_one_is_relaxed_when_nothing_else_fits()
    {
        var h = Hist(S(gender: "female"), S(gender: "female"), null);
        var only = S(gender: "female");
        var hard = R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; });
        var soft = R("value_run", false, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; });
        Assert.Null(Engine.SelectCandidate(new List<Song> { only }, T0.AddMinutes(8), h, new() { hard }, null, 2).Song);          // no legal song: the slot stays empty
        var (song, viols) = Engine.SelectCandidate(new List<Song> { only }, T0.AddMinutes(8), h, new() { soft }, null, 2);
        Assert.Same(only, song); Assert.Contains(viols, v => v.RuleName.StartsWith("value_run:gender=female") && !v.IsHard);                        // relaxed, and said so
        var male = S(gender: "male");
        Assert.Same(male, Engine.SelectCandidate(new List<Song> { only, male }, T0.AddMinutes(8), h, new() { soft }, null, 2).Song);   // a song that keeps the rule is preferred
    }

    [Fact]
    public void The_first_pass_applies_none_of_the_new_rules()
    {
        var rules = new List<Rule>
        {
            R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 1; }), R("no_segue", true, r => { r.Attr = "tempo"; r.Value = "slow"; r.To = "fast"; }),
            R("value_sep", true, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 3; }), R("value_per_hour", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 1; }),
            R("yesterday_window", true, r => r.Minutes = 54), R("artist_yesterday", true, r => r.Minutes = 37), R("daypart", true, _ => { }),
        };
        var first = RuleLists.FirstPass(rules);
        Assert.Equal(new[] { "yesterday_hour", "daypart" }, first.Select(r => r.Type).OrderByDescending(x => x).ToArray());
    }

    [Fact]
    public void The_new_adjacency_kinds_are_what_a_placed_song_asks_of_its_neighbour()
    {
        var rules = new List<Rule>
        {
            R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 1; }), R("no_segue", true, r => { r.Attr = "tempo"; r.Value = "slow"; r.To = "fast"; }),
            R("value_sep", true, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 3; }), R("value_per_hour", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 1; }),
            R("yesterday_window", true, r => r.Minutes = 54),
        };
        Assert.Equal(new[] { "value_run", "no_segue", "value_sep" }, Engine.HardAdjacency(rules).Select(r => r.Type).ToArray());
        // a song already placed asks its neighbours: placing a female next to a placed female whose slot has "max 1 female in a row" is refused for that neighbour's sake
        var h = new History(null, null);
        h.RegisterSlot(T0, 0); h.RegisterSlot(T0.AddMinutes(4), 1);
        h.Add(T0.AddMinutes(4), 1, S(gender: "female"), "c", Engine.HardAdjacency(rules));
        var bad = Engine.NeighbourViolations(S(gender: "female"), h, T0, 0);
        Assert.Contains(bad, v => v.RuleName.StartsWith("value_run:gender=female") && v.IsHard);
        Assert.Empty(Engine.NeighbourViolations(S(gender: "male"), h, T0, 0));
    }

    // ── serialization ──

    [Fact]
    public void Every_new_kind_round_trips_and_unknown_kinds_are_kept_untouched()
    {
        var rules = new List<Rule>
        {
            R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; }), R("no_segue", false, r => { r.Attr = "tempo"; r.Value = "slow"; r.To = "fast"; }),
            R("value_sep", true, r => { r.Attr = "genre"; r.Value = "Oldies"; r.Min = 4; }), R("value_per_hour", true, r => { r.Attr = "keyword"; r.Value = "long songs"; r.Max = 1; }),
            R("yesterday_window", true, r => r.Minutes = 54), R("artist_yesterday", false, r => r.Minutes = 37),
        };
        var json = new JsonArray(rules.Select(r => (JsonNode)r.ToJson()).ToArray());
        var back = Rule.ListFromJson(JsonNode.Parse(json.ToJsonString())).ToList();
        Assert.Equal(rules.Count, back.Count);
        for (int i = 0; i < rules.Count; i++)
        {
            Assert.Equal(rules[i].Type, back[i].Type); Assert.Equal(rules[i].Attr, back[i].Attr); Assert.Equal(rules[i].Value, back[i].Value); Assert.Equal(rules[i].To, back[i].To);
            Assert.Equal(rules[i].Max, back[i].Max); Assert.Equal(rules[i].Min, back[i].Min); Assert.Equal(rules[i].Minutes, back[i].Minutes); Assert.Equal(rules[i].IsHard, back[i].IsHard);
        }
        // a type from the future survives a load and save, and does nothing while it is there
        var future = JsonNode.Parse("[{\"id\":\"x\",\"type\":\"warp_drive\",\"enabled\":true,\"is_hard\":true,\"engage\":9}]");
        var loaded = Rule.ListFromJson(future);
        Assert.Equal(9, loaded[0].ToJson()["engage"]!.GetValue<int>());
        Assert.Empty(Check(S(), Hist(S(), null), 1, loaded[0]));
        var built = RuleLists.Build(new StationRules { Rules = (JsonArray)JsonNode.Parse(json.ToJsonString())! }, null, null, "c");
        Assert.Contains(built, r => r.Type == "no_segue");
    }

    [Fact]
    public void A_disabled_rule_and_an_empty_rule_do_nothing()
    {
        var h = Hist(S(gender: "female"), S(gender: "female"), null);
        Assert.Empty(Check(S(gender: "female"), h, 2, R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; r.Enabled = false; })));
        Assert.Empty(Check(S(gender: "female"), h, 2, R("value_run", true, r => { r.Attr = "gender"; r.Value = ""; r.Max = 2; })));
        Assert.Empty(Check(S(gender: "female"), h, 2, R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 0; })));
        Assert.Empty(Check(S(gender: "female"), h, 2, R("no_segue", true, r => { r.Attr = "gender"; r.Value = "female"; r.To = ""; })));
    }

    // ── a whole generated log: engine, audit and an independent oracle agree ──

    private static (TestEnv Env, Clock Clk, Dictionary<string, Song> ById) World(Action<TestEnv, Category> extraRules)
    {
        var env = new TestEnv();
        var cat = env.Cat("MUS", 0, 5);
        var genders = new[] { "female", "male", "duet", "group" };
        var tempos = new[] { "slow", "medium", "fast", "medium" };
        var ids = new Dictionary<string, Song>();
        for (int i = 0; i < 90; i++)
        {
            var art = env.Artist("art" + (i % 45));
            var s = env.Song(cat, art, "song" + i, x => { x.Gender = genders[i % 4]; x.Tempo = tempos[(i / 2) % 4]; if (i % 9 == 0) x.Keywords = new() { "long songs" }; });
            ids[s.Id] = s;
        }
        var clk = env.Clock(Enumerable.Range(0, 10).Select(k => ("music", (Category?)cat, k * 330)));
        extraRules(env, cat);
        return (env, clk, ids);
    }

    private static List<ScheduleEntry> Day(TestEnv env, Clock clk, DateOnly d)
    {
        var log = env.Gen(clk, d).Log!;
        return env.Entries(log.Id).Where(e => e.ClockPositionType == "music").OrderBy(e => e.ScheduledTime).ThenBy(e => e.Position).ToList();
    }

    [Fact]
    public void A_generated_day_keeps_every_hard_per_value_rule_and_the_audit_agrees()
    {
        var (env, clk, ids) = World((e, cat) => e.Rules(
            TestEnv.Rule("title_sep", 1000, hard: true), TestEnv.Rule("artist_sep", 1001, hard: true),
            new JsonObject { ["id"] = "r1", ["type"] = "value_run", ["attr"] = "gender", ["value"] = "female", ["max"] = 1, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1010 },
            new JsonObject { ["id"] = "r2", ["type"] = "no_segue", ["attr"] = "tempo", ["value"] = "slow", ["to"] = "fast", ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1011 },
            new JsonObject { ["id"] = "r3", ["type"] = "value_sep", ["attr"] = "gender", ["value"] = "duet", ["min"] = 5, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1012 },
            new JsonObject { ["id"] = "r4", ["type"] = "value_per_hour", ["attr"] = "keyword", ["value"] = "long songs", ["max"] = 1, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1013 },
            new JsonObject { ["id"] = "r5", ["type"] = "no_segue", ["attr"] = "gender", ["value"] = "group", ["to"] = "duet", ["enabled"] = true, ["is_hard"] = false, ["priority"] = 5 }));
        using (env)
        {
            var d1 = Day(env, clk, TestEnv.Day);
            Assert.True(d1.Count(e => e.SongId is not null) > 150);                                  // a real day, mostly filled
            // the oracle: plain loops over the finished log, filled neighbours only (a gap ends a comparison)
            var songs = d1.Select(e => e.SongId is null ? null : ids[e.SongId]).ToList();
            for (int i = 0; i < songs.Count; i++)
            {
                var s = songs[i]; if (s is null) continue;
                if (s.Gender == "female") Assert.False(i >= 1 && songs[i - 1]?.Gender == "female", $"two females in a row at {d1[i].ScheduledTime}");
                if (i >= 1 && songs[i - 1] is { Tempo: "slow" } && s.Tempo == "fast") Assert.Fail($"slow then fast at {d1[i].ScheduledTime}");
                if (s.Gender == "duet") for (int k = Math.Max(0, i - 5); k < i; k++) Assert.False(songs[k]?.Gender == "duet", $"duets too close at {d1[i].ScheduledTime}");
            }
            foreach (var hour in d1.Where(e => e.SongId is not null).GroupBy(e => e.ScheduledTime!.Value.Hour))
                Assert.True(hour.Count(e => ids[e.SongId!].Keywords.Contains("long songs")) <= 1, $"two long songs in hour {hour.Key}");
            // the audit judges the same log with the same rules: no hard break, and its separate calculation agrees
            using var c = env.Db.Open();
            var rep = Audit.Build(c, env.T, env.GetLog(d1[0].LogId));
            Assert.Equal(0, rep.Count("HARD-VIOLATION"));
            Assert.Empty(rep.Disagreements);
            Assert.Contains(rep.RuleSets.SelectMany(rs => rs.Rules), l => l.Contains("no_segue") && l.Contains("value=slow") && l.Contains("to=fast"));
        }
    }

    [Fact]
    public void Prior_day_rules_hold_across_two_generated_days_and_the_audit_agrees()
    {
        var (env, clk, ids) = World((e, cat) => e.Rules(
            TestEnv.Rule("title_sep", 1000, hard: true), TestEnv.Rule("artist_sep", 1001, hard: true),
            new JsonObject { ["id"] = "y1", ["type"] = "yesterday_window", ["minutes"] = 54, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1010 },
            new JsonObject { ["id"] = "y2", ["type"] = "artist_yesterday", ["minutes"] = 30, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1011 }));
        using (env)
        {
            var d1 = Day(env, clk, TestEnv.Day);
            var d2 = Day(env, clk, TestEnv.Day.AddDays(1));
            Assert.True(d2.Count(e => e.SongId is not null) > 150);
            foreach (var e in d2.Where(e => e.SongId is not null))
            {
                var t = e.ScheduledTime!.Value; var s = ids[e.SongId!];
                foreach (var p in d1.Where(p => p.SongId is not null))
                {
                    var gap = Math.Abs((t - p.ScheduledTime!.Value).TotalMinutes - 1440);
                    if (p.SongId == e.SongId) Assert.True(gap >= 54, $"{s.Title} came round {gap} min from yesterday's time");
                    if (ids[p.SongId!].ArtistId == s.ArtistId) Assert.True(gap >= 30, $"artist came round {gap} min from yesterday's time");
                }
            }
            using var c = env.Db.Open();
            var rep = Audit.Build(c, env.T, env.GetLog(d2[0].LogId));
            Assert.Equal(0, rep.Count("HARD-VIOLATION"));
            Assert.Empty(rep.Disagreements);
        }
    }

    [Fact]
    public void The_audit_reports_a_hand_made_break_of_a_per_value_rule_and_its_own_calculation_agrees()
    {
        var (env, clk, ids) = World((e, cat) => e.Rules(
            new JsonObject { ["id"] = "r4", ["type"] = "value_per_hour", ["attr"] = "keyword", ["value"] = "long songs", ["max"] = 1, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1013 }));
        using (env)
        {
            var log = env.Gen(clk).Log!;
            var entries = env.Entries(log.Id).Where(e => e.ClockPositionType == "music" && e.SongId is not null).OrderBy(e => e.ScheduledTime).ToList();
            var longs = ids.Values.Where(s => s.Keywords.Contains("long songs")).ToList();
            var hour = entries.Where(e => e.ScheduledTime!.Value.Hour == 12).ToList();
            // two long songs in hour 12 by hand
            using (var c = env.Db.Open())
            {
                Db.Execute(c, "UPDATE schedule_entries SET song_id = @s, was_manual = 1 WHERE id = @e", new { s = longs[0].Id, e = hour[0].Id });
                Db.Execute(c, "UPDATE schedule_entries SET song_id = @s, was_manual = 1 WHERE id = @e", new { s = longs[1].Id, e = hour[1].Id });
            }
            using var c2 = env.Db.Open();
            var rep = Audit.Build(c2, env.T, env.GetLog(log.Id));
            Assert.Contains(rep.Slots, s => s.Violations.Any(v => v.RuleName.StartsWith("value_per_hour:")));
            Assert.Empty(rep.Disagreements);                              // the separate calculation sees the same break
        }
    }
}
