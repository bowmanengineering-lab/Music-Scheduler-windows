namespace MusicDirector.Core.Services;

public sealed record AutoScheduleOutcome(string Station, DateOnly Date, string Status, string Message);

/// <summary>
/// Unattended scheduling: for each station, the next days (starting tomorrow) that have no log yet are scheduled the normal way (the week grid, or the first clock),
/// and exported as set in Settings. A day that already has a log is never touched: that is what a person scheduled (or an earlier automatic run made).
/// </summary>
public sealed class AutoScheduler
{
    private readonly ScheduleService _schedule;
    private readonly Func<List<Tenant>> _tenants;

    public AutoScheduler(ScheduleService schedule, Func<List<Tenant>> tenants) { _schedule = schedule; _tenants = tenants; }

    /// <param name="today">The date it is now; the first day looked at is tomorrow.</param>
    /// <param name="daysAhead">How many days from tomorrow on (1 = tomorrow only).</param>
    public async Task<List<AutoScheduleOutcome>> RunAsync(DateOnly today, int daysAhead, CancellationToken ct = default)
    {
        var outcomes = new List<AutoScheduleOutcome>();
        daysAhead = Math.Clamp(daysAhead, 1, 31);
        foreach (var t in _tenants())
        {
            ct.ThrowIfCancellationRequested();
            HashSet<DateOnly> have;
            try
            {
                if (!_schedule.IsLicensed(t)) { outcomes.Add(new(t.StationName, today, "skipped", StationService.NotLicensedMessage)); continue; }   // read inside the try: a database error costs this station only
                have = _schedule.ListLogs(t).Select(l => l.ScheduleDate).ToHashSet();
            }
            catch (Exception e) { outcomes.Add(new(t.StationName, today, "error", e.Message)); continue; }
            for (int i = 1; i <= daysAhead; i++)
            {
                var d = today.AddDays(i);
                if (have.Contains(d)) { outcomes.Add(new(t.StationName, d, "skipped", "already scheduled")); continue; }
                try
                {
                    var res = (await _schedule.GenerateAsync(t, new ScheduleService.GenerateRequest { ScheduleDate = d, EndDate = d, CreateOnly = true }, null, null, ct)).FirstOrDefault();
                    if (res is null) outcomes.Add(new(t.StationName, d, "error", "nothing was generated"));
                    else if (res.Status == "created")
                    {
                        var exportProblems = res.Exports.Where(x => !x.Ok).Select(x => $"{x.Format}: {x.Error}").ToList();
                        // a day must not be left looking "done" when it is not: an empty log, or one whose export failed, is removed (it is the log this run just made)
                        // so that the next run tries the day again
                        if (res.LogId is not null && (res.Songs.Count == 0 || exportProblems.Count > 0))
                        {
                            try { _schedule.DeleteLog(t, res.LogId); } catch { /* left as it is; reported below */ }
                            outcomes.Add(new(t.StationName, d, "error", res.Songs.Count == 0
                                ? "no songs could be scheduled (check the clocks and the library); the empty log was not kept"
                                : "the export failed (" + string.Join(" | ", exportProblems) + "); the log was removed so the day is tried again at the next run"));
                            continue;
                        }
                        outcomes.Add(new(t.StationName, d, "created",
                            (res.Songs.Count + " songs") + (res.Unscheduled > 0 ? $", {res.Unscheduled} unscheduled" : "") + (res.BestFit > 0 ? $", {res.BestFit} filled by best fit" + (res.BestFitBroken > 0 ? $" ({res.BestFitBroken} still break a rule)" : "") : "") + (exportProblems.Count > 0 ? "; export problem: " + string.Join(" | ", exportProblems) : "")));
                    }
                    else if (res.Status == "skipped") outcomes.Add(new(t.StationName, d, "skipped", res.Message));
                    else outcomes.Add(new(t.StationName, d, "error", res.Error ?? "failed"));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception e) { outcomes.Add(new(t.StationName, d, "error", e.Message)); }
            }
        }
        return outcomes;
    }

    /// <summary>One line for the status display.</summary>
    /// <summary>Does the weekday mask (bit n = DayOfWeek n) include this day? A mask with no day set is treated as every day so a bad value never silently stops the schedule.</summary>
    public static bool RunsOn(int mask, DayOfWeek day) => (mask & 127) == 0 || (mask & (1 << (int)day)) != 0;

    public static string Summarize(IReadOnlyList<AutoScheduleOutcome> o)
    {
        if (o.Count == 0) return "no stations to schedule";
        int created = o.Count(x => x.Status == "created"), skipped = o.Count(x => x.Status == "skipped"), errors = o.Count(x => x.Status == "error");
        var parts = new List<string> { $"{created} day{(created == 1 ? "" : "s")} scheduled" };
        if (skipped > 0) parts.Add($"{skipped} already had a log");
        if (errors > 0) parts.Add($"{errors} failed ({string.Join("; ", o.Where(x => x.Status == "error").Take(3).Select(x => $"{x.Station} {x.Date:MMM d}: {x.Message}"))})");
        var unsched = o.Where(x => x.Status == "created" && x.Message.Contains("unscheduled")).ToList();
        if (unsched.Count > 0) parts.Add("some positions could not be filled: " + string.Join("; ", unsched.Take(3).Select(x => $"{x.Station} {x.Date:MMM d} ({x.Message})")));
        return string.Join(", ", parts);
    }
}
