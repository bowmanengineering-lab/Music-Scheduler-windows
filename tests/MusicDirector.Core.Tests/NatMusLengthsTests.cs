using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Planned break and news lengths on imported clocks.</summary>
public class NatMusLengthsTests
{
    private static void Row(MemoryNatMusSource s, string clock, string ev, string min, string? cat, string? text)
        => s.Add("Clocks", ("ClockID", clock), ("EventID", ev), ("MinSec", min), ("Category", cat), ("ClockText", text));

    /// <summary>Synth plus clock G1 (every kind of gap) and G2 (a last position that would run long), the Normal grid pointing at G1.</summary>
    private static MemoryNatMusSource Backup()
    {
        var s = NatMusImporterTests.Synth();
        Row(s, "G1", "0", "56:00", null, "Gap clock");
        Row(s, "G1", "1", "00:00", "", "NEWS");          // -> 03:00: 3:00
        Row(s, "G1", "2", "03:00", "A", "");
        Row(s, "G1", "3", "18:00", null, "BREAK");       // -> 20:00: 2:00
        Row(s, "G1", "4", "20:00", "B", "");
        Row(s, "G1", "5", "30:00", "A", "");             // music and break at the same time...
        Row(s, "G1", "6", "30:00", null, "BREAK");       // ...the break is measured from the next one in play order: 33:00, 3:00
        Row(s, "G1", "7", "33:00", "B", "");
        Row(s, "G1", "8", "40:00", null, "BREAK");       // followed by music at the same minute: no gap to measure
        Row(s, "G1", "9", "40:00", "A", "");
        Row(s, "G1", "10", "50:00", "", "NEWS");         // -> 57:00: 7:00
        Row(s, "G1", "11", "57:00", null, "BREAK");      // the last one: to the end of the hour, 3:00
        Row(s, "G1", "12", "", null, "BREAK");           // no time: not a position at all
        Row(s, "G2", "0", "50:00", null, "Short");
        Row(s, "G2", "1", "05:00", "A", "");
        Row(s, "G2", "2", "10:00", null, "BREAK");       // 49:30 to the next position: all of it
        Row(s, "G2", "3", "59:30", "", "NEWS");          // the last one: 30 seconds to the end of the hour
        Row(s, "G3", "0", "50:00", null, "Long last");
        Row(s, "G3", "1", "05:00", "A", "");
        Row(s, "G3", "2", "10:00", null, "BREAK");       // the last one, 50 minutes to the end of the hour: all 50
        foreach (var r in s.Table("HourSettings").Where(r => r.S("SettingType") == "Clocks" && r.S("SettingName") == "Normal"))
            foreach (var k in r.Keys.Where(k => k.EndsWith('a') || k.EndsWith('p')).ToList()) r[k] = "G1";
        return s;
    }

    private static List<ClockPosition> Positions(TestEnv env, string stationId, string name)
    {
        using var c = env.Db.Open();
        return ClockService.LoadClocks(c, stationId).Single(x => x.Name.StartsWith(name)).Positions.OrderBy(p => p.OrderIndex).ToList();
    }

    private static (TestEnv Env, NatMusResult Res, Tenant Target, NatMusImporter Imp) Imported()
    {
        var env = new TestEnv(); var imp = new NatMusImporter(env.Db);
        var res = imp.Import(Backup(), env.T, new NatMusOptions());
        return (env, res, new Tenant(res.StationId, res.StationName, res.GroupId), imp);
    }

    private static void Sql(TestEnv env, string sql, object? args = null) { using var c = env.Db.Open(); Db.Execute(c, sql, args); }

    [Fact]
    public void The_gap_to_the_next_position_is_the_planned_length_and_the_edge_cases_are_decided_once()
    {
        ClockPosition P(string type, int sec) => new() { PositionType = type, OffsetSeconds = sec };
        var ps = new List<ClockPosition> { P("news", 0), P("music", 180), P("spot_break", 1080), P("music", 1200), P("music", 1800), P("spot_break", 1800), P("music", 1980), P("spot_break", 2400), P("music", 2400), P("spot_break", 3420) };
        Assert.Equal(180, NatMusImporter.PlannedSeconds(ps, 0));      // news 00:00 -> 03:00
        Assert.Equal(120, NatMusImporter.PlannedSeconds(ps, 2));      // break 18:00 -> 20:00
        Assert.Equal(180, NatMusImporter.PlannedSeconds(ps, 5));      // 30:00 after music at 30:00 -> the next in play order, 33:00
        Assert.Null(NatMusImporter.PlannedSeconds(ps, 7));            // followed by music at the same time: no gap
        Assert.Equal(180, NatMusImporter.PlannedSeconds(ps, 9));      // last: 57:00 to the end of the hour
        Assert.Equal(3000, NatMusImporter.PlannedSeconds(new List<ClockPosition> { P("spot_break", 600) }, 0));    // last, 50 minutes left: all of it, no cap
        Assert.Equal(1500, NatMusImporter.PlannedSeconds(new List<ClockPosition> { P("spot_break", 0), P("music", 1500) }, 0));   // a long planned gap is the planned length
        Assert.Equal(1080, NatMusImporter.PlannedSeconds(new List<ClockPosition> { P("news", 0), P("music", 1080) }, 0));        // NEWS 0:00 -> 18:00
        Assert.Equal(600, NatMusImporter.PlannedSeconds(new List<ClockPosition> { P("spot_break", 3000), P("music", 4000) }, 0)); // never past the end of the hour
        Assert.Equal(600, NatMusImporter.OldCappedSeconds(new List<ClockPosition> { P("spot_break", 0), P("music", 1500) }, 0));   // what the earlier build made of it
        Assert.Equal(300, NatMusImporter.OldCappedSeconds(new List<ClockPosition> { P("spot_break", 600) }, 0));
        Assert.Null(NatMusImporter.PlannedSeconds(new List<ClockPosition> { P("news", 3600) }, 0));                 // at the end of the hour: nothing left
        Assert.Null(NatMusImporter.PlannedSeconds(new List<ClockPosition> { P("news", 600), P("music", 300) }, 0)); // out of order
    }

    [Fact]
    public void The_importer_puts_the_planned_length_on_breaks_and_news_and_flags_news_as_timed()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var g1 = Positions(env, res.StationId, "Gap clock");
            Assert.Equal(new[] { "news", "music", "spot_break", "music", "music", "spot_break", "music", "spot_break", "music", "news", "spot_break" }, g1.Select(p => p.PositionType).ToArray());   // the blank-time row is not a position
            Assert.Equal(new[] { 180, 0, 120, 0, 0, 180, 0, 0, 0, 420, 180 }, g1.Select(p => p.BreakDurationMs / 1000).ToArray());
            Assert.All(g1.Where(p => p.PositionType == "news"), p => Assert.True(p.IsBreak));                                      // so the clock's timing counts it
            Assert.All(g1.Where(p => p.PositionType == "music"), p => { Assert.Equal(0, p.BreakDurationMs); Assert.False(p.IsBreak); });
            var g2 = Positions(env, res.StationId, "Short");
            Assert.Equal(new[] { 0, 2970, 30 }, g2.Select(p => p.BreakDurationMs / 1000).ToArray());
            var prev = imp.Preview(Backup(), new NatMusOptions());
            Assert.True(prev.TimedBreaks >= 5 && prev.TimedNews >= 2); Assert.True(prev.UntimedPositions >= 2);
            Assert.True(prev.LengthCounts[180] >= 3); Assert.Contains("Planned lengths", prev.Summary());
        }
    }

    [Fact]
    public void A_generated_day_advances_by_the_planned_lengths_at_breaks_and_news()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Sql(env, "UPDATE stations SET license_state = 'licensed' WHERE id = @s", new { s = res.StationId });         // the server has licensed it, so it can be scheduled
            string g1;
            using (var c = env.Db.Open()) g1 = ClockService.LoadClocks(c, res.StationId).Single(x => x.Name.StartsWith("Gap clock")).Id;
            var (log, _) = Engine.GenerateDay(env.Db, target, TestEnv.Day, g1, hourClockMap: Enumerable.Range(0, 24).ToDictionary(h => h, _ => g1));
            List<ScheduleEntry> entries; Dictionary<string, ClockPosition> cps;
            using (var c = env.Db.Open())
            {
                entries = Db.Query<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id = @l ORDER BY position", new { l = log!.Id });
                cps = Db.Query<ClockPosition>(c, "SELECT * FROM clock_positions WHERE clock_id = @k", new { k = g1 }).ToDictionary(p => p.Id);
            }
            int checkedGaps = 0;
            for (int i = 0; i + 1 < entries.Count; i++)
            {
                var e = entries[i]; var next = entries[i + 1];
                if (e.ClockPositionId is null || !cps.TryGetValue(e.ClockPositionId, out var cp) || cp.PositionType is not ("spot_break" or "news") || cp.BreakDurationMs == 0) continue;
                if (next.Hour != e.Hour || next.ScheduledTime!.Value == e.ScheduledTime!.Value) continue;
                Assert.Equal(cp.BreakDurationMs / 1000.0, (next.ScheduledTime!.Value - e.ScheduledTime!.Value).TotalSeconds);   // the next slot starts when the break or the news ends
                checkedGaps++;
            }
            Assert.True(checkedGaps >= 24 * 3);                                                                         // news, two breaks and more, every hour
        }
    }

    // ── the one-time retrofit ──

    private static void StripLengths(TestEnv env, string stationId)
        => Sql(env, "UPDATE clock_positions SET break_duration_ms = 0, is_break = 0 WHERE clock_id IN (SELECT id FROM clocks WHERE station_id = @s)", new { s = stationId });

    [Fact]
    public void The_retrofit_previews_applies_and_is_idempotent()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            StripLengths(env, res.StationId);      // a station imported before the lengths existed
            var prev = imp.PreviewLengths(Backup(), target);
            Assert.True(prev.AnyChange); Assert.True(prev.NewsGiven >= 2 && prev.BreaksGiven >= 5);
            Assert.All(Positions(env, res.StationId, "Gap clock"), p => Assert.Equal(0, p.BreakDurationMs));            // a preview changes nothing
            var done = imp.ApplyLengths(Backup(), target);
            Assert.Equal(prev.PositionsGivenLength, done.PositionsGivenLength); Assert.Equal(prev.ClocksUpdated, done.ClocksUpdated);
            Assert.Equal(new[] { 180, 0, 120, 0, 0, 180, 0, 0, 0, 420, 180 }, Positions(env, res.StationId, "Gap clock").Select(p => p.BreakDurationMs / 1000).ToArray());
            Assert.All(Positions(env, res.StationId, "Gap clock").Where(p => p.PositionType == "news"), p => Assert.True(p.IsBreak));
            var again = imp.ApplyLengths(Backup(), target);
            Assert.False(again.AnyChange); Assert.True(again.ClocksAlreadyDone >= 2);
            // the record of what was imported follows, so a later update does not take the new lengths for an edit
            var upd = imp.Update(Backup(), target, new NatMusUpdateOptions { ReimportClocks = true });
            Assert.Empty(upd.ClocksKept); Assert.False(upd.ClocksReplaced);
        }
    }

    [Fact]
    public void The_retrofit_leaves_an_edited_clock_alone_and_refuses_a_station_with_no_import_record()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            StripLengths(env, res.StationId);
            using (var c = env.Db.Open())
            {
                var g1 = ClockService.LoadClocks(c, res.StationId).Single(x => x.Name.StartsWith("Gap clock"));
                Db.Insert(c, new ClockPosition { ClockId = g1.Id, OrderIndex = 99, PositionType = "liner", OffsetSeconds = 4 });             // edited in the app
                var g2 = ClockService.LoadClocks(c, res.StationId).Single(x => x.Name.StartsWith("Short"));
                var br = g2.Positions.Single(p => p.PositionType == "spot_break"); br.BreakDurationMs = 90000; Db.Update(c, br);              // a length somebody set
            }
            var r = imp.ApplyLengths(Backup(), target);
            Assert.Equal(2, r.Skipped.Count);
            Assert.Contains(r.Skipped, x => x.Contains("Gap clock") && x.Contains("not the ones the import made"));
            Assert.Contains(r.Skipped, x => x.Contains("Short") && x.Contains("a length was set"));
            Assert.All(Positions(env, res.StationId, "Gap clock"), p => Assert.Equal(0, p.BreakDurationMs));
            Assert.Equal(90000, Positions(env, res.StationId, "Short").Single(p => p.PositionType == "spot_break").BreakDurationMs);
            Sql(env, "DELETE FROM import_sources WHERE station_id = @s", new { s = res.StationId });
            Assert.Contains("no Natural Music import record", Assert.Throws<DomainException>(() => imp.ApplyLengths(Backup(), target)).Message);
            Assert.Throws<DomainException>(() => imp.PreviewLengths(Backup(), new Tenant(res.StationId, "x", env.T.GroupId)));   // another group's station is refused too
        }
    }

    [Fact]
    public void Long_planned_gaps_and_a_long_last_position_are_kept_in_full()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Assert.Equal(new[] { 0, 3000 }, Positions(env, res.StationId, "Long last").Select(p => p.BreakDurationMs / 1000).ToArray());
            Assert.Equal(2970, Positions(env, res.StationId, "Short")[1].BreakDurationMs / 1000);
        }
    }

    [Fact]
    public void A_length_an_earlier_build_capped_is_still_the_imports_and_a_retrofit_corrects_it()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            // as the capped build left them: 10:00 for the long gap, 5:00 for the long last position
            Sql(env, "UPDATE clock_positions SET break_duration_ms = 600000 WHERE position_type = 'spot_break' AND offset_seconds = 600 AND clock_id IN (SELECT id FROM clocks WHERE station_id = @s AND name LIKE 'Short%')", new { s = res.StationId });
            Sql(env, "UPDATE clock_positions SET break_duration_ms = 300000 WHERE position_type = 'spot_break' AND offset_seconds = 600 AND clock_id IN (SELECT id FROM clocks WHERE station_id = @s AND name LIKE 'Long last%')", new { s = res.StationId });
            var prev = imp.PreviewLengths(Backup(), target);
            Assert.Equal(2, prev.PositionsGivenLength); Assert.Empty(prev.Skipped);
            imp.ApplyLengths(Backup(), target);
            Assert.Equal(2970000, Positions(env, res.StationId, "Short")[1].BreakDurationMs);
            Assert.Equal(3000000, Positions(env, res.StationId, "Long last")[1].BreakDurationMs);
            Assert.False(imp.ApplyLengths(Backup(), target).AnyChange);
            // a value that is neither the planned one nor the old cap is somebody's own: the clock is left alone
            Sql(env, "UPDATE clock_positions SET break_duration_ms = 123000 WHERE position_type = 'spot_break' AND offset_seconds = 600 AND clock_id IN (SELECT id FROM clocks WHERE station_id = @s AND name LIKE 'Long last%')", new { s = res.StationId });
            Assert.Contains(imp.ApplyLengths(Backup(), target).Skipped, x => x.Contains("Long last") && x.Contains("a length was set"));
            Assert.Equal(123000, Positions(env, res.StationId, "Long last")[1].BreakDurationMs);
        }
    }

    [Fact]
    public void A_clocks_update_corrects_clocks_that_still_hold_the_capped_lengths()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Sql(env, "UPDATE clock_positions SET break_duration_ms = 600000 WHERE position_type = 'spot_break' AND offset_seconds = 600 AND clock_id IN (SELECT id FROM clocks WHERE station_id = @s AND name LIKE 'Short%')", new { s = res.StationId });
            using (var c = env.Db.Open())   // and the record says that is what was imported
            {
                var codes = Db.Query<Category>(c, "SELECT * FROM categories").ToDictionary(x => x.Id, x => x.ShortCode);
                var cl = ClockService.LoadClocks(c, res.StationId).Single(x => x.Name.StartsWith("Short"));
                Db.Execute(c, "UPDATE import_keys SET snapshot = @s WHERE station_id = @st AND entity = 'clock' AND local_id = @l", new { s = NatMusImporter.Hash(NatMusImporter.ClockSig(cl, id => id is not null && codes.TryGetValue(id, out var sc) ? sc : "")), st = res.StationId, l = cl.Id });
            }
            var r = imp.Update(Backup(), target, new NatMusUpdateOptions { ReimportClocks = true });
            Assert.True(r.ClocksReplaced); Assert.Empty(r.ClocksKept);
            Assert.Equal(2970000, Positions(env, res.StationId, "Short")[1].BreakDurationMs);
        }
    }

    // ── the update path ──

    [Fact]
    public void A_clock_imported_before_lengths_existed_is_replaced_by_a_clocks_update_not_listed_as_edited()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            // the state an older import left: no lengths, and the record's signature computed without them
            StripLengths(env, res.StationId);
            using (var c = env.Db.Open())
            {
                var codes = Db.Query<Category>(c, "SELECT * FROM categories").ToDictionary(x => x.Id, x => x.ShortCode);
                foreach (var cl in ClockService.LoadClocks(c, res.StationId))
                    Db.Execute(c, "UPDATE import_keys SET snapshot = @s WHERE station_id = @st AND entity = 'clock' AND local_id = @l",
                        new { s = NatMusImporter.Hash(NatMusImporter.ClockSig(cl, id => id is not null && codes.TryGetValue(id, out var sc) ? sc : "")), st = res.StationId, l = cl.Id });
            }
            var r = imp.Update(Backup(), target, new NatMusUpdateOptions { ReimportClocks = true });
            Assert.True(r.ClocksReplaced); Assert.Empty(r.ClocksKept);                                              // not "changed in the app"
            Assert.Equal(new[] { 180, 0, 120, 0, 0, 180, 0, 0, 0, 420, 180 }, Positions(env, res.StationId, "Gap clock").Select(p => p.BreakDurationMs / 1000).ToArray());
            Assert.False(imp.Update(Backup(), target, new NatMusUpdateOptions { ReimportClocks = true }).ClocksReplaced);   // and once is enough
        }
    }

    [Fact]
    public void A_clock_edited_in_the_app_is_still_kept_by_a_clocks_update()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            using (var c = env.Db.Open())
            {
                var g1 = ClockService.LoadClocks(c, res.StationId).Single(x => x.Name.StartsWith("Gap clock"));
                var br = g1.Positions.First(p => p.PositionType == "spot_break"); br.BreakDurationMs = 77000; Db.Update(c, br);      // the user retimed a break
            }
            var r = imp.Update(Backup(), target, new NatMusUpdateOptions { ReimportClocks = true });
            Assert.Contains(r.ClocksKept, x => x.Contains("Gap clock") && x.Contains("changed in the app"));
            Assert.Equal(77000, Positions(env, res.StationId, "Gap clock").First(p => p.PositionType == "spot_break").BreakDurationMs);
        }
    }
}
