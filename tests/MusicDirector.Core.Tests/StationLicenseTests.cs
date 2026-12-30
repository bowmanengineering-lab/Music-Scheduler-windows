using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>A station counts as licensed when its group has no limit, or its place among the group's stations (oldest first) is within the limit. An unlicensed
/// station can be imported, browsed and edited, but not scheduled, printed or exported.</summary>
public class StationLicenseTests
{
    private static void SetLimit(TestEnv env, string groupId, int? limit)
    {
        using var c = env.Db.Open();
        Db.Execute(c, "UPDATE broadcast_groups SET licensed_stations = @n WHERE id = @g", new { n = limit, g = groupId });
    }

    private static bool Licensed(TestEnv env, string stationId) => StationService.IsStationLicensed(env.Db, stationId);

    private static ScheduleService Svc(TestEnv env) => new(env.Db, new SettingsService(env.Db));

    /// <summary>A station with a clock and enough songs to schedule a day, in the group of the test station.</summary>
    private static (Tenant T, Clock Clk) Ready(TestEnv env, Tenant? station = null)
    {
        var t = station ?? env.T;
        var cat = env.Cat("MUS" + Guid.NewGuid().ToString("N")[..3], 0, 60);
        for (int i = 0; i < 30; i++) env.Song(cat, env.Artist("a" + Guid.NewGuid().ToString("N")[..6]), "s" + i);
        return (t, env.Clock(new[] { ("music", (Category?)cat, 0) }, station: t));
    }

    [Fact]
    public void A_group_without_a_limit_licenses_every_station()
    {
        using var env = new TestEnv();
        var other = env.OtherStation("Two", "TWO");
        Assert.True(Licensed(env, env.T.StationId)); Assert.True(Licensed(env, other.StationId));
    }

    [Fact]
    public void Licenses_go_to_the_oldest_stations_first_and_a_higher_limit_lifts_the_gate_at_once()
    {
        using var env = new TestEnv();
        var second = env.OtherStation("Aardvark FM", "AAR");      // sorts first by name, but was made second
        var third = env.OtherStation("Zed", "ZED");
        SetLimit(env, env.T.GroupId, 1);
        Assert.True(Licensed(env, env.T.StationId)); Assert.False(Licensed(env, second.StationId)); Assert.False(Licensed(env, third.StationId));
        SetLimit(env, env.T.GroupId, 2);
        Assert.True(Licensed(env, second.StationId)); Assert.False(Licensed(env, third.StationId));
        SetLimit(env, env.T.GroupId, 0);
        Assert.False(Licensed(env, env.T.StationId));
        SetLimit(env, env.T.GroupId, null);                          // back to unlimited
        Assert.True(Licensed(env, third.StationId));
        Assert.True(new StationService(env.Db).IsStationLicensed(third.StationId));
    }

    [Fact]
    public void The_count_is_per_group()
    {
        using var env = new TestEnv();
        var svc = new StationService(env.Db);
        var g2 = svc.CreateGroup("Other group", "OG");
        var st2 = svc.CreateStation("Elsewhere", "ELS", g2.Id);
        SetLimit(env, env.T.GroupId, 0);                              // the first group has no license; the second is unlimited
        Assert.False(Licensed(env, env.T.StationId)); Assert.True(Licensed(env, st2.Id));
        SetLimit(env, g2.Id, 1);
        Assert.True(Licensed(env, st2.Id));                           // first of its own group
    }

    [Fact]
    public void The_importer_makes_an_unlicensed_station_in_a_group_that_is_not_unlimited_and_does_not_throw()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        Assert.False(res.Licensed);
        Assert.Contains("It cannot be scheduled until it is licensed; a license check was requested.", res.Message);
        using var c = env.Db.Open();
        var group = Db.QueryOne<BroadcastGroup>(c, "SELECT * FROM broadcast_groups WHERE id = @g", new { g = res.GroupId })!;
        Assert.Equal(0, group.LicensedStations);                      // not NULL (= unlimited)
        Assert.False(group.LicenseManual);
        Assert.False(StationService.IsStationLicensed(c, res.StationId));
        Assert.True(StationService.IsStationLicensed(c, env.T.StationId));   // the existing station is untouched
        // the same through the admin's way of giving a license: one licensed station in the group (typed by hand, saved through the group form)
        group.LicensedStations = 1; group.LicenseManual = true;
        new StationService(env.Db).UpdateGroup(group);
        Assert.True(StationService.IsStationLicensed(c, res.StationId));
    }

    [Fact]
    public void Sharing_a_full_group_still_imports_and_the_new_station_is_the_unlicensed_one()
    {
        using var env = new TestEnv();
        SetLimit(env, env.T.GroupId, 1);                               // full: the one station uses it
        Assert.Throws<DomainException>(() => new StationService(env.Db).CreateStation("Plain", "PLN", env.T.GroupId));   // an ordinary new station is refused...
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions { OwnLibrary = false });   // ...an import is not, but it is not licensed
        Assert.False(res.Licensed);
        Assert.True(Licensed(env, env.T.StationId));
        SetLimit(env, env.T.GroupId, 2);
        Assert.True(Licensed(env, res.StationId));
    }

    [Fact]
    public async Task An_unlicensed_station_cannot_be_scheduled_but_its_licensed_sibling_can()
    {
        using var env = new TestEnv();
        var second = env.OtherStation("Second", "SEC");
        var (_, clk1) = Ready(env); var (_, clk2) = Ready(env, second);
        SetLimit(env, env.T.GroupId, 1);                               // the test station is licensed, "Second" is not
        var svc = Svc(env);
        var req = new ScheduleService.GenerateRequest { ScheduleDate = TestEnv.Day, EndDate = TestEnv.Day };
        var ex = await Assert.ThrowsAsync<DomainException>(() => svc.GenerateAsync(second, req, null, null, CancellationToken.None));
        Assert.Equal(StationService.NotLicensedMessage, ex.Message);
        Assert.Contains("needs a license", ex.Message);
        Assert.Throws<DomainException>(() => Engine.GenerateDay(env.Db, second, TestEnv.Day, clk2.Id));
        Assert.Throws<DomainException>(() => env.Gen(clk2, station: second));
        Assert.False(svc.IsLicensed(second)); Assert.True(svc.IsLicensed(env.T));
        Assert.Empty(svc.ListLogs(second));

        var ok = Assert.Single(await svc.GenerateAsync(env.T, req, null, null, CancellationToken.None));          // the licensed sibling schedules as before
        Assert.Equal("created", ok.Status);

        SetLimit(env, env.T.GroupId, 2);                               // raising the count lifts the gate: nothing cached
        var now = Assert.Single(await svc.GenerateAsync(second, req, null, null, CancellationToken.None));
        Assert.Equal("created", now.Status);
        Assert.Single(svc.ListLogs(second));
    }

    [Fact]
    public void Filling_an_existing_log_of_an_unlicensed_station_is_refused()
    {
        using var env = new TestEnv();
        var (_, clk) = Ready(env);
        var log = env.Gen(clk).Log!;                                   // made while it was licensed
        var svc = Svc(env);
        SetLimit(env, env.T.GroupId, 0);
        Assert.Throws<DomainException>(() => svc.FillBestFit(env.T, log.Id));
        Assert.Throws<DomainException>(() => svc.ScheduleMusic(env.T, log.Id));
        Assert.Throws<DomainException>(() => Engine.FillMusicSlots(env.Db, env.T, log));
        SetLimit(env, env.T.GroupId, 1);
        svc.ScheduleMusic(env.T, log.Id);                              // and it works again
    }

    [Fact]
    public async Task The_automatic_scheduler_skips_an_unlicensed_station_with_the_message()
    {
        using var env = new TestEnv();
        var second = env.OtherStation("Second", "SEC");
        Ready(env); Ready(env, second);
        SetLimit(env, env.T.GroupId, 1);
        var svc = Svc(env);
        var outcomes = await new AutoScheduler(svc, () => new List<Tenant> { second, env.T }).RunAsync(TestEnv.Day.AddDays(-1), 1);
        var skipped = Assert.Single(outcomes, o => o.Station == "Second");
        Assert.Equal("skipped", skipped.Status); Assert.Equal(StationService.NotLicensedMessage, skipped.Message);
        Assert.Equal("created", Assert.Single(outcomes, o => o.Station == env.T.StationName).Status);
        Assert.Empty(svc.ListLogs(second));
    }

    [Fact]
    public void Printing_and_exporting_are_refused_for_an_unlicensed_station_and_work_again_when_licensed()
    {
        using var env = new TestEnv();
        var (_, clk) = Ready(env);
        var dir = Path.Combine(env.Dir, "exports"); Directory.CreateDirectory(dir);
        var sep = Path.DirectorySeparatorChar.ToString();
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = dir + sep, Export2Format = "print_html", Export2OutputPath = dir + sep });
        var svc = new ScheduleService(env.Db, settings);
        var log = env.Gen(clk).Log!;
        Assert.All(svc.AutoExport(env.T, log.Id), r => Assert.True(r.Ok, r.Error));
        foreach (var f in Directory.GetFiles(dir)) File.Delete(f);

        SetLimit(env, env.T.GroupId, 0);                               // no license now
        Assert.Equal(StationService.NotLicensedMessage, Assert.Throws<DomainException>(() => svc.ExportLog(env.T, log.Id)).Message);
        Assert.Throws<DomainException>(() => svc.PrintHtml(env.T, log.Id));
        Assert.Throws<DomainException>(() => svc.PrintHtmlMany(env.T, new[] { log.Id }));
        var outcomes = svc.AutoExport(env.T, log.Id);                  // reported like any export failure, never thrown
        Assert.Equal(2, outcomes.Count);
        Assert.All(outcomes, o => { Assert.False(o.Ok); Assert.Equal(StationService.NotLicensedMessage, o.Error); });
        Assert.Empty(Directory.GetFiles(dir));                         // nothing was written

        SetLimit(env, env.T.GroupId, 1);                               // the license check passes: the gate is gone
        var written = svc.ExportLog(env.T, log.Id);
        Assert.True(File.Exists(written));
        Assert.Contains("<", svc.PrintHtml(env.T, log.Id));
        Assert.Contains("<", svc.PrintHtmlMany(env.T, new[] { log.Id, log.Id }));
        Assert.All(svc.AutoExport(env.T, log.Id), r => Assert.True(r.Ok, r.Error));
    }

    [Fact]
    public void As_played_reconcile_is_refused_for_an_unlicensed_station()
    {
        using var env = new TestEnv();
        var (_, clk) = Ready(env);
        env.Gen(clk);
        var asPlayed = new AsPlayedService(env.Db, new SettingsService(env.Db));
        SetLimit(env, env.T.GroupId, 0);
        var rows = new[] { new AirRow(TestEnv.Day.ToDateTime(new TimeOnly(0, 0)), "x", "y") };
        Assert.Throws<DomainException>(() => asPlayed.Plan(env.T, TestEnv.Day, rows));
        Assert.Throws<DomainException>(() => asPlayed.PlanFromFile(env.T, TestEnv.Day, Path.Combine(env.Dir, "none.csv")));
        SetLimit(env, env.T.GroupId, 1);
        Assert.NotNull(asPlayed.Plan(env.T, TestEnv.Day, rows));
    }

    [Fact]
    public void An_unlicensed_station_can_still_be_browsed_and_edited_and_its_library_used()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        var t = new StationService(env.Db).TenantFor(res.StationId)!;          // it can be selected
        Assert.NotNull(t);
        var clocks = new ClockService(env.Db);
        Assert.NotEmpty(clocks.ListClocks(t));                                  // browsing the clocks
        var c = clocks.CreateClock(t, "New clock", "");                         // editing
        Assert.Equal(t.StationId, c.StationId);
        var lib = new LibraryService(env.Db);
        Assert.NotEmpty(lib.ListSongs(t)); Assert.NotEmpty(lib.ListCategories(t));
        Assert.Empty(Svc(env).ListLogs(t));                                     // viewing logs
    }
}
