using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class AutoSchedulerTests
{
    [Fact]
    public async Task OnlyDaysWithoutALogAreScheduled_AndADayAPersonScheduledIsNeverTouched()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 30; i++) env.Song(mus, env.Artist("art" + i), "song " + i);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var today = TestEnv.Day.AddDays(-1);              // tomorrow is TestEnv.Day
        var human = env.Gen(clk, TestEnv.Day.AddDays(1)).Log!;   // a person scheduled the day after tomorrow
        var humanEntriesBefore = env.Entries(human.Id).Select(e => (e.Id, e.SongId)).ToList();

        var auto = new AutoScheduler(svc, () => new List<Tenant> { env.T });
        var outcomes = await auto.RunAsync(today, 3);
        Assert.Equal(3, outcomes.Count);
        Assert.Equal("created", outcomes.Single(o => o.Date == TestEnv.Day).Status);
        Assert.Equal("skipped", outcomes.Single(o => o.Date == TestEnv.Day.AddDays(1)).Status);   // already had a log
        Assert.Equal("created", outcomes.Single(o => o.Date == TestEnv.Day.AddDays(2)).Status);
        Assert.Equal(3, svc.ListLogs(env.T).Count);
        Assert.Equal(humanEntriesBefore, env.Entries(human.Id).Select(e => (e.Id, e.SongId)).ToList());   // untouched

        // a second run finds everything done: nothing is created again
        var again = await auto.RunAsync(today, 3);
        Assert.All(again, o => Assert.Equal("skipped", o.Status));
        Assert.Equal(3, svc.ListLogs(env.T).Count);
        Assert.Contains("3 already had a log", AutoScheduler.Summarize(again));
    }

    [Fact]
    public async Task AStationWithNoClockIsReportedAndTheRunCarriesOn()
    {
        using var env = new TestEnv();
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var outcomes = await new AutoScheduler(svc, () => new List<Tenant> { env.T }).RunAsync(TestEnv.Day.AddDays(-1), 1);
        var o = Assert.Single(outcomes);
        Assert.Equal("error", o.Status); Assert.Contains("clock", o.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ADayThatCannotBeFilledIsNotLeftAsAnEmptyLog_SoTheNextRunTriesAgain()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0) });   // a clock but no songs at all
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var o = Assert.Single(await new AutoScheduler(svc, () => new List<Tenant> { env.T }).RunAsync(TestEnv.Day.AddDays(-1), 1));
        Assert.Equal("error", o.Status); Assert.Contains("no songs", o.Message);
        Assert.Empty(svc.ListLogs(env.T));
    }

    [Fact]
    public async Task CreateOnlyNeverExtendsOrReExportsADayThatAlreadyHasALog()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 30; i++) env.Song(mus, env.Artist("art" + i), "song " + i);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var log = env.Gen(clk, TestEnv.Day).Log!;
        var before = env.Entries(log.Id).Select(e => (e.Id, e.SongId)).ToList();
        using (var c = env.Db.Open()) MusicDirector.Core.Data.Db.Execute(c, "UPDATE schedule_entries SET song_id = NULL WHERE log_id = @l AND position = 3", new { l = log.Id });   // a person cleared a slot
        var cleared = env.Entries(log.Id).Select(e => (e.Id, e.SongId)).ToList();
        var res = (await svc.GenerateAsync(env.T, new ScheduleService.GenerateRequest { ScheduleDate = TestEnv.Day, EndDate = TestEnv.Day, CreateOnly = true }, null, null, default)).Single();
        Assert.Equal("skipped", res.Status);
        Assert.Equal(cleared, env.Entries(log.Id).Select(e => (e.Id, e.SongId)).ToList());   // the cleared slot was not refilled
    }

    [Fact]
    public async Task AutomaticRunsNeverBreakAHardRuleToFillAPosition_TheyLeaveItEmptyAndSayWhy()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        var one = env.Artist("only");
        for (int i = 0; i < 3; i++) env.Song(mus, one, "song " + i);   // a three-song library for a clock that needs more plays than that
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0), ("music", (Category?)mus, 0), ("music", (Category?)mus, 0), ("music", (Category?)mus, 0), ("music", (Category?)mus, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var plain = (await svc.GenerateAsync(env.T, new ScheduleService.GenerateRequest { ScheduleDate = TestEnv.Day, EndDate = TestEnv.Day, CreateOnly = true }, null, null, default)).Single();
        Assert.True(plain.Unscheduled > 0, "the setup must leave positions empty without best fit");
        var auto = (await new AutoScheduler(svc, () => new List<Tenant> { env.T }).RunAsync(TestEnv.Day.AddDays(-2), 1)).Single();
        Assert.Equal("created", auto.Status);
        var log = svc.ListLogs(env.T).Single(l => l.ScheduleDate == TestEnv.Day.AddDays(-1));
        Assert.NotEmpty(svc.Unscheduled(env.T, log.Id));              // what the rules forbid stays empty
        Assert.DoesNotContain("best fit", auto.Message);
        var rep = svc.AuditLog(env.T, log.Id);
        Assert.Equal(0, rep.Count("HARD-VIOLATION") + rep.Count("BEST-FIT-BREAKS"));   // and nothing hard was broken to fill it
        Assert.Empty(rep.Disagreements);
    }

    [Fact]
    public void ALogKnowsWhichClockEachPositionCameFrom()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 10; i++) env.Song(mus, env.Artist("a" + i), "s" + i);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0) }, name: "Morning Drive");
        var log = env.Gen(clk, TestEnv.Day).Log!;
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var (names, byEntry, main) = svc.LogClocks(env.T, log.Id);
        Assert.Equal(clk.Id, main);
        Assert.Equal("Morning Drive", names[clk.Id]);
        Assert.NotEmpty(byEntry);
        Assert.All(byEntry.Values, v => Assert.Equal(clk.Id, v));
    }

    [Fact]
    public void SeveralLogsPrintAsOneDocumentWithAPageBreakBetweenDays()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 20; i++) env.Song(mus, env.Artist("a" + i), "s" + i);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var a = env.Gen(clk, TestEnv.Day).Log!; var b = env.Gen(clk, TestEnv.Day.AddDays(1)).Log!;
        var html = svc.PrintHtmlMany(env.T, new[] { a.Id, b.Id });
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(html, "<body>").Count);
        Assert.Contains("page-break-before", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "Generated by Music Director").Count);   // both days are in it
    }

    [Fact]
    public void UnschedulingADayTakesEveryLaterDayWithIt_NeverOneInTheMiddle()
    {
        using var env = new TestEnv();
        var mus = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 40; i++) env.Song(mus, env.Artist("a" + i), "s" + i);
        var clk = env.Clock(new[] { ("music", (Category?)mus, 0), ("music", (Category?)mus, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var d0 = TestEnv.Day;
        foreach (var n in new[] { 0, 1, 2, 3 }) env.Gen(clk, d0.AddDays(n));
        Assert.Equal(4, svc.ListLogs(env.T).Count);
        Assert.Equal(new[] { d0.AddDays(1), d0.AddDays(2), d0.AddDays(3) }, svc.LogsFrom(env.T, d0.AddDays(1)).Select(l => l.ScheduleDate).ToArray());

        var done = svc.UnscheduleFrom(env.T, d0.AddDays(2));   // the middle of the run: day 2 and 3 both go
        Assert.Equal(new[] { d0.AddDays(3), d0.AddDays(2) }, done);   // newest first, so an interruption leaves an unbroken run
        Assert.Equal(new[] { d0, d0.AddDays(1) }, svc.ListLogs(env.T).Select(l => l.ScheduleDate).OrderBy(x => x).ToArray());

        Assert.Single(svc.UnscheduleFrom(env.T, d0.AddDays(1)));   // the last day alone
        Assert.Single(svc.ListLogs(env.T));
    }

    [Fact]
    public void TheWeekdayMaskPicksTheDaysItRunsOn()
    {
        int weekdays = (1 << (int)DayOfWeek.Monday) | (1 << (int)DayOfWeek.Friday);
        Assert.True(AutoScheduler.RunsOn(weekdays, DayOfWeek.Friday));
        Assert.False(AutoScheduler.RunsOn(weekdays, DayOfWeek.Sunday));
        Assert.True(AutoScheduler.RunsOn(127, DayOfWeek.Sunday));
        Assert.True(AutoScheduler.RunsOn(0, DayOfWeek.Wednesday));   // an empty mask never stops the schedule
    }

    [Theory]
    [InlineData("02:00", true)] [InlineData("2:05", true)] [InlineData("23:59", true)] [InlineData("24:00", false)] [InlineData("7pm", false)] [InlineData("", false)]
    public void TheTimeIsHHMM(string text, bool ok)
    {
        // the parser lives with the App's manager; the same format is used here to keep the rule in a test
        Assert.Equal(ok, TimeOnly.TryParseExact(text, new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _));
    }
}
