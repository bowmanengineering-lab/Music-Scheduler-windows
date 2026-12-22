using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>Ported from backend/tests/test_scheduler.py: the engine must behave as the web app's.</summary>
public class SchedulerTests
{
    private static readonly DateOnly Day = TestEnv.Day;

    [Fact]
    public void A_non_music_category_follows_the_rules_its_clock_sets_for_it_and_is_left_alone_without_them()
    {
        using var env = new TestEnv();
        var liners = env.Cat("LIN", 0, 60, type: "non_music");
        env.Song(liners, env.Artist("Voice"), "only liner");
        int FilledOf(ScheduleLog log) { using var cn = env.Db.Open(); return Db.Query<ScheduleEntry>(cn, "SELECT * FROM schedule_entries WHERE log_id = @l", new { l = log.Id }).Count(e => e.ClockPositionType == "liner" && e.SongId is not null); }

        var free = env.Gen(env.Clock(new[] { ("liner", (Category?)liners, 0) }, name: "free"), Day).Log!;
        Assert.Equal(24, FilledOf(free));

        var rule = new JsonObject { ["id"] = "title_sep", ["type"] = "title_sep", ["label"] = "Title Separation", ["enabled"] = true, ["is_hard"] = true, ["minutes"] = 180 };
        var rules = new JsonObject { [liners.Id] = new JsonArray(rule) };
        var ruled = env.Gen(env.Clock(new[] { ("liner", (Category?)liners, 0) }, name: "ruled", categoryRules: rules), Day.AddDays(1)).Log!;
        var n = FilledOf(ruled);
        Assert.InRange(n, 7, 9);   // one play every three hours
    }

    [Fact]
    public void Same_timestamp_plays_count_for_rotation_so_one_song_does_not_repeat_inside_the_hour()
    {
        // clock positions with no offsets share one time; with a short pool and separation relaxed, a song just placed must not look rested
        using var env = new TestEnv();
        var a = env.Cat("ANC", 0, 400);
        for (int i = 0; i < 8; i++) env.Song(a, env.Artist($"sametime{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 0), ("music", a, 0) }, rules: new JsonArray(new JsonObject { ["id"] = "title_sep", ["type"] = "title_sep", ["label"] = "Title Separation", ["enabled"] = true, ["is_hard"] = false, ["priority"] = 1, ["minutes"] = 400 }));
        var (log, _) = env.Gen(clk);
        var byHour = env.MusicEntries(log!.Id).GroupBy(e => e.Hour).ToList();
        Assert.NotEmpty(byHour);
        Assert.All(byHour, g => { Assert.Equal(3, g.Count()); Assert.Equal(3, g.Select(e => e.SongId).Distinct().Count()); });
    }

    [Fact]
    public void Order0_category_enforces_daypart()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var others = Enumerable.Range(0, 6).Select(i => env.Song(a, env.Artist($"art{i}"))).ToList();
        var dp = env.Song(a, env.Artist("dp"), setup: s => s.DaypartRestrictions = Enumerable.Range(0, 24).Select(h => new DaypartRestriction { Day = 0, Hour = h }).ToList());
        for (int i = 0; i < others.Count; i++) env.SetLast(others[i], new DateTime(2026, 12, 1, i, 0, 0));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        var placed = env.MusicEntries(log!.Id).Select(e => e.SongId).ToHashSet();
        Assert.DoesNotContain(dp.Id, placed);
        Assert.NotEmpty(placed);
    }

    [Fact]
    public void Order0_artist_separation_checks_first_pass_songs()
    {
        using var env = new TestEnv();
        var p = env.Cat("PRI", 1, 60);
        var a = env.Cat("AAA", 0, 240);
        var x = env.Artist("X");
        env.Song(p, x, "px");
        var ax = env.Song(a, x, "ax");
        for (int i = 0; i < 6; i++) env.SetLast(env.Song(a, env.Artist($"o{i}")), new DateTime(2026, 12, 1, i, 0, 0));
        var clk = env.Clock(new[] { ("music", (Category?)p, 0), ("music", a, 0) });
        var (log, _) = env.Gen(clk);
        var placed = env.MusicEntries(log!.Id);
        Assert.DoesNotContain(ax.Id, placed.Select(e => e.SongId));
        Assert.All(placed.Where(e => e.CategoryId == p.Id), e => Assert.NotNull(e.SongId));
    }

    [Fact]
    public void First_pass_has_only_yesterdays_song_and_later_passes_relax_soft_rules()
    {
        // Pass 1 fills an empty log: its only rule is Yesterday's Song (nothing to exclude without a previous day), so every slot fills and nothing is recorded against it.
        // A later pass keeps its configured rules (a soft one is relaxed to fill, and recorded).
        using var env = new TestEnv();
        var first = env.Cat("ONE", 1, 240);
        var later = env.Cat("TWO", 2, 240);
        env.Song(first, env.Artist("only1"));
        env.Song(later, env.Artist("only2"));
        var clk = env.Clock(new[] { ("music", (Category?)first, 0), ("music", later, 0) }, rules: new JsonArray(new JsonObject { ["id"] = "title_sep", ["type"] = "title_sep", ["label"] = "Title Separation", ["enabled"] = true, ["is_hard"] = false, ["priority"] = 1, ["minutes"] = 240 }));
        var (log, _) = env.Gen(clk);
        var es = env.MusicEntries(log!.Id);
        var ones = es.Where(e => e.CategoryId == first.Id).ToList();
        var twos = es.Where(e => e.CategoryId == later.Id).ToList();
        Assert.Equal(24, ones.Count);
        Assert.All(ones, e => { Assert.NotNull(e.SongId); Assert.Empty(e.RuleViolations); });      // no rule, so no empty slot
        Assert.Equal(24, twos.Count);
        Assert.All(twos, e => Assert.NotNull(e.SongId));                                           // the later pass relaxes its soft rule to fill
        Assert.Contains(twos.Skip(1).SelectMany(e => e.RuleViolations.OfType<JsonObject>()), v => v["rule"]!.GetValue<string>() == "title_separation" && v["severity"]!.GetValue<string>() == "soft");
    }

    private static JsonObject Yh(bool enabled = true, bool hard = true) => new() { ["id"] = "yh", ["type"] = "yesterday_hour", ["label"] = "Yesterday's Song", ["enabled"] = enabled, ["is_hard"] = hard, ["priority"] = 3 };

    [Fact]
    public void First_pass_never_uses_yesterdays_song_for_the_hour_and_ignores_the_other_rules()
    {
        using var env = new TestEnv();
        var a = env.Cat("ANC", 1, 400);
        for (int i = 0; i < 10; i++) { var k = i % 2 == 1 ? "C" : "F#"; var b = 80 + 15 * i; env.Song(a, env.Artist($"y{i}"), setup: s => { s.Key = k; s.Bpm = b; }); }
        JsonObject H(string type, int pri, Action<JsonObject>? more = null) { var o = new JsonObject { ["id"] = type, ["type"] = type, ["label"] = type, ["enabled"] = true, ["is_hard"] = true, ["priority"] = pri }; more?.Invoke(o); return o; }
        var rules = new JsonArray(H("title_sep", 1, o => o["minutes"] = 400), H("same_hour_diff_day", 4, o => o["window"] = 7), H("bpm_change", 6, o => o["max_pct"] = 5), H("key_mix", 5));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 0), ("music", a, 0) }, rules: rules);
        var d1 = env.Gen(clk, TestEnv.Day.AddDays(-1)).Log!;
        var d2 = env.Gen(clk).Log!;
        var yest = env.MusicEntries(d1.Id).GroupBy(e => e.Hour).ToDictionary(g => g.Key, g => g.Select(e => e.SongId).ToHashSet());
        var today = env.MusicEntries(d2.Id);
        Assert.All(today, e => Assert.NotNull(e.SongId));                                      // every first-pass slot fills
        Assert.All(today, e => Assert.DoesNotContain(e.SongId, yest[e.Hour]));                 // nothing from yesterday's same hour
        Assert.All(today, e => Assert.Empty(e.RuleViolations));                                // and none of the other rules is checked
    }

    [Fact]
    public void First_pass_without_a_previous_day_fills_everything()
    {
        using var env = new TestEnv();
        var a = env.Cat("ANC", 1, 400);
        for (int i = 0; i < 3; i++) env.Song(a, env.Artist($"n{i}"));
        var log = env.Gen(env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 0) })).Log!;
        Assert.All(env.MusicEntries(log.Id), e => Assert.NotNull(e.SongId));
    }

    [Fact]
    public void First_pass_yesterday_rule_configured_soft_disabled_or_absent()
    {
        // one song, one slot an hour: yesterday it played every hour
        List<ScheduleEntry> Run(JsonArray? rules)
        {
            using var env = new TestEnv();
            var a = env.Cat("ANC", 1, 60);
            env.Song(a, env.Artist("only"));
            var clk = env.Clock(new[] { ("music", (Category?)a, 0) }, rules: rules);
            env.Gen(clk, TestEnv.Day.AddDays(-1));
            return env.MusicEntries(env.Gen(clk).Log!.Id);
        }
        string ViolationRules(ScheduleEntry e) => string.Join(",", e.RuleViolations.OfType<JsonObject>().Select(v => v["rule"]?.GetValue<string>() + ":" + v["severity"]?.GetValue<string>()));
        foreach (var es in new[] { Run(null), Run(new JsonArray(Yh())) })                       // absent (synthesized, hard) and configured hard
        {
            Assert.All(es, e => Assert.Null(e.SongId));
            Assert.All(es, e => Assert.Contains("Yesterday", e.RuleViolations.OfType<JsonObject>().First()["reason"]!.GetValue<string>()));   // it says why
        }
        Assert.All(Run(new JsonArray(Yh(hard: false))), e => { Assert.NotNull(e.SongId); Assert.Contains("yesterday_hour:soft", ViolationRules(e)); });   // soft: relaxed and recorded
        Assert.All(Run(new JsonArray(Yh(enabled: false))), e => { Assert.NotNull(e.SongId); Assert.Empty(e.RuleViolations); });                          // switched off stays off
    }

    [Fact]
    public void First_pass_songs_still_respect_their_own_daypart_and_max_plays()
    {
        using var env = new TestEnv();
        var first = env.Cat("ONE", 1, 60);
        var capped = env.Song(first, env.Artist("capped"), setup: s => s.MaxPlaysPerDay = 2);
        var barred = env.Song(first, env.Artist("barred"), setup: s => s.DaypartRestrictions = Enumerable.Range(0, 24).Select(h => new DaypartRestriction { Day = 0, Hour = h }).ToList());
        var free = env.Song(first, env.Artist("free"));
        var (log, _) = env.Gen(env.Clock(new[] { ("music", (Category?)first, 0), ("music", first, 0) }));
        var ids = env.MusicEntries(log!.Id).Select(e => e.SongId).ToList();
        Assert.True(ids.Count(i => i == capped.Id) <= 2);
        Assert.DoesNotContain(barred.Id, ids);
        Assert.True(ids.Count(i => i == free.Id) >= 40);
    }

    [Fact]
    public void A_Yacht_shaped_first_pass_fills_every_slot_with_seven_prior_days()
    {
        // 21 anchors, three slots an hour, hard title 400, artist 45, same-hour 7 days (with 7 prior days of logs), BPM and key rules:
        // the log is empty during pass 1, so none of them can apply and every anchor slot fills, no song twice in an hour.
        using var env = new TestEnv();
        var rnd = new Random(3);
        var keys = new[] { "C", "G", "D", "A", "E", "B", "F#", "Db", "Ab", "Eb", "Bb", "F" };
        var anc = env.Cat("ANC", 1, 240); var other = env.Cat("PWR", 2, 240);
        for (int i = 0; i < 21; i++) { var k = keys[rnd.Next(keys.Length)]; var b = 70 + rnd.Next(80); env.Song(anc, env.Artist($"a{i}"), setup: s => { s.Key = k; s.Bpm = b; }); }
        for (int i = 0; i < 60; i++) { var k = keys[rnd.Next(keys.Length)]; var b = 70 + rnd.Next(80); env.Song(other, env.Artist($"p{i}"), setup: s => { s.Key = k; s.Bpm = b; }); }
        JsonObject Hard(string type, int pri, Action<JsonObject>? more = null) { var o = new JsonObject { ["id"] = type, ["type"] = type, ["label"] = type, ["enabled"] = true, ["is_hard"] = true, ["priority"] = pri }; more?.Invoke(o); return o; }
        var rules = new JsonArray(Hard("title_sep", 1, o => o["minutes"] = 400), Hard("artist_sep", 2, o => o["minutes"] = 45), Hard("same_hour_diff_day", 4, o => o["window"] = 7),
                                  Hard("bpm_change", 6, o => o["max_pct"] = 20), Hard("key_mix", 5));
        var clk = env.Clock(new[] { ("music", (Category?)anc, 0), ("music", other, 0), ("music", anc, 0), ("music", other, 0), ("music", anc, 0), ("music", other, 0) }, rules: rules);
        ScheduleLog? prev = null;
        for (int k = 7; k >= 1; k--) { var l = env.Gen(clk, TestEnv.Day.AddDays(-k)).Log!; if (k == 1) prev = l; }
        var log = env.Gen(clk).Log!;
        var ancs = env.MusicEntries(log.Id).Where(e => e.CategoryId == anc.Id).ToList();
        Assert.Equal(72, ancs.Count);
        Assert.True(ancs.All(e => e.SongId is not null), $"{ancs.Count(e => e.SongId is null)} anchor slots empty");
        Assert.All(ancs.GroupBy(e => e.Hour), g => Assert.Equal(g.Count(), g.Select(e => e.SongId).Distinct().Count()));   // rotation spreads: no song twice inside an hour
        Assert.All(ancs, e => Assert.Empty(e.RuleViolations));
        var yday = env.MusicEntries(prev!.Id).Where(e => e.CategoryId == anc.Id).GroupBy(e => e.Hour).ToDictionary(g => g.Key, g => g.Select(e => e.SongId).ToHashSet());
        Assert.All(ancs, e => Assert.DoesNotContain(e.SongId, yday.GetValueOrDefault(e.Hour) ?? new HashSet<string?>()));   // Yesterday's Song holds against the seeded previous day
        var rep = new ScheduleService(env.Db, new SettingsService(env.Db)).AuditLog(env.T, log.Id);
        Assert.NotEqual("error", Scheduler.Audit.Summarize(rep).Level);
    }

    [Fact]
    public void Soft_rule_relaxation_recorded_for_order0()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"a{i}"), setup: s => s.Keywords = new() { "xmas" });
        env.Rules(TestEnv.Rule("keyword_sep", 5, minutes: 600, label: "Keyword Sep"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        var placed = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).ToList();
        Assert.Equal(24, placed.Count);
        Assert.Contains(placed, e => e.RuleViolations.OfType<JsonObject>().Any(v => v["rule"]!.GetValue<string>() == "keyword_separation" && v["severity"]!.GetValue<string>() == "soft"));
    }

    [Fact]
    public void Two_song_category_with_240_min_rest()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240);
        env.Song(a, env.Artist("a1")); env.Song(a, env.Artist("a2"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        var entries = env.MusicEntries(log!.Id);
        Assert.True(TestEnv.GapsOk(entries, 240, e => e.SongId!));
        Assert.Contains(entries, e => e.SongId is not null);
        foreach (var e in entries.Where(e => e.SongId is null))
            Assert.Equal("no_candidate", e.RuleViolations[0]!["rule"]!.GetValue<string>());
    }

    [Fact]
    public void Same_artist_across_categories()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240); var b = env.Cat("BBB", 0, 240);
        var x = env.Artist("X");
        var xIds = new HashSet<string>();
        for (int i = 0; i < 3; i++) { xIds.Add(env.Song(a, x).Id); xIds.Add(env.Song(b, x).Id); }
        for (int i = 0; i < 8; i++) { env.Song(a, env.Artist($"a{i}")); env.Song(b, env.Artist($"b{i}")); }
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", b, 1800) });
        var (log, _) = env.Gen(clk);
        var xPlays = env.MusicEntries(log!.Id).Where(e => e.SongId is not null && xIds.Contains(e.SongId)).ToList();
        Assert.NotEmpty(xPlays);
        Assert.True(TestEnv.GapsOk(xPlays, 180, _ => "X"));
    }

    [Fact]
    public void Separation_sees_later_entries_from_earlier_pass()
    {
        using var env = new TestEnv();
        var p = env.Cat("PRI", 1, 60); var a = env.Cat("AAA", 0, 240);
        var y = env.Artist("Y");
        env.Song(p, y, "py");
        var ay = env.Song(a, y, "ay", s => s.DaypartRestrictions = Enumerable.Range(0, 24).Where(h => h != 9).Select(h => new DaypartRestriction { Day = 0, Hour = h }).ToList());
        for (int i = 0; i < 6; i++) env.SetLast(env.Song(a, env.Artist($"o{i}")), new DateTime(2026, 12, 1, i, 0, 0));
        var plain = env.Clock(new[] { ("music", (Category?)a, 0) }, "plain");
        var withP = env.Clock(new[] { ("music", (Category?)p, 0), ("music", a, 0) }, "withp");
        var (log, _) = env.Gen(plain, hourMap: new Dictionary<int, string> { [10] = withP.Id });
        var entries = env.MusicEntries(log!.Id);
        Assert.DoesNotContain(ay.Id, entries.Select(e => e.SongId));
        Assert.Contains(entries, e => e.CategoryId == p.Id && e.SongId is not null && e.Hour == 10);
    }

    [Fact]
    public void Keyword_separation_hard()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var kw = Enumerable.Range(0, 4).Select(i => env.Song(a, env.Artist($"k{i}"), setup: s => s.Keywords = new() { "xmas" }).Id).ToHashSet();
        for (int i = 0; i < 8; i++) env.Song(a, env.Artist($"n{i}"), setup: s => s.Keywords = new() { "other" + i });
        env.Rules(TestEnv.Rule("keyword_sep", 5, hard: true, minutes: 120));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 1200), ("music", a, 2400) });
        var (log, _) = env.Gen(clk);
        var plays = env.MusicEntries(log!.Id).Where(e => e.SongId is not null && kw.Contains(e.SongId)).Select(e => e.ScheduledTime!.Value).OrderBy(x => x).ToList();
        Assert.NotEmpty(plays);
        for (int i = 1; i < plays.Count; i++) Assert.True(plays[i] - plays[i - 1] > TimeSpan.FromMinutes(120));
    }

    [Fact]
    public void Run_limit_is_time_relative()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 6; i++) { env.Song(a, env.Artist($"m{i}"), setup: s => s.Gender = "male"); env.Song(a, env.Artist($"f{i}"), setup: s => s.Gender = "female"); }
        env.Rules(TestEnv.Rule("run_limit", 5, hard: true, attr: "gender", max: 1));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 900), ("music", a, 1800), ("music", a, 2700) });
        var (log, _) = env.Gen(clk);
        var seq = env.Entries(log!.Id).Where(e => e.SongId is not null).Select(e => env.GetSong(e.SongId!).Gender).ToList();
        for (int i = 1; i < seq.Count; i++) Assert.NotEqual(seq[i - 1], seq[i]);
    }

    [Fact]
    public void History_lookups_use_neighbours_not_insertion_order()
    {
        var s1 = new Song { Id = "s1", ArtistId = "x", Bpm = 100 };
        var s2 = new Song { Id = "s2", ArtistId = "y", Bpm = 200 };
        var h = new History(null);
        var b = new DateTime(2026, 12, 14, 10, 0, 0);
        h.Add(b.AddHours(2), 0, s2, null);
        h.Add(b, 0, s1, null);
        Assert.Equal("s1", h.Before(b.AddHours(1), 0).First().Song.Id);
        Assert.Equal("s2", h.After(b.AddHours(1), 0).First().Song.Id);
    }

    [Fact]
    public void Single_pass_selection_matches_threshold_loop()
    {
        var rnd = new Random(7);
        var cat = new Category { Id = "c", RestPeriodMinutes = 120 };
        var pool = new List<Song>();
        var kws = new[] { "k1", "k2", "k3", "k4" };
        for (int i = 0; i < 40; i++)
        {
            pool.Add(new Song
            {
                Id = "s" + i, ArtistId = "a" + (i % 15), CategoryId = "c", Category = cat,
                Keywords = kws.OrderBy(_ => rnd.Next()).Take(2).ToList(), Gender = rnd.Next(2) == 0 ? "male" : "female",
                Bpm = rnd.Next(80, 141), LastScheduledAt = new DateTime(2026, 12, 1).AddMinutes(rnd.Next(0, 10000)),
            });
        }
        var rules = RuleLists.EnsureSeparationDefaults(new List<Rule>
        {
            Rule.FromJson(TestEnv.Rule("run_limit", 2, attr: "gender", max: 1)),
            Rule.FromJson(TestEnv.Rule("keyword_sep", 4, minutes: 90)),
            Rule.FromJson(TestEnv.Rule("bpm_change", 6, maxPct: 8)),
        });
        var hist = new History(null);
        var b = new DateTime(2026, 12, 14);
        for (int step = 0; step < 60; step++)
        {
            var t = b.AddMinutes(20 * step);
            var scored = pool.OrderByDescending(s => RuleChecks.RotationScore(s, t, hist)).ToList();
            Song? expected = null;
            foreach (var thr in new int?[] { null }.Concat(RuleLists.ActiveSoftPriorities(rules).Select(p => (int?)p)))
            {
                expected = scored.FirstOrDefault(c => RuleChecks.CheckConfigurableRules(c, hist, t, rules, thr, null, step).Count == 0);
                if (expected is not null) break;
            }
            var (got, _) = Engine.SelectCandidate(pool, t, hist, rules, null, step);
            Assert.Same(expected, got);
            if (got is not null) hist.Add(t, step, got, null);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public void Separation_across_midnight(int firstOffset, int secondOffset)
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 180);
        for (int i = 0; i < 3; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        env.Gen(clk, Day.AddDays(firstOffset));
        env.Gen(clk, Day.AddDays(secondOffset));
        var entries = env.MusicEntries();
        Assert.Equal(2, entries.Select(e => e.LogId).Distinct().Count());
        Assert.True(TestEnv.GapsOk(entries, 180, e => e.SongId!));
    }

    [Theory]
    [InlineData(-1, 23, 30, 0)]
    [InlineData(1, 0, 0, 23)]
    public void Midnight_neighbour_log_blocks_song(int neighbourOffset, int nbHour, int nbMinute, int startH)
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 180);
        var s1 = env.Song(a, env.Artist("a1"));
        var s2 = env.Song(a, env.Artist("a2"), setup: s => s.LastScheduledAt = new DateTime(2026, 12, 1));
        var nbDate = Day.AddDays(neighbourOffset);
        var nbTime = nbDate.ToDateTime(new TimeOnly(nbHour, nbMinute));
        using (var c = env.Db.Open())
        {
            var nb = new ScheduleLog { StationId = env.T.StationId, StationName = env.T.StationName, ScheduleDate = nbDate };
            Db.Insert(c, nb);
            Db.Insert(c, new ScheduleEntry { LogId = nb.Id, Position = 0, Hour = nbHour, ScheduledTime = nbTime, SongId = s1.Id, CategoryId = a.Id, ClockPositionType = "music" });
        }
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var d0 = Day.ToDateTime(new TimeOnly(startH, 0));
        var (log, _) = env.Gen(clk, start: d0, end: d0.AddHours(1));
        Assert.Equal(new[] { s2.Id }, env.MusicEntries(log!.Id).Select(e => e.SongId).ToArray());
    }

    [Fact]
    public void Max_plays_per_day()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var songs = Enumerable.Range(0, 3).Select(i => env.Song(a, env.Artist($"a{i}"), setup: s => s.MaxPlaysPerDay = 2)).ToList();
        var unlimited = env.Song(a, env.Artist("u"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        var counts = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).GroupBy(e => e.SongId!).ToDictionary(g => g.Key, g => g.Count());
        foreach (var s in songs) Assert.True(counts.GetValueOrDefault(s.Id) <= 2);
        Assert.True(counts.GetValueOrDefault(unlimited.Id) > 2);
    }

    [Fact]
    public void Week_grid_hour_clock_map()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60); var b = env.Cat("BBB", 0, 60); var h = env.Cat("HOL", 0, 60);
        foreach (var c_ in new[] { a, b, h }) for (int i = 0; i < 4; i++) env.Song(c_, env.Artist($"{c_.Name}{i}"));
        var ca = env.Clock(new[] { ("music", (Category?)a, 0) }, "A");
        var cb = env.Clock(new[] { ("music", (Category?)b, 0) }, "B");
        var ch = env.Clock(new[] { ("music", (Category?)h, 0) }, "H");
        var slots = Enumerable.Repeat<string?>(null, 168).ToList();
        for (int hr = 0; hr < 24; hr++) slots[0 * 24 + hr] = hr < 12 ? ca.Id : cb.Id;
        var svc = new ClockService(env.Db);
        svc.CreateGrid(env.T, new WeekGrid { Name = "hol", IsDefault = true, IsHoliday = true, Slots = Enumerable.Repeat<string?>(ch.Id, 168).ToList() });
        svc.CreateGrid(env.T, new WeekGrid { Name = "reg", IsDefault = true, IsHoliday = false, Slots = slots });
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        var (main, hourMap) = sched.ClockMapForDate(env.T, Day);
        Assert.Contains(main, new[] { ca.Id, cb.Id });
        var clk = new ClockService(env.Db).GetClock(env.T, main!)!;
        var (log, _) = env.Gen(clk, hourMap: hourMap);
        foreach (var e in env.MusicEntries(log!.Id)) Assert.Equal(e.Hour < 12 ? a.Id : b.Id, e.CategoryId);
    }

    [Fact]
    public void Play_history_consistent()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var songs = Enumerable.Range(0, 5).Select(i => env.Song(a, env.Artist($"a{i}"))).ToList();
        var future = new DateTime(2027, 6, 1);
        env.SetLast(songs[0], future);
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        int Count(string sid) { using var c = env.Db.Open(); return (int)Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries WHERE song_id = @s", new { s = sid }); }
        foreach (var s in songs) Assert.Equal(Count(s.Id), env.GetSong(s.Id).PlayCountTotal);
        Assert.Equal(future, env.GetSong(songs[0].Id).LastScheduledAt);
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        sched.UnscheduleMusic(env.T, log!.Id);
        Engine.FillMusicSlots(env.Db, env.T, env.GetLog(log.Id));
        foreach (var s in songs) Assert.Equal(Count(s.Id), env.GetSong(s.Id).PlayCountTotal);
        var e = env.MusicEntries(log.Id).First(x => x.SongId is not null);
        var before = env.GetSong(e.SongId!).PlayCountTotal;
        sched.ReplaceEntry(env.T, log.Id, e.Id, e.SongId!);
        sched.ReplaceEntry(env.T, log.Id, e.Id, e.SongId!);
        Assert.Equal(before, env.GetSong(e.SongId!).PlayCountTotal);
        sched.DeleteLog(env.T, log.Id);
        foreach (var s in songs) Assert.Equal(0, env.GetSong(s.Id).PlayCountTotal);
        Assert.Null(env.GetSong(songs[1].Id).LastScheduledAt);
    }

    [Fact]
    public void Rule_override_keeps_separation_defaults()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240);
        env.Song(a, env.Artist("a1")); env.Song(a, env.Artist("a2"));
        var over = new JsonArray(TestEnv.Rule("bpm_change", 3, maxPct: 10));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) }, rules: over, categoryRules: new JsonObject { [a.Id] = over.DeepClone() });
        var rl = RuleLists.Build(null, over, new JsonObject { [a.Id] = over.DeepClone() }, a.Id);
        Assert.Superset(new HashSet<string> { "title_sep", "artist_sep", "daypart" }, rl.Select(r => r.Type).ToHashSet());
        var (log, _) = env.Gen(clk);
        Assert.True(TestEnv.GapsOk(env.MusicEntries(log!.Id), 240, e => e.SongId!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Clock_save_keeps_position_ids_and_fill_works(bool dropIds)
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 1800) });
        var idsBefore = clk.Positions.Select(p => p.Id).ToHashSet();
        var (log, _) = env.Gen(clk);
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        sched.UnscheduleMusic(env.T, log!.Id);
        var svc = new ClockService(env.Db);
        var payload = svc.GetClock(env.T, clk.Id)!.Positions.Select(p => new ClockPosition
        {
            Id = dropIds ? "" : p.Id, OrderIndex = p.OrderIndex, PositionType = p.PositionType, CategoryId = p.CategoryId, OffsetSeconds = p.OffsetSeconds,
        }).ToList();
        payload.Insert(0, new ClockPosition { Id = "", OrderIndex = 0, PositionType = "note", Notes = "hi" });
        for (int i = 0; i < payload.Count; i++) payload[i].OrderIndex = i;
        svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { Positions = payload });
        var after = svc.GetClock(env.T, clk.Id)!.Positions.Select(p => p.Id).ToHashSet();
        Assert.True(idsBefore.IsSubsetOf(after));
        Assert.Equal(3, after.Count);
        Assert.Equal(48, Engine.FillMusicSlots(env.Db, env.T, env.GetLog(log.Id)));
    }

    [Fact]
    public void Fill_and_unschedule_work_after_position_deleted()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        new ClockService(env.Db).UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { Positions = new() });
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        Assert.Equal(24, sched.UnscheduleMusic(env.T, log!.Id));
        Assert.Equal(24, Engine.FillMusicSlots(env.Db, env.T, env.GetLog(log.Id)));
    }

    [Fact]
    public void Clock_offset_validated()
    {
        using var env = new TestEnv();
        var clk = env.Clock(Array.Empty<(string, Category?, int)>());
        var svc = new ClockService(env.Db);
        Assert.Throws<DomainException>(() => svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { Positions = new() { new ClockPosition { OffsetSeconds = 3600 } } }));
        Assert.Throws<DomainException>(() => svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { Positions = new() { new ClockPosition { OffsetSeconds = -1 } } }));
    }

    [Fact]
    public void Unschedule_range_music_only_and_station_scoped()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60); var spots = env.Cat("SPT", type: "non_music");
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"a{i}"));
        for (int i = 0; i < 3; i++) env.Song(spots, env.Artist($"sp{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("spot", spots, 600), ("music", a, 1800) });
        var (log1, _) = env.Gen(clk);
        var s2 = env.OtherStation("S2", "S2");
        var clk2 = env.Clock(new[] { ("music", (Category?)a, 0), ("spot", spots, 600), ("music", a, 1800) }, station: s2);
        var (log2, _) = env.Gen(clk2, station: s2);
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        var s3 = env.OtherStation("S3", "S3");
        Assert.Equal(0, sched.UnscheduleRange(s3, new DateTime(2026, 12, 14), new DateTime(2026, 12, 14, 23, 59, 59)).Cleared);
        var r = sched.UnscheduleRange(env.T, new DateTime(2026, 12, 14, 10, 15, 0), new DateTime(2026, 12, 14, 12, 0, 0));
        var e1 = env.Entries(log1!.Id);
        var cleared = e1.Where(e => e.ClockPositionType == "music" && e.SongId is null).Select(e => e.ScheduledTime!.Value.ToString("HH:mm")).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "10:30", "11:00", "11:30", "12:00" }, cleared);
        Assert.Equal(4, r.Cleared);
        Assert.All(e1.Where(e => e.ClockPositionType == "spot"), e => Assert.NotNull(e.SongId));
        Assert.All(env.Entries(log2!.Id), e => Assert.NotNull(e.SongId));
    }

    [Fact]
    public void Unschedule_whole_day_removes_the_log_and_its_history()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60); var spots = env.Cat("SPT", type: "non_music");
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"a{i}"));
        for (int i = 0; i < 3; i++) env.Song(spots, env.Artist($"sp{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("spot", spots, 600), ("music", a, 1800) });
        var (log, _) = env.Gen(clk);
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        var played = env.Entries(log!.Id).Where(e => e.SongId is not null).Select(e => e.SongId!).Distinct().ToList();
        Assert.NotEmpty(played);

        // a partial range still leaves the log (spots and all) in place
        sched.UnscheduleRange(env.T, new DateTime(2026, 12, 14, 10, 15, 0), new DateTime(2026, 12, 14, 12, 0, 0), null, wholeDay: true);
        Assert.NotEmpty(env.Entries(log.Id));

        // the whole day: the log, its spots and notes, and every song's history are gone
        sched.UnscheduleRange(env.T, new DateTime(2026, 12, 14, 0, 0, 0), new DateTime(2026, 12, 14, 23, 59, 59), null, wholeDay: true);
        Assert.Empty(env.Entries(log.Id));
        Assert.Empty(sched.ListLogs(env.T));
        using var c = env.Db.Open();
        foreach (var id in played)
        {
            var song = Db.Query<Song>(c, "SELECT * FROM songs WHERE id = @i", new { i = id }).Single();
            Assert.Equal(0, song.PlayCountTotal);
            Assert.Null(song.LastScheduledAt);
        }

        // regenerating after the clock changed builds the day from the NEW clock; the old log's positions are gone
        var changed = env.Clock(new[] { ("music", (Category?)a, 0), ("spot", spots, 300), ("music", a, 900), ("spot", spots, 1200), ("music", a, 2400) });
        var (log2, info) = env.Gen(changed);
        Assert.Equal("created", info.Status);
        Assert.Equal(24 * 5, env.Entries(log2!.Id).Count);
    }

    [Fact]
    public void Reorder_keeps_times()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"a{i}"), setup: s => s.DurationMs = 600000);
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 1800) });
        var (log, _) = env.Gen(clk);
        var entries = env.Entries(log!.Id);
        var before = entries.ToDictionary(e => e.Id, e => (e.Hour, e.ScheduledTime));
        var ids = entries.Select(e => e.Id).ToList();
        (ids[0], ids[1]) = (ids[1], ids[0]);
        new ScheduleService(env.Db, new SettingsService(env.Db)).Reorder(env.T, log.Id, ids);
        foreach (var e in env.Entries(log.Id)) Assert.Equal(before[e.Id], (e.Hour, e.ScheduledTime));
        Assert.Equal(0, env.Entries(log.Id).First(e => e.Id == ids[0]).Position);
    }

    [Fact]
    public void Partial_day_then_complete()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 8; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 3570) });
        var d0 = Day.ToDateTime(TimeOnly.MinValue);
        var (log, info) = env.Gen(clk, start: d0, end: d0.AddHours(12));
        Assert.Equal("created", info.Status);
        var (log2, info2) = env.Gen(clk, start: d0.AddHours(12), end: d0.AddHours(23).AddMinutes(59).AddMinutes(1));
        Assert.Equal("extended", info2.Status);
        Assert.Equal(log!.Id, log2!.Id);
        var entries = env.Entries(log.Id);
        Assert.Equal(48, entries.Count);
        Assert.Equal(Enumerable.Range(0, 48), entries.Select(e => e.Position));
        var times = entries.Select(e => e.ScheduledTime!.Value).ToList();
        Assert.Equal(times.OrderBy(x => x), times);
        Assert.Equal(new DateTime(2026, 12, 14, 23, 59, 30), times[^1]);
        var (_, info3) = env.Gen(clk);
        Assert.Equal("skipped", info3.Status);
    }

    [Fact]
    public void Regenerate_over_orphaned_log_adds_nothing()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 8; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 1800) });
        var (log, _) = env.Gen(clk);
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE schedule_entries SET clock_position_id = 'gone-' || id WHERE log_id = @l", new { l = log!.Id });
        var (_, info) = env.Gen(clk);
        Assert.Equal("skipped", info.Status);
        Assert.Equal(48, env.Entries(log.Id).Count);
    }

    [Fact]
    public void Concurrent_generate_single_log()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 10; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var errors = new List<Exception>();
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            try { Engine.GenerateDay(env.Db, env.T, Day, clk.Id); }
            catch (Exception e) { lock (errors) errors.Add(e); }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Empty(errors);
        using var conn = env.Db.Open();
        Assert.Equal(1, Db.ScalarLong(conn, "SELECT COUNT(*) FROM schedule_logs WHERE station_id = @s", new { s = env.T.StationId }));
    }

    [Fact]
    public void Candidates_match_engine_rules()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240);
        var s1 = env.Song(a, env.Artist("a1"));
        for (int i = 0; i < 5; i++) env.Song(a, env.Artist($"o{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        var entries = env.MusicEntries(log!.Id);
        var later = entries.First(e => e.SongId == s1.Id && e.Hour > 0);
        var target = entries.First(e => e.Hour == later.Hour - 1);
        var res = new ScheduleService(env.Db, new SettingsService(env.Db)).Candidates(env.T, log.Id, target.Id);
        var row = res.First(r => r.Song.Id == s1.Id);
        Assert.Contains(row.Violations, v => v.RuleName == "title_separation");
        Assert.False(row.PassesHard);
    }

    [Fact]
    public void Replace_entry_validation()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60); var b = env.Cat("BBB", 0, 60); var spots = env.Cat("SPT", type: "non_music");
        for (int i = 0; i < 4; i++) env.Song(a, env.Artist($"a{i}"));
        env.Song(spots, env.Artist("sp"));
        var inactive = env.Song(a, env.Artist("x"), setup: s => s.IsActive = false);
        var held = env.Song(a, env.Artist("h"), setup: s => s.IsHoldback = true);
        var other = env.Song(b, env.Artist("b"));
        var ok = env.Song(a, env.Artist("ok"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("spot", spots, 600) });
        var (log, _) = env.Gen(clk);
        var m = env.MusicEntries(log!.Id).First();
        var spotE = env.Entries(log.Id).First(e => e.ClockPositionType == "spot");
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        Assert.Throws<DomainException>(() => sched.ReplaceEntry(env.T, log.Id, m.Id, inactive.Id));
        Assert.Throws<DomainException>(() => sched.ReplaceEntry(env.T, log.Id, m.Id, held.Id));
        Assert.Throws<DomainException>(() => sched.ReplaceEntry(env.T, log.Id, spotE.Id, ok.Id));
        Assert.Throws<NotFoundException>(() => sched.ReplaceEntry(env.T, log.Id, m.Id, "nope"));
        sched.ReplaceEntry(env.T, log.Id, m.Id, other.Id);
        Assert.Equal(other.Id, env.Entries(log.Id).First(e => e.Id == m.Id).SongId);
        sched.ReplaceEntry(env.T, log.Id, m.Id, ok.Id);
        using var conn = env.Db.Open();
        var n = Db.ScalarLong(conn, "SELECT COUNT(*) FROM schedule_entries WHERE song_id = @s", new { s = ok.Id });
        Assert.Equal(n, env.GetSong(ok.Id).PlayCountTotal);
        Assert.True(env.GetSong(ok.Id).LastScheduledAt >= m.ScheduledTime);
    }

    [Fact]
    public void Inactive_category_skipped()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60); var dead = env.Cat("DED", 0, 60, active: false);
        var deadIds = Enumerable.Range(0, 4).Select(i => env.Song(dead, env.Artist($"d{i}")).Id).ToHashSet();
        for (int i = 0; i < 4; i++) env.Song(a, env.Artist($"a{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)dead, 0), ("music", a, 1800) });
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE clock_positions SET alternate_category_ids = @alt WHERE id = @id", new { alt = $"[\"{dead.Id}\"]", id = clk.Positions[1].Id });
        var (log, _) = env.Gen(clk);
        Assert.DoesNotContain(env.MusicEntries(log!.Id), e => e.SongId is not null && deadIds.Contains(e.SongId));
    }

    [Fact]
    public void Performance_3000_songs_one_day()
    {
        using var env = new TestEnv();
        var cats = Enumerable.Range(0, 3).Select(i => env.Cat($"C{i}", i == 0 ? 1 : 0, 180)).ToList();
        using (var c = env.Db.Open())
        using (var tx = c.BeginTransaction())
        {
            var arts = Enumerable.Range(0, 800).Select(i => new Artist { GroupId = env.T.GroupId, Name = $"artist{i}" }).ToList();
            foreach (var a in arts) Db.Insert(c, a, tx);
            for (int i = 0; i < 3000; i++)
                Db.Insert(c, new Song
                {
                    GroupId = env.T.GroupId, Title = $"t{i}", ArtistId = arts[i % 800].Id, CategoryId = cats[i % 3].Id, Bpm = 90 + i % 60,
                    Gender = i % 2 == 0 ? "male" : "female", Keywords = new() { $"k{i % 50}" }, LastScheduledAt = new DateTime(2026, 12, 1).AddMinutes(i),
                }, tx);
            tx.Commit();
        }
        env.Rules(TestEnv.Rule("run_limit", 1, attr: "gender", max: 2), TestEnv.Rule("bpm_change", 2, maxPct: 20), TestEnv.Rule("keyword_sep", 3, minutes: 60));
        var clk = env.Clock(Enumerable.Range(0, 12).Select(i => ("music", (Category?)cats[i % 3], i * 300)));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (log, _) = env.Gen(clk);
        sw.Stop();
        Assert.Equal(288, env.MusicEntries(log!.Id).Count(e => e.SongId is not null));
        Assert.True(sw.Elapsed.TotalSeconds < 20, $"one day took {sw.Elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public void Regenerate_with_unfillable_slots_is_skipped()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240);
        env.Song(a, env.Artist("a1")); env.Song(a, env.Artist("a2"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        Assert.Contains(env.MusicEntries(log!.Id), e => e.SongId is null);
        var (_, info) = env.Gen(clk);
        Assert.Equal("skipped", info.Status);
    }

    [Fact]
    public void Song_schedule_grid_uses_local_now()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var s = env.Song(a, env.Artist("a"));
        var soon = DateTime.Now.AddMinutes(30);
        using (var c = env.Db.Open())
        {
            var log = new ScheduleLog { StationId = env.T.StationId, StationName = env.T.StationName, ScheduleDate = DateOnly.FromDateTime(DateTime.Today) };
            Db.Insert(c, log);
            Db.Insert(c, new ScheduleEntry { LogId = log.Id, Position = 0, Hour = soon.Hour, ScheduledTime = soon, SongId = s.Id, ClockPositionType = "music" });
        }
        var (past, future) = new ScheduleService(env.Db, new SettingsService(env.Db)).SongScheduleGrid(env.T, s.Id);
        Assert.Single(future);
        Assert.Empty(past);
    }

    [Fact]
    public void Clock_save_new_position_does_not_inherit_deleted_id()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 600), ("music", a, 1200) });
        var svc = new ClockService(env.Db);
        var rows = svc.GetClock(env.T, clk.Id)!.Positions.OrderBy(p => p.OrderIndex).ToList();
        var deletedId = rows[1].Id;
        var payload = rows.Where(p => p.Id != deletedId).Select(p => new ClockPosition { Id = p.Id, OrderIndex = p.OrderIndex, PositionType = p.PositionType, CategoryId = p.CategoryId, OffsetSeconds = p.OffsetSeconds }).ToList();
        payload.Add(new ClockPosition { Id = "", PositionType = "music", CategoryId = a.Id, OffsetSeconds = 1800 });
        for (int i = 0; i < payload.Count; i++) payload[i].OrderIndex = i;
        svc.UpdateClock(env.T, clk.Id, new ClockService.ClockUpdate { Positions = payload });
        var ids = svc.GetClock(env.T, clk.Id)!.Positions.Select(p => p.Id).ToHashSet();
        Assert.DoesNotContain(deletedId, ids);
        Assert.Equal(3, ids.Count);
    }

    [Fact]
    public void Non_music_positions_rotate_without_back_to_back_repeat()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60); var liners = env.Cat("LIN", type: "non_music");
        for (int i = 0; i < 4; i++) env.Song(a, env.Artist($"a{i}"));
        var l1 = env.Song(liners, env.Artist("l1")); var l2 = env.Song(liners, env.Artist("l2"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("liner", liners, 300), ("liner", liners, 1500) });
        var (log, _) = env.Gen(clk);
        var linerEntries = env.Entries(log!.Id).Where(e => e.ClockPositionType == "liner").OrderBy(e => e.Position).ToList();
        Assert.Equal(48, linerEntries.Count);
        Assert.All(linerEntries, e => Assert.Contains(e.SongId, new[] { l1.Id, l2.Id }));
        for (int i = 1; i < linerEntries.Count; i++) Assert.NotEqual(linerEntries[i - 1].SongId, linerEntries[i].SongId);
    }

    [Fact]
    public void Fresh_database_has_group_and_station_and_settings_and_roundtrips_dates()
    {
        using var env = new TestEnv();
        var s = new SettingsService(env.Db).Get();
        Assert.Equal(AppSettings.SingletonId, s.Id);
        var a = env.Cat("AAA"); var art = env.Artist("x");
        var song = env.Song(a, art, setup: x => x.LastScheduledAt = new DateTime(2026, 12, 14, 13, 45, 12, 345));
        using var c = env.Db.Open();
        var raw = Db.Scalar(c, "SELECT last_scheduled_at FROM songs WHERE id = @id", new { id = song.Id })!.ToString();
        Assert.Equal("2026-12-14 13:45:12.345000", raw);
        Assert.Equal(new DateTime(2026, 12, 14, 13, 45, 12, 345), env.GetSong(song.Id).LastScheduledAt);
        Assert.Equal("[]", Db.Scalar(c, "SELECT keywords FROM songs WHERE id = @id", new { id = song.Id })!.ToString());
    }
}
