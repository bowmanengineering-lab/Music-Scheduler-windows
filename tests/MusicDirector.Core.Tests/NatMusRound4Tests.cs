using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The fixes from the review of the per-value rules.</summary>
public class NatMusRound4Tests
{
    private static readonly DateTime T0 = new(2026, 12, 14, 10, 0, 0);
    private static DateTime At(int slot) => T0.AddMinutes(slot * 4);

    private static Song S(string artist = "a", string gender = "", params string[] keywords) => new() { Title = "t" + Guid.NewGuid().ToString("N")[..4], ArtistId = artist, Gender = gender, Keywords = keywords.ToList() };
    private static Rule R(string type, bool hard, Action<Rule> set) { var r = new Rule { Id = type, Type = type, Enabled = true, IsHard = hard, Priority = hard ? 1000 : 10 }; set(r); return r; }

    private static History Slots(int n)
    {
        var h = new History(null, null);
        for (int i = 0; i < n; i++) h.RegisterSlot(At(i), i);
        return h;
    }

    // ── 1: "songs between" is counted in slots, the same way when a slot is filled early or late ──

    [Fact]
    public void Separation_is_counted_in_slots_so_a_gap_that_is_filled_later_changes_nothing()
    {
        var rule = R("value_sep", true, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 4; });
        var rules = new List<Rule> { rule };
        var h = Slots(8);
        h.Add(At(1), 1, S(gender: "duet"), "c", Engine.HardAdjacency(rules));
        h.Add(At(2), 2, S(), "c", Engine.HardAdjacency(rules));
        h.Add(At(4), 4, S(), "c", Engine.HardAdjacency(rules));
        // slot 3 is still empty: the second duet at slot 5 is four slots from the first. The old walk stopped at the gap and let it through.
        Assert.Single(RuleChecks.CheckConfigurableRules(S(gender: "duet"), h, At(5), rules, null, null, 5));
        Assert.Empty(RuleChecks.CheckConfigurableRules(S(gender: "duet"), h, At(6), rules, null, null, 6));    // five slots away: legal
        h.Add(At(6), 6, S(gender: "duet"), "c", Engine.HardAdjacency(rules));
        // filling the gap with a song that has no value can only add distance: nothing to report, from the song or for its neighbours
        var filler = S();
        Assert.Empty(RuleChecks.CheckConfigurableRules(filler, h, At(3), rules, null, null, 3));
        Assert.Empty(Engine.NeighbourViolations(filler, h, At(3), 3));
        Assert.Empty(Engine.NeighbourViolations(S(), h, At(5), 5));
    }

    [Fact]
    public void A_placed_song_further_than_the_next_slot_is_protected_by_its_own_separation_rule()
    {
        var rule = R("value_sep", true, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 4; });
        var h = Slots(8);
        h.Add(At(1), 1, S(gender: "duet"), "c", Engine.HardAdjacency(new List<Rule> { rule }));   // asks for four slots of air
        h.Add(At(2), 2, S(), "c");                                                                // an ordinary song between
        // a duet chosen for slot 3 under a rule list that has no separation rule: the placed duet two slots away is the one who objects
        var bad = Engine.NeighbourViolations(S(gender: "duet"), h, At(3), 3);
        Assert.Contains(bad, v => v.IsHard && v.RuleName.StartsWith("value_sep:gender=duet:4:hard"));
        Assert.Empty(Engine.NeighbourViolations(S(gender: "duet"), h, At(6), 6));                 // five away: fine
        Assert.Empty(Engine.NeighbourViolations(S(gender: "male"), h, At(3), 3));
    }

    [Fact]
    public void The_slot_walks_agree_with_the_old_iterator_walks()
    {
        var rnd = new Random(7);
        for (int round = 0; round < 200; round++)
        {
            var h = Slots(14);
            var placed = new Song?[14];
            for (int i = 0; i < 14; i++) if (rnd.Next(3) > 0 && i != 7) { placed[i] = S(gender: rnd.Next(2) == 0 ? "female" : "male"); h.Add(At(i), i, placed[i]!, "c"); }
            foreach (var cap in new[] { 1, 2, 3, 5 })
            {
                int run = 0;
                foreach (var side in new[] { h.Before(At(7), 7), h.After(At(7), 7) })
                {
                    foreach (var e in side) { if (!e.Song.HasAttributeValue("gender", "female")) break; run++; if (run >= cap) break; }
                    if (run >= cap) break;
                }
                Assert.Equal(run, h.ValueRun(At(7), 7, "gender", "female", cap));
            }
            foreach (var n in new[] { 1, 3, 6 })
            {
                bool near = false;
                for (int d = 1; d <= n; d++) near |= (7 - d >= 0 && placed[7 - d]?.Gender == "female") || (7 + d < 14 && placed[7 + d]?.Gender == "female");
                Assert.Equal(near, h.ValueWithinSlots(At(7), 7, n, "gender", "female"));
            }
        }
    }

    // ── 2: unscheduled aired plays count in the hour ──

    [Fact]
    public void A_play_that_aired_unscheduled_counts_against_max_per_hour_in_the_engine_and_the_audit()
    {
        var rule = R("value_per_hour", true, r => { r.Attr = "keyword"; r.Value = "long songs"; r.Max = 1; });
        var h = new History(null, null);
        h.AddExtra(T0.AddMinutes(5), S(keywords: "long songs"));
        Assert.Single(RuleChecks.CheckConfigurableRules(S(keywords: "long songs"), h, T0.AddMinutes(30), new List<Rule> { rule }, null, null, 3));
        Assert.Empty(RuleChecks.CheckConfigurableRules(S(keywords: "long songs"), h, T0.AddMinutes(65), new List<Rule> { rule }, null, null, 3));   // next hour

        using var env = new TestEnv();
        var cat = env.Cat("MUS", 0, 5);
        var longs = new List<Song>();
        for (int i = 0; i < 60; i++) { var s = env.Song(cat, env.Artist("a" + i), "s" + i, x => { if (i % 3 == 0) x.Keywords = new() { "long songs" }; }); if (i % 3 == 0) longs.Add(s); }
        var clk = env.Clock(Enumerable.Range(0, 8).Select(k => ("music", (Category?)cat, k * 420)));
        env.Rules(TestEnv.Rule("title_sep", 1000, hard: true),
            new JsonObject { ["id"] = "p", ["type"] = "value_per_hour", ["attr"] = "keyword", ["value"] = "long songs", ["max"] = 1, ["enabled"] = true, ["is_hard"] = true, ["priority"] = 1010 });
        using (var c = env.Db.Open())   // a long song aired by itself at 14:20
            Db.Execute(c, "INSERT INTO air_extras (id, station_id, song_id, played_at, source, created_at) VALUES (@i, @s, @song, @at, 'manual', @now)",
                new { i = Guid.NewGuid().ToString(), s = env.T.StationId, song = longs[0].Id, at = TestEnv.Day.ToDateTime(new TimeOnly(14, 20)), now = DateTime.UtcNow });
        var log = env.Gen(clk).Log!;
        var inHour = env.Entries(log.Id).Where(e => e.SongId is not null && e.ScheduledTime is { Hour: 14 }).Select(e => env.GetSong(e.SongId!)).ToList();
        Assert.NotEmpty(inHour);
        Assert.DoesNotContain(inHour, s => s.Keywords.Contains("long songs"));                    // the hour already had its one long song
        using var c2 = env.Db.Open();
        var rep = Audit.Build(c2, env.T, env.GetLog(log.Id));
        Assert.Equal(0, rep.Count("HARD-VIOLATION")); Assert.Empty(rep.Disagreements);
    }

    // ── 3: unique violation names ──

    [Fact]
    public void Every_per_value_rule_names_its_violations_after_itself()
    {
        var a = R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; });
        var b = R("value_run", false, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; });
        var c = R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 3; });
        var d = R("value_run", true, r => { r.Attr = "gender"; r.Value = "male"; r.Max = 2; });
        var names = new[] { a, b, c, d,
            R("no_segue", true, r => { r.Attr = "tempo"; r.Value = "slow"; r.To = "fast"; }), R("no_segue", true, r => { r.Attr = "tempo"; r.Value = "fast"; r.To = "slow"; }),
            R("value_sep", true, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 3; }), R("value_sep", false, r => { r.Attr = "gender"; r.Value = "duet"; r.Min = 3; }),
            R("value_per_hour", true, r => { r.Attr = "genre"; r.Value = "Oldies"; r.Max = 2; }), R("value_per_hour", true, r => { r.Attr = "keyword"; r.Value = "short songs"; r.Max = 2; }),
            R("yesterday_window", true, r => r.Minutes = 54), R("yesterday_window", false, r => r.Minutes = 80), R("artist_yesterday", true, r => r.Minutes = 54) }
            .Select(RuleChecks.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        // a hard and a soft rule on the same subject both report, under their own names: neither hides behind the other
        var h = Slots(4);
        h.Add(At(0), 0, S(gender: "female"), "c"); h.Add(At(1), 1, S(gender: "female"), "c");
        var viols = RuleChecks.CheckConfigurableRules(S(gender: "female"), h, At(2), new List<Rule> { b, a }, null, null, 2);
        Assert.Equal(2, viols.Count);
        Assert.Equal(2, viols.Select(v => v.RuleName).Distinct().Count());
        Assert.Contains(viols, v => v.IsHard); Assert.Contains(viols, v => !v.IsHard);
        Assert.All(viols, v => Assert.Equal("gender run", v.Label));                              // the label people read stays plain
    }

    [Fact]
    public void A_soft_baseline_cannot_hide_a_new_hard_break_next_door()
    {
        // the neighbour already breaks the soft "max 1" run (a baseline), and the candidate would also push it over the hard "max 2": the hard break is still reported
        var hard = R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 2; });
        var soft = R("value_run", true, r => { r.Attr = "gender"; r.Value = "female"; r.Max = 1; });   // hard too, so it is in the neighbour's adjacency rules
        var h = Slots(5);
        h.Add(At(1), 1, S(gender: "female"), "c", Engine.HardAdjacency(new List<Rule> { soft, hard }));
        h.Add(At(2), 2, S(gender: "female"), "c", Engine.HardAdjacency(new List<Rule> { soft, hard }));   // the pair already breaks "max 1" for both
        var v = Engine.NeighbourViolations(S(gender: "female"), h, At(3), 3);
        Assert.Contains(v, x => x.RuleName.StartsWith("value_run:gender=female:2:hard"));
    }

    // ── 5: the importer ──

    private static (TestEnv Env, MemoryNatMusSource Src) World()
    {
        var env = new TestEnv();
        return (env, NatMusImporterTests.Synth());
    }

    private static void Row(MemoryNatMusSource s, string type, string id, string restr, string nv, string pf, string pts)
        => s.Add("Rules", ("RuleSet", "1"), ("RuleType", type), ("RuleID", id), ("RestrictionType", restr), ("NeverViolate", nv), ("Preferred", pf), ("Points", pts));

    [Fact]
    public void A_mood_rule_is_not_mapped_because_the_five_steps_cannot_be_kept_apart()
    {
        var (env, s) = World(); using (env)
        {
            Row(s, "Mood", "1", "Max-in-a-Row", "3", "2", "100");
            Row(s, "Mood", "5", "No-Segue-To", "", "1", "300");
            var prev = new NatMusImporter(env.Db).Preview(s, new NatMusOptions());
            Assert.Contains(prev.RuleReport, l => l.StartsWith("NOT MAPPED") && l.Contains("Mood 1") && l.Contains("unordered"));
            Assert.Contains(prev.RuleReport, l => l.StartsWith("NOT MAPPED") && l.Contains("Mood 5"));
            Assert.Contains(prev.Skipped, l => l.Contains("mood is approximated"));
            var res = new NatMusImporter(env.Db).Import(s, env.T, new NatMusOptions());
            var rules = Rule.ListFromJson(env.Db.Open().Let(c => Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId })!.Rules));
            Assert.DoesNotContain(rules, r => r.Attr == "mood");
        }
    }

    [Fact]
    public void A_row_repeated_in_the_backup_makes_no_second_rule_and_names_may_be_in_any_case()
    {
        var (env, s) = World(); using (env)
        {
            Row(s, "Prior Day", "", "Minimum Separation", "00:54", "01:20", "400");                       // the same row again
            Row(s, "gender", "M", "max-in-a-row", "2", "1", "200");                                           // lower case
            Row(s, "GENDER", "M", "MAX-IN-A-ROW", "2", "1", "200");                                           // and a repeat of it
            var prev = new NatMusImporter(env.Db).Preview(s, new NatMusOptions());
            Assert.Equal(0, prev.RuleReport.Count(l => l.StartsWith("NOT MAPPED") && l.Contains("gender", StringComparison.OrdinalIgnoreCase)));
            var res = new NatMusImporter(env.Db).Import(s, env.T, new NatMusOptions());
            List<Rule> rules; using (var c = env.Db.Open()) rules = Rule.ListFromJson(Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId })!.Rules);
            Assert.Single(rules, r => r.Type == "yesterday_window" && r.IsHard);                             // one hard and one soft per distinct threshold
            Assert.Single(rules, r => r.Type == "yesterday_window" && !r.IsHard);
            Assert.Single(rules, r => r.Type == "value_run" && r.Value == "male" && r.IsHard);
            Assert.Single(rules, r => r.Type == "value_run" && r.Value == "male" && !r.IsHard);
        }
    }

    [Fact]
    public void An_Other_letter_becomes_a_keyword_only_when_an_imported_rule_uses_it()
    {
        var (env, s) = World(); using (env)
        {
            s.Add("RuleNames", ("RuleType", "Other"), ("RuleID", "L"), ("RuleName", "Long songs")); s.Add("RuleNames", ("RuleType", "Other"), ("RuleID", "S"), ("RuleName", "Short songs"));
            foreach (var (id, other) in new[] { ("30", "L"), ("31", "S") })
                s.Add("Songs", ("SongID", id), ("Title", "OT" + id), ("Artist1ID", "1"), ("Artist2ID", "0"), ("Category", "A"), ("Source", "M0000" + id), ("Length", "03:00"), ("Other", other), ("TempoIn", "3"));
            Row(s, "Other", "L", "Max-per-Hour", "1", "", "");
            var res = new NatMusImporter(env.Db).Import(s, env.T, new NatMusOptions());
            using var c = env.Db.Open();
            var l = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND title = 'OT30'", new { g = res.GroupId })!;
            var sh = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND title = 'OT31'", new { g = res.GroupId })!;
            Assert.Contains("long songs", l.Keywords); Assert.Empty(sh.Keywords);                            // S has no rule: its songs are left alone
            Assert.Contains(res.Counts.RuleReport, x => x.Contains("keyword \"long songs\""));
        }
    }

    [Fact]
    public void A_separation_rule_shows_the_original_value_and_how_it_was_read()
    {
        var (env, s) = World(); using (env)
        {
            s.Add("RuleNames", ("RuleType", "Style"), ("RuleID", "O"), ("RuleName", "Oldies"));
            Row(s, "Style", "O", "Minimum Separation", "4", "9", "500");
            var line = new NatMusImporter(env.Db).Preview(s, new NatMusOptions()).RuleReport.Single(l => l.Contains("Style O") && l.Contains("Minimum Separation"));
            Assert.Contains("min 4 songs apart (hard)", line); Assert.Contains("min 9 songs apart (soft)", line);
            Assert.Contains("original never=4, preferred=9", line); Assert.Contains("assumed songs, not hours", line);
        }
    }
}

internal static class LetExt { public static R Let<T, R>(this T x, Func<T, R> f) => f(x); }
