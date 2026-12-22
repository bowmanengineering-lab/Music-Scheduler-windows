using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>Unschedule is not delete: it is meant to forget the schedule ever happened. After it the station must behave exactly as if
/// those days had never been generated: nothing left in the song counters, the logs, or anything the engine reads.</summary>
public class UnscheduleTraceTests
{
    private static ScheduleService Svc(TestEnv env) => new(env.Db, new SettingsService(env.Db));

    /// <summary>Every song's counters must equal what the schedule rows that still exist say.</summary>
    private static void AssertHistoryMatchesEntries(TestEnv env)
    {
        using var c = env.Db.Open();
        var songs = Db.Query<Song>(c, "SELECT * FROM songs");
        var entries = Db.Query<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE song_id IS NOT NULL");
        foreach (var s in songs)
        {
            var mine = entries.Where(e => e.SongId == s.Id).ToList();
            Assert.True(s.PlayCountTotal == mine.Count, $"{s.Title}: play_count_total {s.PlayCountTotal} but {mine.Count} schedule rows remain");
            var max = mine.Where(e => e.ScheduledTime is not null).Select(e => e.ScheduledTime!.Value).DefaultIfEmpty().Max();
            Assert.True(mine.Count == 0 ? s.LastScheduledAt is null : s.LastScheduledAt == max, $"{s.Title}: last_scheduled_at {s.LastScheduledAt} but the latest remaining row is {(mine.Count == 0 ? "none" : max.ToString())}");
        }
    }

    private static List<(DateOnly Day, int Position, string? Cat, string? Song, string? Time)> Snapshot(TestEnv env, IEnumerable<DateOnly> days)
    {
        var all = new List<(DateOnly, int, string?, string?, string?)>();
        using var c = env.Db.Open();
        foreach (var d in days)
        {
            var log = Db.Query<ScheduleLog>(c, "SELECT * FROM schedule_logs WHERE station_id = @s AND schedule_date = @d", new { s = env.T.StationId, d = Db.FormatDate(d) }).SingleOrDefault();
            if (log is null) continue;
            foreach (var e in Db.Query<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id = @l ORDER BY position", new { l = log.Id }))
                all.Add((d, e.Position, e.CategoryId, e.SongId, e.ScheduledTime?.ToString("O")));
        }
        return all;
    }

    private static Clock BuildStation(TestEnv env)
    {
        var anchors = env.Cat("ANC", 1, 240);
        var regular = env.Cat("REG", 0, 180);
        var liners = env.Cat("LIN", 0, 60, type: "non_music");
        for (int i = 0; i < 8; i++) env.Song(anchors, env.Artist($"anchor{i}"));
        var artists = Enumerable.Range(0, 16).Select(i => env.Artist($"reg{i}")).ToList();
        for (int i = 0; i < 40; i++) env.Song(regular, artists[i % artists.Count], setup: s => s.Keywords = new List<string> { "k" + (s.Title.GetHashCode() & 3) });
        for (int i = 0; i < 3; i++) env.Song(liners, env.Artist($"voice{i}"));
        return env.Clock(new[] { ("music", (Category?)anchors, 0), ("music", regular, 600), ("liner", liners, 900), ("music", regular, 1200), ("music", regular, 2400) });
    }

    [Fact]
    public void Unscheduling_from_a_day_leaves_no_trace_so_regenerating_gives_the_identical_schedule()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env);
        var svc = Svc(env);
        var d = TestEnv.Day;
        // two earlier days stay; three days are scheduled and then taken back
        env.Gen(clk, d.AddDays(-2)); env.Gen(clk, d.AddDays(-1));
        var kept = Snapshot(env, new[] { d.AddDays(-2), d.AddDays(-1) });
        var run = Enumerable.Range(0, 3).Select(i => d.AddDays(i)).ToList();
        foreach (var day in run) env.Gen(clk, day);
        var first = Snapshot(env, run);
        Assert.Contains(first, x => x.Song is not null);

        var done = svc.UnscheduleFrom(env.T, d);
        Assert.Equal(3, done.Count);
        Assert.Empty(Snapshot(env, run));                                   // the logs themselves are gone, not left as empty shells
        Assert.Equal(kept, Snapshot(env, new[] { d.AddDays(-2), d.AddDays(-1) }));
        AssertHistoryMatchesEntries(env);                                   // every counter is back to what the kept days say

        foreach (var day in run) env.Gen(clk, day);
        var second = Snapshot(env, run);
        Assert.Equal(first.Select(x => (x.Day, x.Position, x.Cat, x.Song, x.Time)), second.Select(x => (x.Day, x.Position, x.Cat, x.Song, x.Time)));
        AssertHistoryMatchesEntries(env);
    }

    [Fact]
    public void Unscheduling_everything_returns_every_song_to_never_played()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env);
        var svc = Svc(env);
        foreach (var day in Enumerable.Range(0, 3).Select(i => TestEnv.Day.AddDays(i))) env.Gen(clk, day);
        using (var c = env.Db.Open()) Assert.True(Db.Query<Song>(c, "SELECT * FROM songs WHERE play_count_total > 0").Count > 0);
        svc.UnscheduleFrom(env.T, TestEnv.Day);
        using var c2 = env.Db.Open();
        Assert.Empty(Db.Query<Song>(c2, "SELECT * FROM songs WHERE play_count_total <> 0 OR last_scheduled_at IS NOT NULL"));
        Assert.Equal(0, Db.ScalarLong(c2, "SELECT COUNT(*) FROM schedule_logs"));
        Assert.Equal(0, Db.ScalarLong(c2, "SELECT COUNT(*) FROM schedule_entries"));
    }

    [Fact]
    public void Partial_unschedules_recount_only_the_plays_that_remain()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env);
        var svc = Svc(env);
        var d = TestEnv.Day;
        var log0 = env.Gen(clk, d.AddDays(-1)).Log!;
        var log1 = env.Gen(clk, d).Log!;
        // the second half of the day, music only
        svc.UnscheduleMusic(env.T, log1.Id, d.ToDateTime(new TimeOnly(12, 0)), d.ToDateTime(new TimeOnly(23, 59)));
        AssertHistoryMatchesEntries(env);
        // one category over a range of days: the logs stay, the other categories keep their songs
        var anc = env.MusicEntries(log0.Id).First(e => e.SongId is not null).CategoryId!;
        svc.UnscheduleRange(env.T, d.AddDays(-1).ToDateTime(TimeOnly.MinValue), d.ToDateTime(new TimeOnly(23, 59, 59)), new[] { anc });
        AssertHistoryMatchesEntries(env);
        // a single song
        var one = env.MusicEntries(log1.Id).First(e => e.SongId is not null);
        svc.UnscheduleEntry(env.T, log1.Id, one.Id);
        AssertHistoryMatchesEntries(env);
        // and the rest of the day
        svc.UnscheduleFrom(env.T, d);
        AssertHistoryMatchesEntries(env);
    }

    [Fact]
    public void Best_fit_never_places_a_song_that_breaks_a_hard_rule_and_never_touches_the_first_pass()
    {
        using var env = new TestEnv();
        var anchors = env.Cat("ANC", 1, 240);
        var regular = env.Cat("REG", 0, 60);
        var one = env.Artist("only");
        for (int i = 0; i < 3; i++) env.Song(anchors, env.Artist($"anc{i}"));      // 24 hourly slots, 3 songs, 240 min rest: most slots must stay empty
        for (int i = 0; i < 3; i++) env.Song(regular, one, "reg " + i);            // one artist, five same-time slots: separation forbids almost all
        var clk = env.Clock(new[] { ("music", (Category?)anchors, 0), ("music", regular, 0), ("music", regular, 0), ("music", regular, 0), ("music", regular, 0) });
        var log = env.Gen(clk).Log!;
        var svc = Svc(env);
        int emptyBefore = env.MusicEntries(log.Id).Count(e => e.SongId is null);
        Assert.True(emptyBefore > 0);
        var (filled, broken) = svc.FillBestFit(env.T, log.Id);
        Assert.Equal(0, broken);
        var rep = svc.AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION") + rep.Count("BEST-FIT-BREAKS"));
        Assert.Equal(emptyBefore - filled, env.MusicEntries(log.Id).Count(e => e.SongId is null));
        Assert.All(env.MusicEntries(log.Id).Where(e => e.CategoryId == anchors.Id && e.SongId is null), e => Assert.Null(e.SongId));   // first pass slots stay as the engine left them
        AssertHistoryMatchesEntries(env);
    }

    [Fact]
    public void Best_fit_builds_one_context_so_many_empty_slots_cost_one_library_load()
    {
        using var env = new TestEnv();
        var cat = env.Cat("REG", 0, 60);
        for (int i = 0; i < 60; i++) env.Song(cat, env.Artist("a" + i), "s" + i);
        var clk = env.Clock(Enumerable.Range(0, 12).Select(i => ("music", (Category?)cat, i * 240)).ToArray());
        var log = env.Gen(clk).Log!;
        var svc = Svc(env);
        // empty every slot, then time the best-fit pass: it must be a single pass over the log, not one rebuild per slot
        svc.UnscheduleMusic(env.T, log.Id);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (filled, _) = svc.FillBestFit(env.T, log.Id);
        sw.Stop();
        Assert.True(filled > 100, $"filled {filled}");
        Assert.True(sw.Elapsed.TotalSeconds < 10, $"best fit took {sw.Elapsed.TotalSeconds:F1}s for {filled} slots");
        AssertHistoryMatchesEntries(env);
    }

    [Fact]
    public void A_hard_key_mix_leaves_the_slot_empty_instead_of_breaking()
    {
        using var env = new TestEnv();
        var a = env.Cat("KEY", 0, 60);
        env.Song(a, env.Artist("c1"), "c song", s => s.Key = "C");
        var far = env.Song(a, env.Artist("f1"), "far song", s => s.Key = "F#");   // a tritone from C: not even an overtone match
        var hard = new JsonArray(new JsonObject { ["id"] = "km", ["type"] = "key_mix", ["label"] = "Key Mixing", ["enabled"] = true, ["is_hard"] = true, ["priority"] = 3 });
        var clk = env.Clock(new[] { ("music", (Category?)a, 0), ("music", a, 600) }, rules: hard);
        var log = env.Gen(clk).Log!;
        var es = env.Entries(log.Id).Where(e => e.ClockPositionType == "music").OrderBy(e => e.ScheduledTime).ThenBy(e => e.Position).ToList();
        for (int i = 1; i < es.Count; i++)
            if (es[i - 1].SongId is not null && es[i].SongId is not null)
                Assert.True((es[i - 1].SongId == far.Id) == (es[i].SongId == far.Id), "a C song and an F# song were placed next to each other");
        Assert.Contains(es, e => e.SongId is null);
    }

    [Fact]
    public void The_first_pass_is_the_lowest_order_among_categories_that_have_songs()
    {
        using var env = new TestEnv();
        var emp = env.Cat("EMP", 1, 60);                // pass 1 but no songs at all
        var real = env.Cat("REA", 2, 60);
        env.Song(real, env.Artist("only"));
        env.Clock(new[] { ("music", (Category?)emp, 0), ("music", real, 0) });
        using var c = env.Db.Open();
        var log = new ScheduleLog { StationId = env.T.StationId, StationName = "S", ScheduleDate = TestEnv.Day };
        var ctx = Scheduler.Engine.BuildLogContext(c, env.T, log);
        Assert.Equal(2, ctx.FirstPassOrder);
    }

    [Fact]
    public void The_audit_judges_each_slot_as_the_scheduler_saw_it_and_flags_capacity_only_where_enforced()
    {
        using var env = new TestEnv();
        var one = env.Cat("ONE", 1, 60);
        var two = env.Cat("TWO", 2, 60);
        var shared = env.Artist("shared");
        env.Song(one, shared, "first-pass song");
        for (int i = 0; i < 3; i++) env.Song(two, shared, "later-" + i);       // same artist as the first-pass song: the later pass must relax
        var soft = new JsonArray(new JsonObject { ["id"] = "artist_sep", ["type"] = "artist_sep", ["label"] = "Artist Separation", ["enabled"] = true, ["is_hard"] = false, ["priority"] = 1, ["minutes"] = 600 });
        var clk = env.Clock(new[] { ("music", (Category?)one, 0), ("music", two, 600) }, rules: soft);
        var log = env.Gen(clk).Log!;
        var rep = Svc(env).AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
        Assert.All(rep.Slots.Where(s => s.Category == "ONE"), s => Assert.Contains(s.Status, new[] { "OK", "UNSCHEDULED" }));
        Assert.Contains(rep.Slots, s => s.Category == "TWO" && s.Status == "RELAXED");
        Assert.DoesNotContain(rep.Capacity, c => c.Category == "TWO" && c.Short);
        Assert.Equal(0, Scheduler.Audit.Summarize(rep).Hard);
    }

    [Fact]
    public void Diagnosing_hundreds_of_empty_slots_is_one_pass_and_stays_fast()
    {
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60);
        for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var anchors = env.Cat("ANC", 2, 240);   // a later pass: its hard separation leaves slots empty (the first pass has no rules)
        for (int i = 0; i < 3; i++) env.Song(anchors, env.Artist($"anc{i}"));      // 3 songs for 192 slots: nearly all stay empty
        var clk = env.Clock(Enumerable.Range(0, 8).Select(_ => ("music", (Category?)anchors, 0)).Append(("music", (Category?)zero, 3000)).ToArray());
        var log = env.Gen(clk).Log!;
        var svc = Svc(env);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var empty = svc.Unscheduled(env.T, log.Id);
        sw.Stop();
        Assert.True(empty.Count > 150, $"empty {empty.Count}");
        Assert.True(sw.Elapsed.TotalSeconds < 10, $"diagnosing {empty.Count} empty slots took {sw.Elapsed.TotalSeconds:F1}s");
        var rep = svc.AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
    }

    private static JsonArray HardKeyMix() => new(new JsonObject { ["id"] = "km", ["type"] = "key_mix", ["label"] = "Key Mixing", ["enabled"] = true, ["is_hard"] = true, ["priority"] = 3 });

    [Fact]
    public void The_audit_reports_a_backward_only_break_that_a_later_pass_made()
    {
        // an F# song ends up in front of an already placed pass-1 C song (a hand edit, an old log): the key rule only looks backward, so the pass-limited view misses it
        using var env = new TestEnv();
        var zero = env.Cat("ZER", 1, 60); for (int i = 0; i < 20; i++) env.Song(zero, env.Artist($"z{i}"));
        var one = env.Cat("ONE", 2, 60); var two = env.Cat("TWO", 3, 60);
        for (int i = 0; i < 30; i++) env.Song(one, env.Artist($"c{i}"), setup: s => s.Key = "C");
        for (int i = 0; i < 30; i++) env.Song(two, env.Artist($"f{i}"), setup: s => s.Key = "F#");
        var log = env.Gen(env.Clock(new[] { ("music", (Category?)zero, 3000), ("music", (Category?)two, 0), ("music", one, 600) }, rules: HardKeyMix())).Log!;
        using (var c0 = env.Db.Open())
        {
            var victim = env.MusicEntries(log.Id).First(e => e.CategoryId == two.Id);
            victim.SongId = Db.QueryOne<Song>(c0, "SELECT * FROM songs WHERE category_id = @k LIMIT 1", new { k = two.Id })!.Id;
            Db.Update(c0, victim);
        }
        var rep = Svc(env).AuditLog(env.T, log.Id);
        var broken = rep.Slots.Where(x => x.Violations.Any(v => v.RuleName == "key_mix" && v.IsHard)).ToList();
        Assert.NotEmpty(broken);
        Assert.All(broken, x => Assert.Equal("HARD-VIOLATION", x.Status));
        Assert.Equal("error", Scheduler.Audit.Summarize(rep).Level);
    }

    [Fact]
    public void Best_fit_checks_the_song_after_the_gap_before_filling_it()
    {
        using var env = new TestEnv();
        var one = env.Cat("ONE", 1, 60); var reg = env.Cat("REG", 0, 60);
        for (int i = 0; i < 30; i++) env.Song(one, env.Artist($"c{i}"), setup: s => s.Key = "C");
        for (int i = 0; i < 3; i++) env.Song(reg, env.Artist($"fs{i}"), "fsharp " + i, s => s.Key = "F#");   // first in the pool, a tritone from the C song after the gap
        for (int i = 0; i < 30; i++) env.Song(reg, env.Artist($"g{i}"), "g " + i, s => s.Key = "G");
        var log = env.Gen(env.Clock(new[] { ("music", (Category?)reg, 0), ("music", one, 600) }, rules: HardKeyMix())).Log!;
        var svc = Svc(env);
        svc.UnscheduleMusic(env.T, log.Id, null, null, new[] { reg.Id });          // every REG slot is now a gap in front of a placed C song
        Assert.Equal(0, svc.AuditLog(env.T, log.Id).Count("HARD-VIOLATION"));
        var (filled, _) = svc.FillBestFit(env.T, log.Id);
        Assert.True(filled > 0);
        var rep = svc.AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION"));
        Assert.Empty(rep.Disagreements);
    }

    [Fact]
    public void Unscheduling_with_a_category_list_keeps_the_logs_and_the_other_categories()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env);
        var svc = Svc(env);
        var d = TestEnv.Day;
        env.Gen(clk, d); env.Gen(clk, d.AddDays(1));
        using var c = env.Db.Open();
        var anc = Db.Query<Category>(c, "SELECT * FROM categories WHERE short_code = 'ANC'").Single();
        var reg = Db.Query<Category>(c, "SELECT * FROM categories WHERE short_code = 'REG'").Single();
        int Count(Category cat) => Db.Query<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE song_id IS NOT NULL AND category_id = @k", new { k = cat.Id }).Count;
        int regBefore = Count(reg);
        Assert.True(Count(anc) > 0 && regBefore > 0);
        var done = svc.UnscheduleFrom(env.T, d, new[] { anc.Id }, wholeDay: true);        // wholeDay does not override the category list
        Assert.Equal(2, done.Count);
        Assert.Equal(2, Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_logs"));
        Assert.Equal(0, Count(anc));
        Assert.Equal(regBefore, Count(reg));
        AssertHistoryMatchesEntries(env);
    }

    private static Scheduler.Engine.Context CtxFor(TestEnv env, out SqliteConnection conn)
    {
        conn = env.Db.Open();
        return Scheduler.Engine.BuildLogContext(conn, env.T, new ScheduleLog { StationId = env.T.StationId, StationName = "S", ScheduleDate = TestEnv.Day });
    }

    [Fact]
    public void The_first_pass_only_counts_categories_the_clocks_use()
    {
        using var env = new TestEnv();
        var unused = env.Cat("UNU", 1, 60); var used = env.Cat("USE", 2, 60);
        env.Song(unused, env.Artist("u")); env.Song(used, env.Artist("v"));
        env.Clock(new[] { ("music", (Category?)used, 0) });
        var ctx = CtxFor(env, out var conn); using var _c = conn;
        Assert.Equal(2, ctx.FirstPassOrder);                         // pass 1 has songs but no clock uses it
    }

    [Fact]
    public void The_first_pass_counts_a_category_whose_pool_comes_only_from_alternates()
    {
        using var env = new TestEnv();
        var front = env.Cat("FRT", 1, 60); var back = env.Cat("BCK", 0, 60);
        env.Song(back, env.Artist("b"));
        var clk = env.Clock(new[] { ("music", (Category?)front, 0) });
        using (var c = env.Db.Open())
        {
            var pos = Db.Query<ClockPosition>(c, "SELECT * FROM clock_positions WHERE clock_id = @k", new { k = clk.Id }).Single();
            pos.AlternateCategoryIds = new List<string> { back.Id };
            Db.Update(c, pos);
        }
        var ctx = CtxFor(env, out var conn); using var _c2 = conn;
        Assert.Equal(1, ctx.FirstPassOrder);
    }

    [Fact]
    public void Without_any_pass_order_nothing_is_hardened()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        env.Song(a, env.Artist("x"));
        env.Clock(new[] { ("music", (Category?)a, 0) });
        var ctx = CtxFor(env, out var conn); using var _c3 = conn;
        Assert.Null(ctx.FirstPassOrder);
    }

    [Fact]
    public void Capacity_flags_a_shortfall_from_a_hard_max_plays_even_with_a_soft_title_rule()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 60);
        for (int i = 0; i < 3; i++) env.Song(a, env.Artist($"mp{i}"), setup: s => s.MaxPlaysPerDay = 1);
        var soft = new JsonArray(new JsonObject { ["id"] = "title_sep", ["type"] = "title_sep", ["label"] = "Title Separation", ["enabled"] = true, ["is_hard"] = false, ["priority"] = 1, ["minutes"] = 60 });
        var log = env.Gen(env.Clock(new[] { ("music", (Category?)a, 0) }, rules: soft)).Log!;
        var cap = Svc(env).AuditLog(env.T, log.Id).Capacity.Single(x => x.Category == "AAA");
        Assert.True(cap.Capacity < cap.Slots);
        Assert.True(cap.Short);
    }

    // ── Unscheduling a day unschedules every later day; logs without music are not listed ─────────────────────────────

    private static (List<DateOnly> Days, List<ScheduleLog> Logs) GenDays(TestEnv env, Clock clk, int n, Tenant? station = null)
    {
        var days = Enumerable.Range(0, n).Select(i => TestEnv.Day.AddDays(i)).ToList();
        return (days, days.Select(d => env.Gen(clk, d, station).Log!).ToList());
    }

    private static DateTime Start(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);
    private static DateTime EndOf(DateOnly d) => d.ToDateTime(new TimeOnly(23, 59, 59));

    private static int SongsIn(TestEnv env, string logId, string? categoryId = null)
    {
        using var c = env.Db.Open();
        return (int)(categoryId is null
            ? Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries WHERE log_id = @l AND song_id IS NOT NULL", new { l = logId })
            : Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries WHERE log_id = @l AND song_id IS NOT NULL AND category_id = @k", new { l = logId, k = categoryId }));
    }

    private static long LogRows(TestEnv env) { using var c = env.Db.Open(); return Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_logs"); }

    [Fact]
    public void Unscheduling_a_day_also_unschedules_every_later_day()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env); var svc = Svc(env);
        var (days, _) = GenDays(env, clk, 5);
        var before = Snapshot(env, days);
        var res = svc.UnscheduleRange(env.T, Start(days[1]), EndOf(days[1]), null, wholeDay: true);
        Assert.Equal(days.Skip(1).ToList(), res.Days);
        Assert.Empty(Snapshot(env, days.Skip(1)));                                  // the records are deleted: no empty shell
        Assert.Equal(1, LogRows(env));
        Assert.Equal(before.Where(x => x.Day == days[0]).ToList(), Snapshot(env, days));   // the earlier day is untouched
        AssertHistoryMatchesEntries(env);
        foreach (var d in days.Skip(1)) env.Gen(clk, d);
        Assert.Equal(before, Snapshot(env, days));                                   // and regenerating gives the identical schedule
    }

    [Fact]
    public void A_category_subset_cascades_to_all_later_days_and_keeps_the_logs()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env); var svc = Svc(env);
        var (days, logs) = GenDays(env, clk, 4);
        using var c = env.Db.Open();
        var anc = Db.Query<Category>(c, "SELECT * FROM categories WHERE short_code = 'ANC'").Single();
        var reg = Db.Query<Category>(c, "SELECT * FROM categories WHERE short_code = 'REG'").Single();
        var regBefore = logs.Select(l => SongsIn(env, l.Id, reg.Id)).ToList();
        var ancFirst = SongsIn(env, logs[0].Id, anc.Id);
        var res = svc.UnscheduleRange(env.T, Start(days[1]), EndOf(days[1]), new[] { anc.Id });
        Assert.Equal(days.Skip(1).ToList(), res.Days);
        Assert.Equal(4, LogRows(env));                                               // the logs stay
        Assert.All(logs.Skip(1), l => Assert.Equal(0, SongsIn(env, l.Id, anc.Id)));
        Assert.Equal(regBefore, logs.Select(l => SongsIn(env, l.Id, reg.Id)).ToList());   // other categories untouched
        Assert.Equal(ancFirst, SongsIn(env, logs[0].Id, anc.Id));                     // earlier day untouched
        AssertHistoryMatchesEntries(env);
    }

    [Fact]
    public void A_time_window_cascades_as_that_window_then_the_whole_later_days()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env); var svc = Svc(env);
        var (days, logs) = GenDays(env, clk, 4);
        var noon = Start(days[1]).AddHours(12);
        var res = svc.UnscheduleMusicDays(env.T, logs[1].Id, noon, null, null);
        Assert.Equal(days.Skip(1).ToList(), res.Days);
        Assert.Equal(2, LogRows(env));                                               // later days: every category, so the logs are gone
        var d1 = env.MusicEntries(logs[1].Id);
        Assert.Contains(d1, e => e.ScheduledTime < noon && e.SongId is not null);
        Assert.DoesNotContain(d1, e => e.ScheduledTime >= noon && e.SongId is not null);
        AssertHistoryMatchesEntries(env);
    }

    [Fact]
    public void Other_stations_are_untouched_by_the_cascade()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env); var svc = Svc(env);
        var (days, _) = GenDays(env, clk, 3);
        var s2 = env.OtherStation("S2", "S2");
        using var c = env.Db.Open();
        var anc = Db.Query<Category>(c, "SELECT * FROM categories WHERE short_code = 'ANC'").Single();
        var reg = Db.Query<Category>(c, "SELECT * FROM categories WHERE short_code = 'REG'").Single();
        var clk2 = env.Clock(new[] { ("music", (Category?)anc, 0), ("music", reg, 600) }, station: s2);
        GenDays(env, clk2, 3, s2);
        long Songs2() => Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id IS NOT NULL", new { s = s2.StationId });
        long Logs2() => Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_logs WHERE station_id = @s", new { s = s2.StationId });
        long songs = Songs2(), logs2 = Logs2();
        Assert.True(songs > 0 && logs2 == 3);
        svc.UnscheduleRange(env.T, Start(days[0]), EndOf(days[0]), null, wholeDay: true);
        Assert.Equal(0, Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_logs WHERE station_id = @s", new { s = env.T.StationId }));
        Assert.Equal(songs, Songs2());
        Assert.Equal(logs2, Logs2());
    }

    [Fact]
    public void The_log_list_hides_logs_without_music_and_generation_reuses_them()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env); var svc = Svc(env);
        var (days, logs) = GenDays(env, clk, 2);
        using var c = env.Db.Open();
        var music = Db.Query<Category>(c, "SELECT * FROM categories WHERE category_type = 'music'").Select(x => x.Id).ToList();
        svc.UnscheduleRange(env.T, Start(days[1]), EndOf(days[1]), music);            // every music category: only the liners (songs, but not music) are left
        Assert.Equal(new[] { logs[0].Id }, svc.ListVisibleLogs(env.T).Select(l => l.Id));   // hidden, not deleted
        Assert.Equal(2, svc.ListLogs(env.T).Count);
        Assert.NotNull(svc.GetLog(env.T, logs[1].Id));                                 // still opens by id
        var again = env.Gen(clk, days[1]).Log!;
        Assert.Equal(logs[1].Id, again.Id);                                            // generation reuses the row: no duplicate, no unique-index error
        Assert.Equal(2, LogRows(env));
        Assert.Equal(2, svc.ListVisibleLogs(env.T).Count);                             // music again: listed again
    }

    [Fact]
    public void Unscheduling_never_touches_the_exported_files()
    {
        using var env = new TestEnv();
        var clk = BuildStation(env); var svc = Svc(env);
        var dir = Path.Combine(env.Dir, "exports"); Directory.CreateDirectory(dir);
        var sep = Path.DirectorySeparatorChar.ToString();
        new SettingsService(env.Db).Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = dir + sep, Export2Format = "print_html", Export2OutputPath = dir + sep });
        var (days, logs) = GenDays(env, clk, 3);
        foreach (var l in logs) Assert.All(svc.AutoExport(env.T, l.Id), r => Assert.True(r.Ok, r.Error));
        Dictionary<string, byte[]> Files() => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(dir, f), File.ReadAllBytes);
        var before = Files();
        Assert.NotEmpty(before);
        svc.UnscheduleRange(env.T, Start(days[0]), EndOf(days[0]), null, wholeDay: true);
        Assert.Equal(0, LogRows(env));
        var after = Files();
        Assert.Equal(before.Keys.OrderBy(k => k), after.Keys.OrderBy(k => k));
        Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));               // byte-identical
    }
}
