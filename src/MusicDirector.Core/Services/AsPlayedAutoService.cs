using System.Globalization;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Services;

/// <summary>
/// Reconciles by itself, once a day, while the program is open and the setting is on: from the set time (09:00 by default) it reconciles the file dated TODAY (or yesterday, a setting; the automation names its export for the day it is made, covering the previous 24 hours)
/// once the automation has finished writing it (see <see cref="AsPlayedService.Decide"/>). It looks again every minute until it has
/// done that day or the day ends; a program that was closed at the set time does it at its next start. A plan the sanity guard distrusts is never
/// applied automatically. A person's own calls are never overwritten, and it takes the service's lock, so it never runs at the same time as a
/// reconcile started by hand. It never throws: a missing file, a bad path template or an unreadable file is recorded in <see cref="LastError"/>.
/// </summary>
public sealed class AsPlayedAutoService : IDisposable
{
    private readonly Func<AsPlayedService?> _service;
    private readonly Func<Tenant?> _tenant;
    private readonly Func<bool> _allowed;     // false while the licence gate is up or licensing is off (smoke runs)
    private System.Threading.Timer? _timer;
    private int _running;
    private bool _disposed;

    public AsPlayedAutoService(Func<AsPlayedService?> service, Func<Tenant?> tenant, Func<bool> allowed)
    { _service = service; _tenant = tenant; _allowed = allowed; }

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public DateTime? LastRun { get; private set; }
    public string LastSummary { get; private set; } = "";
    public string? LastError { get; private set; }
    public event Action? Changed;
    public bool Busy => _running == 1;

    public void Start() => _timer = new System.Threading.Timer(_ => Tick(), null, TimeSpan.FromSeconds(30), Interval);

    private void Tick()
    {
        try { if (_tenant() is { } t) Cycle(t, DateTime.Now); } catch { /* the next tick tries again */ }
    }

    /// <summary>Kept for callers that changed the settings; there is nothing cached any more.</summary>
    public void Forget() { }

    /// <summary>One look: is it time, and is the day's file ready? Returns what it did (empty when nothing was done).</summary>
    public string Cycle(Tenant t, DateTime now)
    {
        if (_disposed || !_allowed()) return "";
        if (Interlocked.Exchange(ref _running, 1) == 1) return "";
        string summary = ""; string? error = null; bool ran = false;
        void Report(string? msg) { if (msg is not null && msg != LastError) { LastError = msg; Changed?.Invoke(); } }
        try
        {
            var svc = _service();
            if (svc is null) return "";
            AppSettings settings;
            try { settings = svc.Settings.Get(); } catch (Exception e) { LastError = e.Message; return ""; }
            if (!settings.AsPlayedAuto) return "";
            if (!TimeOnly.TryParseExact((settings.AsPlayedTime ?? "09:00").Trim(), new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            { Report("The daily time in Settings is not a valid HH:mm."); return ""; }
            var yesterday = AsPlayedService.TargetDate(now, settings.AsPlayedDayOffset);   // the file's date
            var last = SettingsService.AsPlayedLastRunFor(settings.AsPlayedLastRun, t.StationId);
            if (AsPlayedService.Decide(now, at, settings.AsPlayedDayOffset, last, true, null) is AutoDecision.AlreadyDone or AutoDecision.NotYet) return "";   // cheap: nothing to look at yet
            var rp = svc.ResolvePath(t, yesterday);
            if (rp.Path is null) { Report(rp.Problem); return ""; }
            FileInfo fi;
            try { fi = new FileInfo(rp.Path); } catch (Exception e) { Report(e.Message); return ""; }
            var decision = AsPlayedService.Decide(now, at, settings.AsPlayedDayOffset, last, fi.Exists, fi.Exists ? fi.LastWriteTime : null);
            if (decision == AutoDecision.FileMissing) { Report($"No as-played file for {yesterday:yyyy-MM-dd} yet ({rp.Path})."); return ""; }
            if (decision == AutoDecision.FileTooFresh) { Report($"The as-played file for {yesterday:yyyy-MM-dd} was written to a moment ago; waiting for the automation to finish."); return ""; }
            if (decision != AutoDecision.Run) return "";
            var (ok, text) = ReconcileDay(svc, t, yesterday, rp.Path);
            if (!ok) { Report(text); return ""; }
            ran = true; summary = text;
        }
        catch (Exception e) { error = e.Message; }
        finally { Interlocked.Exchange(ref _running, 0); }
        if (error is not null) { LastError = error; Changed?.Invoke(); }
        if (ran) { LastError = null; LastRun = now; LastSummary = summary; Changed?.Invoke(); }
        return summary;
    }

    /// <summary>One day through the guard, as the daily run does it: plan, refuse a suspicious plan, apply, remember the day. Takes the service's lock, so it
    /// never overlaps a reconcile by hand.</summary>
    private static (bool Ok, string Text) ReconcileDay(AsPlayedService svc, Tenant t, DateOnly day, string path)
    {
        lock (svc.Gate)
        {
            var plan = svc.PlanFromFile(t, day, path);
            if (plan.Suspicious is { } why) return (false, $"{day:yyyy-MM-dd}: not applied. {why}");
            var r = svc.Apply(plan);
            svc.Settings.SetAsPlayedLastRun(t.StationId, day);
            return (true, $"{day:yyyy-MM-dd}: {r.Played} aired ({r.Moved} moved), {r.Missed} did not air, {r.ExtrasAdded} unscheduled plays recorded, {plan.Uncertain.Count()} left uncertain");
        }
    }

    /// <summary>"Reconcile now": the daily run's path (the same file, today's or yesterday's as configured, the same guard) without waiting for the set time or
    /// for the file to settle. Works whether or not the daily run is switched on. Returns the result or the reason it did nothing.</summary>
    public (bool Ok, string Text) RunNow(Tenant t, DateTime now)
    {
        try
        {
            var svc = _service();
            if (svc is null) return (false, "Not available.");
            if (!_allowed()) return (false, "Not available while the licence check is pending.");
            var yesterday = AsPlayedService.TargetDate(now, svc.Settings.Get().AsPlayedDayOffset);
            var rp = svc.ResolvePath(t, yesterday);
            if (rp.Path is null) return Done(false, rp.Problem ?? "The path is not usable.");
            if (!File.Exists(rp.Path)) return Done(false, $"No as-played file for {yesterday:yyyy-MM-dd} ({rp.Path}).");
            var (ok, text) = ReconcileDay(svc, t, yesterday, rp.Path);
            return Done(ok, text, now);
        }
        catch (Exception e) { return Done(false, e.Message); }

        (bool, string) Done(bool ok, string text, DateTime? at = null)
        {
            if (ok) { LastError = null; LastRun = at; LastSummary = text; } else LastError = text;
            Changed?.Invoke();
            return (ok, text);
        }
    }

    public void Dispose() { _disposed = true; _timer?.Dispose(); }
}
