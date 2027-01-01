using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Week grids assigned to dates: which grid a date uses, generation with it, the cascades, the importer's dates, and the pure helpers of the Log Grid page.
/// The page itself (control, flyout, dropdown) is not covered here.</summary>
public class GridAssignmentTests
{
    private static GridAssignment A(string grid, string start, string end, bool yearly = false, int createdMin = 0, string station = "s")
        => new() { StationId = station, GridId = grid, StartDate = DateOnly.Parse(start), EndDate = DateOnly.Parse(end), RepeatYearly = yearly, CreatedAt = new DateTime(2026, 1, 1).AddMinutes(createdMin) };

    private static DateOnly D(string s) => DateOnly.Parse(s);

    // ── resolution (pure) ──

    [Fact]
    public void A_one_time_range_covers_exactly_its_dates()
    {
        var a = A("g", "2026-12-24", "2026-12-26");
        Assert.True(GridAssignments.Covers(a, D("2026-12-24"))); Assert.True(GridAssignments.Covers(a, D("2026-12-26")));
        Assert.False(GridAssignments.Covers(a, D("2026-12-23"))); Assert.False(GridAssignments.Covers(a, D("2026-12-27")));
        Assert.False(GridAssignments.Covers(a, D("2027-12-25")));   // not yearly
    }

    [Fact]
    public void A_yearly_range_recurs_by_month_and_day_from_its_start_year_on()
    {
        var a = A("g", "2026-12-24", "2026-12-26", yearly: true);
        Assert.True(GridAssignments.Covers(a, D("2027-12-25"))); Assert.True(GridAssignments.Covers(a, D("2031-12-24")));
        Assert.False(GridAssignments.Covers(a, D("2027-12-27")));
        Assert.False(GridAssignments.Covers(a, D("2025-12-25")));   // before it began
    }

    [Fact]
    public void A_range_across_the_year_end_works_one_time_and_yearly()
    {
        var once = A("g", "2026-12-30", "2027-01-02");
        Assert.True(GridAssignments.Covers(once, D("2026-12-31"))); Assert.True(GridAssignments.Covers(once, D("2027-01-01")));
        Assert.False(GridAssignments.Covers(once, D("2027-01-03"))); Assert.False(GridAssignments.Covers(once, D("2028-01-01")));
        var yearly = A("g", "2026-12-30", "2027-01-02", yearly: true);
        Assert.True(GridAssignments.Covers(yearly, D("2028-01-01"))); Assert.True(GridAssignments.Covers(yearly, D("2028-12-31")));
        Assert.False(GridAssignments.Covers(yearly, D("2028-01-03"))); Assert.False(GridAssignments.Covers(yearly, D("2028-12-29")));
        Assert.False(GridAssignments.Covers(yearly, D("2026-01-01")));   // the January before the first December
    }

    [Fact]
    public void Feb_29_falls_on_Feb_28_in_a_year_without_one_and_a_year_long_range_covers_everything()
    {
        var leap = A("g", "2024-02-29", "2024-02-29", yearly: true);
        Assert.True(GridAssignments.Covers(leap, D("2027-02-28"))); Assert.True(GridAssignments.Covers(leap, D("2028-02-29")));
        Assert.False(GridAssignments.Covers(leap, D("2027-03-01"))); Assert.False(GridAssignments.Covers(leap, D("2028-02-28")));
        Assert.True(GridAssignments.Covers(A("g", "2026-03-01", "2027-03-01", yearly: true), D("2030-07-04")));
    }

    [Fact]
    public void The_shortest_range_wins_then_the_most_recently_made_and_none_means_no_assignment()
    {
        var week = A("week", "2026-12-20", "2026-12-31", createdMin: 5);
        var day = A("day", "2026-12-25", "2026-12-25", createdMin: 1);
        Assert.Equal("day", GridAssignments.Resolve(new[] { week, day }, D("2026-12-25"))!.GridId);   // a single day beats a week, whichever came first
        Assert.Equal("week", GridAssignments.Resolve(new[] { week, day }, D("2026-12-26"))!.GridId);
        var x = A("x", "2026-12-25", "2026-12-26", createdMin: 1); var y = A("y", "2026-12-25", "2026-12-26", createdMin: 9);
        Assert.Equal("y", GridAssignments.Resolve(new[] { x, y }, D("2026-12-25"))!.GridId);          // same length: the newest
        Assert.Null(GridAssignments.Resolve(new[] { week, day }, D("2026-11-01")));
        Assert.Null(GridAssignments.Resolve(Array.Empty<GridAssignment>(), D("2026-11-01")));
    }

    [Fact]
    public void Labels_and_the_next_occurrence_read_well()
    {
        Assert.Equal("Dec 24-26, 2026", GridAssignments.Label(A("g", "2026-12-24", "2026-12-26")));
        Assert.Equal("Dec 24 every year", GridAssignments.Label(A("g", "2026-12-24", "2026-12-24", yearly: true)));
        Assert.Equal("Dec 30 - Jan 2 every year", GridAssignments.Label(A("g", "2026-12-30", "2027-01-02", yearly: true)));
        var y = A("g", "2026-12-24", "2026-12-26", yearly: true);
        Assert.Equal(D("2027-12-24"), GridAssignments.NextOccurrence(y, D("2027-01-10")));
        Assert.Equal(D("2027-12-25"), GridAssignments.NextOccurrence(y, D("2027-12-25")));   // already in it: today
        Assert.Null(GridAssignments.NextOccurrence(A("g", "2020-12-24", "2020-12-26"), D("2026-12-30")));
    }

    [Fact]
    public void Overlap_warnings_name_the_other_grid_the_shared_dates_and_who_wins()
    {
        var normal = A("n", "2026-12-20", "2026-12-31"); var xmas = A("x", "2026-12-24", "2026-12-26"); var far = A("f", "2026-06-01", "2026-06-02");
        var w = GridAssignments.OverlapWarnings(new[] { normal, xmas, far }, id => id == "n" ? "Normal MORE MUSIC" : id == "x" ? "Christmas" : "Far", D("2026-12-20"));
        Assert.Equal("overlaps 'Christmas' Dec 24-26: the shorter range wins", Assert.Single(w[normal.Id]));
        Assert.Equal("overlaps 'Normal MORE MUSIC' Dec 24-26: the shorter range wins", Assert.Single(w[xmas.Id]));
        Assert.False(w.ContainsKey(far.Id));
        var t1 = A("a", "2026-12-24", "2026-12-26"); var t2 = A("b", "2026-12-25", "2026-12-27");
        Assert.Contains("the one added last wins", GridAssignments.OverlapWarnings(new[] { t1, t2 }, id => id, D("2026-12-20"))[t1.Id].Single());
        // a yearly range meets a one-time one in a later year
        var yearly = A("y", "2026-12-24", "2026-12-26", yearly: true); var later = A("l", "2028-12-25", "2028-12-25");
        Assert.True(GridAssignments.OverlapWarnings(new[] { yearly, later }, id => id, D("2026-12-20")).ContainsKey(later.Id));
    }

    [Fact]
    public void The_grid_edit_helpers_make_rectangles_apply_clocks_and_filter_names()
    {
        Assert.Equal((1, 3, 2, 5), WeekGridEdit.Rect((3, 5), (1, 2)));
        Assert.True(WeekGridEdit.Inside((1, 3, 2, 5), 2, 4)); Assert.False(WeekGridEdit.Inside((1, 3, 2, 5), 4, 4));
        var slots = Enumerable.Repeat<string?>(null, 168).ToList();
        Assert.Equal(4, WeekGridEdit.Apply(slots, (0, 1, 8, 9), "A"));
        Assert.Equal("A", slots[1 * 24 + 9]); Assert.Null(slots[2 * 24 + 8]);
        Assert.Equal(1, WeekGridEdit.Apply(slots, (1, 1, 9, 10), null));   // clearing: only the hour that had a clock changes
        Assert.Null(slots[1 * 24 + 9]);
        Assert.Equal(0, WeekGridEdit.Apply(new List<string?> { "A" }, (0, 0, 0, 0), "B"));   // not a week: left alone
        var names = new[] { "Weekday Morning (A1)", "Christmas 100%", "Weekend" };
        Assert.Equal(new[] { "Christmas 100%" }, WeekGridEdit.FilterClocks(names, n => n, "  xmas ").Concat(WeekGridEdit.FilterClocks(names, n => n, " CHRIST")));
        Assert.Equal(3, WeekGridEdit.FilterClocks(names, n => n, "").Count);
    }

    // ── with a database ──

    private sealed class World : IDisposable
    {
        public readonly TestEnv Env = new();
        public readonly ClockService Clocks;
        public readonly ScheduleService Schedule;
        public Clock A = null!, B = null!;
        public WeekGrid Normal = null!, Xmas = null!;
        public World(bool holiday = true)
        {
            Clocks = new ClockService(Env.Db); Schedule = new ScheduleService(Env.Db, new SettingsService(Env.Db));
            var mus = Env.Cat("MUS", 0, 60);
            for (int i = 0; i < 40; i++) Env.Song(mus, Env.Artist("art" + i), "song " + i);
            A = Env.Clock(new[] { ("music", (Category?)mus, 0) }, "Normal clock");
            B = Env.Clock(new[] { ("music", (Category?)mus, 0), ("music", (Category?)mus, 1200) }, "Xmas clock");
            Normal = Clocks.CreateGrid(Env.T, new WeekGrid { Name = "Normal", IsDefault = true, Slots = Enumerable.Repeat<string?>(A.Id, 168).ToList() });
            Xmas = Clocks.CreateGrid(Env.T, new WeekGrid { Name = "Christmas 100%", IsHoliday = holiday, Slots = Enumerable.Repeat<string?>(B.Id, 168).ToList() });
        }
        public void Dispose() => Env.Dispose();
    }

    [Fact]
    public void ClockMapForDate_uses_the_assigned_grid_even_when_it_is_a_holiday_grid_and_the_default_otherwise()
    {
        using var w = new World();
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-26"), false, "xmas");
        var (main, map) = w.Schedule.ClockMapForDate(w.Env.T, D("2026-12-25"));
        Assert.Equal(w.B.Id, main); Assert.Equal(24, map.Count); Assert.All(map.Values, v => Assert.Equal(w.B.Id, v));
        Assert.Equal(w.A.Id, w.Schedule.ClockMapForDate(w.Env.T, D("2026-12-27")).MainClockId);
        Assert.Equal("Christmas 100%", w.Clocks.GridFor(w.Env.T, D("2026-12-24")).Grid!.Name);
        Assert.Equal("Normal", w.Clocks.GridFor(w.Env.T, D("2026-12-23")).Grid!.Name);
        Assert.Equal("", w.Clocks.GridFor(w.Env.T, D("2026-12-23")).Note);
        Assert.Contains("Used grid 'Christmas 100%' (assigned Dec 24-26, 2026)", w.Clocks.GridFor(w.Env.T, D("2026-12-24")).Note);
    }

    [Fact]
    public void An_assigned_grid_with_no_usable_clocks_falls_back_to_the_default_grid()
    {
        using var w = new World();
        w.Xmas.Slots = Enumerable.Repeat<string?>(null, 168).ToList(); w.Clocks.UpdateGrid(w.Env.T, w.Xmas);
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-24"), false, null);
        var (main, map) = w.Schedule.ClockMapForDate(w.Env.T, D("2026-12-24"));
        Assert.Equal(w.A.Id, main); Assert.Equal(24, map.Count);
        Assert.Contains("has no usable clocks", w.Clocks.GridFor(w.Env.T, D("2026-12-24")).Note);
    }

    [Fact]
    public void Assignments_of_other_stations_are_ignored_and_cannot_be_made_on_their_grids()
    {
        using var w = new World();
        var other = w.Env.OtherStation("Other", "OTH");
        var oc = w.Env.Clock(new[] { ("music", (Category?)null, 0) }, "o", station: other);
        var og = w.Clocks.CreateGrid(other, new WeekGrid { Name = "Theirs", IsDefault = true, Slots = Enumerable.Repeat<string?>(oc.Id, 168).ToList() });
        w.Clocks.AddAssignment(other, og.Id, D("2026-12-25"), D("2026-12-25"), false, null);
        Assert.Equal(w.A.Id, w.Schedule.ClockMapForDate(w.Env.T, D("2026-12-25")).MainClockId);
        Assert.Throws<NotFoundException>(() => w.Clocks.AddAssignment(w.Env.T, og.Id, D("2026-12-25"), D("2026-12-25"), false, null));
        Assert.Empty(w.Clocks.ListAssignments(w.Env.T));
        Assert.Throws<NotFoundException>(() => w.Clocks.RemoveAssignment(w.Env.T, w.Clocks.ListAssignments(other).Single().Id));
    }

    [Fact]
    public void Bad_assignments_are_refused()
    {
        using var w = new World();
        Assert.Throws<DomainException>(() => w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-26"), D("2026-12-24"), false, null));
        Assert.Throws<DomainException>(() => w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-01-01"), D("2026-12-31"), true, null));
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-26"), false, null);
        Assert.Throws<DomainException>(() => w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-26"), false, "again"));
    }

    [Fact]
    public async Task A_generated_day_uses_the_assigned_grid_says_so_and_the_override_beats_automatic()
    {
        using var w = new World();
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, TestEnv.Day, TestEnv.Day, false, null);
        var day2 = TestEnv.Day.AddDays(1);
        var res = await w.Schedule.GenerateAsync(w.Env.T, new ScheduleService.GenerateRequest { ScheduleDate = TestEnv.Day, EndDate = day2 }, null, null, CancellationToken.None);
        var r1 = res.Single(r => r.Date == TestEnv.Day); var r2 = res.Single(r => r.Date == day2);
        Assert.Equal("created", r1.Status); Assert.Equal("created", r2.Status);
        Assert.Equal(w.B.Id, w.Env.GetLog(r1.LogId!).ClockId); Assert.Equal(w.A.Id, w.Env.GetLog(r2.LogId!).ClockId);   // the hour -> clock map differs
        Assert.Contains("Used grid 'Christmas 100%' (assigned Dec 14, 2026)", r1.Message);
        Assert.DoesNotContain("Used grid", r2.Message);
        Assert.True(w.Env.Entries(r1.LogId!).Count(e => e.SongId is not null) > w.Env.Entries(r2.LogId!).Count(e => e.SongId is not null));

        // a one-off grid for the whole run, whatever the dates say
        var day3 = TestEnv.Day.AddDays(2);
        var over = await w.Schedule.GenerateAsync(w.Env.T, new ScheduleService.GenerateRequest { ScheduleDate = day3, GridId = w.Xmas.Id }, null, null, CancellationToken.None);
        Assert.Equal(w.B.Id, w.Env.GetLog(over.Single().LogId!).ClockId);
        Assert.Contains("chosen for this run", over.Single().Message);
        var auto = await w.Schedule.GenerateAsync(w.Env.T, new ScheduleService.GenerateRequest { ScheduleDate = day3.AddDays(1), GridId = "" }, null, null, CancellationToken.None);
        Assert.Equal(w.A.Id, w.Env.GetLog(auto.Single().LogId!).ClockId);
        await Assert.ThrowsAsync<NotFoundException>(() => w.Schedule.GenerateAsync(w.Env.T, new ScheduleService.GenerateRequest { ScheduleDate = day3, GridId = "nope" }, null, null, CancellationToken.None));
    }

    [Fact]
    public void Deleting_a_grid_deletes_its_assignments_and_a_station_delete_removes_the_rest()
    {
        using var w = new World();
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-26"), false, null);
        w.Clocks.AddAssignment(w.Env.T, w.Normal.Id, D("2026-12-20"), D("2026-12-31"), false, null);
        w.Clocks.DeleteGrid(w.Env.T, w.Xmas.Id);
        Assert.Equal(w.Normal.Id, w.Clocks.ListAssignments(w.Env.T).Single().GridId);
        Assert.Equal(w.A.Id, w.Schedule.ClockMapForDate(w.Env.T, D("2026-12-25")).MainClockId);

        var other = w.Env.OtherStation("Other", "OTH");
        using (var c = w.Env.Db.Open())   // an assignment left behind with its grid gone
            Db.Insert(c, new GridAssignment { StationId = other.StationId, GridId = "gone", StartDate = D("2026-01-01"), EndDate = D("2026-01-01") });
        new StationService(w.Env.Db).DeleteStation(other.StationId);
        using var c2 = w.Env.Db.Open();
        Assert.Equal(0, Db.ScalarLong(c2, "SELECT COUNT(*) FROM grid_assignments WHERE station_id = @s", new { s = other.StationId }));
        Assert.Equal(1, Db.ScalarLong(c2, "SELECT COUNT(*) FROM grid_assignments"));
    }

    [Fact]
    public void Deleting_a_station_with_data_removes_its_clocks_grids_and_assignments_in_one_go()
    {
        using var w = new World();
        w.Clocks.AddAssignment(w.Env.T, w.Normal.Id, D("2026-12-20"), D("2026-12-31"), false, null);
        var other = w.Env.OtherStation("Other", "OTH");
        new StationService(w.Env.Db).DeleteStationWithData(w.Env.T.StationId);
        using var c = w.Env.Db.Open();
        foreach (var table in new[] { "clocks", "week_grids", "grid_assignments", "schedule_logs" })
            Assert.Equal(0, Db.ScalarLong(c, $"SELECT COUNT(*) FROM {table} WHERE station_id = @s", new { s = w.Env.T.StationId }));
        Assert.Equal(0, Db.ScalarLong(c, "SELECT COUNT(*) FROM clock_positions WHERE clock_id NOT IN (SELECT id FROM clocks)"));
        Assert.Equal(0, Db.ScalarLong(c, "SELECT COUNT(*) FROM stations WHERE id = @s", new { s = w.Env.T.StationId }));
        Assert.Equal(1, Db.ScalarLong(c, "SELECT COUNT(*) FROM stations WHERE id = @s", new { s = other.StationId }));
    }

    [Fact]
    public void An_older_database_gets_the_table_and_its_indexes_on_startup_and_keeps_its_rows()
    {
        using var w = new World();
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-26"), true, "n");
        using (var c = w.Env.Db.Open()) Db.Execute(c, "DROP TABLE grid_assignments");
        Schema.Initialize(w.Env.Db);
        Assert.Empty(w.Clocks.ListAssignments(w.Env.T));
        w.Clocks.AddAssignment(w.Env.T, w.Xmas.Id, D("2026-12-24"), D("2026-12-26"), true, "n");
        Schema.Initialize(w.Env.Db);   // again: nothing lost
        var a = Assert.Single(w.Clocks.ListAssignments(w.Env.T));
        Assert.True(a.RepeatYearly); Assert.Equal("n", a.Note); Assert.Equal("", a.Origin);
        using var c2 = w.Env.Db.Open();
        Assert.NotNull(Db.Scalar(c2, "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = 'ix_grid_assignments_station_start'"));
    }

    // ── the importer ──

    private static MemoryNatMusSource Dated(string? start, string? end, string setup = "Christmas", string type = "Clocks")
    {
        var s = NatMusImporterTests.Synth();
        foreach (var r in s.Table("HourSettings").Where(r => r.S("SettingType") == type && r.S("SettingName") == setup)) { r["SettingStartDate"] = start; r["SettingEndDate"] = end; }
        return s;
    }

    private static List<GridAssignment> All(TestEnv env, string stationId)
    {
        using var c = env.Db.Open();
        return Db.Query<GridAssignment>(c, "SELECT * FROM grid_assignments WHERE station_id = @s ORDER BY start_date", new { s = stationId });
    }

    [Fact]
    public void A_dated_setup_becomes_a_one_time_assignment_flagged_old_when_over_and_an_undated_one_none()
    {
        using var env = new TestEnv(); var imp = new NatMusImporter(env.Db);
        var prev = imp.Preview(Dated("2017-12-24T00:00:00", "2017-12-26T00:00:00"), new NatMusOptions(), env.T);
        Assert.Equal(1, prev.GridDates); Assert.Equal(1, prev.GridDatesPast);
        Assert.Contains("Christmas: Dec 24, 2017 - Dec 26, 2017  (over: history)", prev.GridDateLines);
        var res = imp.Import(Dated("2017-12-24T00:00:00", "2017-12-26T00:00:00"), env.T, new NatMusOptions());
        var a = Assert.Single(All(env, res.StationId));
        Assert.Equal(D("2017-12-24"), a.StartDate); Assert.Equal(D("2017-12-26"), a.EndDate); Assert.False(a.RepeatYearly); Assert.Equal(GridAssignment.NaturalMusicOrigin, a.Origin);
        using var c = env.Db.Open();
        Assert.Equal("Christmas", Db.Scalar(c, "SELECT name FROM week_grids WHERE id = @id", new { id = a.GridId }));
        using var env2 = new TestEnv();
        Assert.Empty(All(env2, new NatMusImporter(env2.Db).Import(Dated(null, null), env2.T, new NatMusOptions()).StationId));
        // only a start date: that one day
        using var env3 = new TestEnv();
        Assert.Equal(D("2030-05-01"), All(env3, new NatMusImporter(env3.Db).Import(Dated("2030-05-01T00:00:00", null), env3.T, new NatMusOptions()).StationId).Single().EndDate);
    }

    [Fact]
    public void The_retrofit_assigns_dates_once_leaves_the_apps_own_alone_and_needs_an_import_record()
    {
        using var env = new TestEnv(); var imp = new NatMusImporter(env.Db);
        var res = imp.Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        var target = new Tenant(res.StationId, res.StationName, res.GroupId);
        Assert.Empty(All(env, res.StationId));
        var clocks = new ClockService(env.Db);
        var xmas = clocks.ListGrids(target).Single(g => g.Name == "Christmas");
        var mine = clocks.AddAssignment(target, xmas.Id, D("2026-12-24"), D("2026-12-26"), true, "mine");

        var src = Dated("2017-12-24T00:00:00", "2017-12-26T00:00:00");
        var prev = imp.PreviewGridDates(src, target);
        Assert.Equal(1, prev.Added); Assert.Equal(1, prev.AddedPast); Assert.Single(All(env, res.StationId));   // a preview writes nothing
        var done = imp.ApplyGridDates(src, target);
        Assert.Equal(1, done.Added);
        var rows = All(env, res.StationId);
        Assert.Equal(2, rows.Count);
        Assert.Equal(GridAssignment.NaturalMusicOrigin, rows.Single(r => r.Id != mine.Id).Origin);
        Assert.Equal("", rows.Single(r => r.Id == mine.Id).Origin);
        var again = imp.ApplyGridDates(src, target);   // idempotent
        Assert.Equal(0, again.Added); Assert.Equal(1, again.AlreadyThere); Assert.Equal(2, All(env, res.StationId).Count);

        var noMarker = env.OtherStation("NoMarker", "NMK");
        Assert.Throws<DomainException>(() => imp.ApplyGridDates(src, noMarker));
        Assert.Empty(All(env, noMarker.StationId));
    }

    [Fact]
    public void The_update_with_clocks_reimport_adds_the_dates_of_a_newer_backup_once()
    {
        using var env = new TestEnv(); var imp = new NatMusImporter(env.Db);
        var res = imp.Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        var target = new Tenant(res.StationId, res.StationName, res.GroupId);
        var src = Dated("2017-12-24T00:00:00", "2017-12-26T00:00:00");
        var prev = imp.PreviewUpdate(src, target, new NatMusUpdateOptions { ReimportClocks = true, HistoryDays = 0 });
        Assert.Equal(1, prev.GridDatesNew); Assert.Empty(All(env, res.StationId));
        var r = imp.Update(src, target, new NatMusUpdateOptions { ReimportClocks = true, HistoryDays = 0 });
        Assert.Equal(1, r.GridDatesNew); Assert.Single(All(env, res.StationId));
        Assert.Equal(0, imp.Update(src, target, new NatMusUpdateOptions { ReimportClocks = true, HistoryDays = 0 }).GridDatesNew);
        Assert.Single(All(env, res.StationId));
    }

    [Theory]
    [InlineData("1899-12-30T00:00:00", "1899-12-30T00:00:00", "outside 2000-2100")]
    [InlineData("1990-01-01T00:00:00", "1990-01-02T00:00:00", "outside 2000-2100")]
    [InlineData("2200-01-01T00:00:00", "2200-01-02T00:00:00", "outside 2000-2100")]
    [InlineData("2017-12-26T00:00:00", "2017-12-24T00:00:00", "before the start")]
    [InlineData("2017-01-01T00:00:00", "2018-06-01T00:00:00", "longer than 370 days")]
    public void Bogus_dates_never_become_assignments_and_are_listed_as_left_out(string start, string end, string reason)
    {
        using var env = new TestEnv(); var imp = new NatMusImporter(env.Db);
        var prev = imp.Preview(Dated(start, end), new NatMusOptions(), env.T);
        Assert.Equal(0, prev.GridDates); Assert.Contains(prev.Skipped, x => x.Contains("Christmas") && x.Contains(reason));
        Assert.Empty(All(env, imp.Import(Dated(start, end), env.T, new NatMusOptions()).StationId));
        using var env2 = new TestEnv(); var imp2 = new NatMusImporter(env2.Db);
        var res = imp2.Import(NatMusImporterTests.Synth(), env2.T, new NatMusOptions());
        var target = new Tenant(res.StationId, res.StationName, res.GroupId);
        var p = imp2.PreviewGridDates(Dated(start, end), target);
        Assert.Equal(0, p.SetupsWithDates); Assert.Contains(p.Skipped, x => x.Contains(reason));
        Assert.Empty(imp2.ApplyGridDates(Dated(start, end), target).Lines);
        Assert.Empty(All(env2, res.StationId));
    }

    [Fact]
    public void An_imported_assignment_the_person_removed_is_not_brought_back_by_an_update_or_the_retrofit()
    {
        using var env = new TestEnv(); var imp = new NatMusImporter(env.Db);
        var src = Dated("2030-12-24T00:00:00", "2030-12-26T00:00:00");
        var res = imp.Import(src, env.T, new NatMusOptions());
        var target = new Tenant(res.StationId, res.StationName, res.GroupId);
        var clocks = new ClockService(env.Db);
        clocks.RemoveAssignment(target, Assert.Single(All(env, res.StationId)).Id);
        Assert.Equal(0, imp.Update(src, target, new NatMusUpdateOptions { ReimportClocks = true, HistoryDays = 0 }).GridDatesNew);
        var p = imp.PreviewGridDates(src, target);
        Assert.Equal(0, p.Added); Assert.Contains(p.Lines, l => l.Contains("removed in the app"));
        Assert.Equal(0, imp.ApplyGridDates(src, target).Added);
        Assert.Empty(All(env, res.StationId));
        // the person adding the very same dates by hand is theirs and stays
        var xmas = clocks.ListGrids(target).Single(g => g.Name == "Christmas");
        clocks.AddAssignment(target, xmas.Id, D("2030-12-24"), D("2030-12-26"), false, null);
        Assert.Equal(0, imp.ApplyGridDates(src, target).Added);
        Assert.Equal("", Assert.Single(All(env, res.StationId)).Origin);
    }

    [Fact]
    public void Overlap_warnings_ignore_ranges_that_are_over_and_a_date_check_names_an_assigned_default_grid()
    {
        var past = A("p", "2017-12-24", "2017-12-26"); var past2 = A("q", "2017-12-25", "2017-12-25");
        Assert.Empty(GridAssignments.OverlapWarnings(new[] { past, past2 }, id => id, D("2026-12-30")));
        var yearlyPast = A("y", "2017-12-24", "2017-12-26", yearly: true);
        Assert.NotEmpty(GridAssignments.OverlapWarnings(new[] { yearlyPast, A("z", "2026-12-25", "2026-12-25") }, id => id, D("2026-12-20")));
        using var w = new World();
        w.Clocks.AddAssignment(w.Env.T, w.Normal.Id, D("2026-12-24"), D("2026-12-26"), false, null);
        var ch = w.Clocks.GridFor(w.Env.T, D("2026-12-25"));
        Assert.Equal("Normal", ch.Grid!.Name); Assert.NotNull(ch.Assignment); Assert.Equal("", ch.Note);   // the generate message stays quiet about the default grid
    }

    private sealed record G(string Name, bool Default = false, bool Holiday = false);

    [Fact]
    public void The_grid_dropdown_lists_the_default_first_regular_grids_by_name_and_holidays_last()
    {
        var all = new[] { new G("zeta"), new G("Xmas", Holiday: true), new G("Normal", Default: true), new G("alpha"), new G("Labor Day", Default: true, Holiday: true), new G("Beta") };
        var o = WeekGridEdit.OrderGrids(all, g => g.Name, g => g.Default, g => g.Holiday).Select(g => g.Name).ToList();
        Assert.Equal(new[] { "Normal", "alpha", "Beta", "zeta", "Labor Day", "Xmas" }, o);   // the holiday default stays in the holiday group
        Assert.Equal(new[] { "a", "b" }, WeekGridEdit.OrderGrids(new[] { new G("b"), new G("a") }, g => g.Name, g => g.Default, g => g.Holiday).Select(g => g.Name));   // no default: just by name
        Assert.Equal(new[] { "alpha", "Beta", "zeta" }, WeekGridEdit.OrderClocks(new[] { "zeta", "Beta", "alpha" }, n => n));
    }

    [Fact]
    public void A_new_clock_needs_a_name_no_clock_of_the_station_has_and_can_copy_another()
    {
        using var w = new World();
        Assert.NotNull(ClockService.CheckNewClockName(new[] { "Normal clock" }, "  "));
        Assert.Contains("already exists", ClockService.CheckNewClockName(new[] { "Normal clock" }, " normal CLOCK "));
        Assert.Null(ClockService.CheckNewClockName(new[] { "Normal clock" }, "Other"));
        Assert.Throws<DomainException>(() => w.Clocks.AddClock(w.Env.T, "xmas CLOCK"));
        var empty = w.Clocks.AddClock(w.Env.T, " Fresh ");
        Assert.Equal("Fresh", empty.Name); Assert.Empty(empty.Positions);
        var copy = w.Clocks.AddClock(w.Env.T, "Xmas copy", w.B.Id);
        Assert.Equal(2, copy.Positions.Count); Assert.NotEqual(w.B.Id, copy.Id);
        Assert.Equal(2, w.Clocks.ListClocks(w.Env.T).Count(c => c.Id == copy.Id || c.Id == empty.Id));
        var other = w.Env.OtherStation("Other", "OTH");
        Assert.Throws<NotFoundException>(() => w.Clocks.AddClock(other, "Stolen", w.B.Id));   // another station's clock cannot be copied
        Assert.Equal("Fresh", w.Clocks.AddClock(other, "Fresh").Name);   // names are per station
    }
}
