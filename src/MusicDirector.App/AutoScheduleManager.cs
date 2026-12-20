using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>
/// Runs automatic scheduling while the program is open: once a day, at the chosen time, it schedules the next days that have no log yet
/// (see <see cref="AutoScheduler"/>). A day that a person has already scheduled is never touched. If the program was not open at the time it can
/// catch up when it next starts (an option), with the same rule.
/// </summary>
public sealed class AutoScheduleManager : IDisposable
{
    private readonly AppState _state;
    private readonly Func<bool> _allowed;     // false while the licence gate is up
    private readonly CancellationTokenSource _cts = new();
    private System.Threading.Timer? _timer;
    private int _running;
    private bool _disposed;

    public AutoScheduleManager(AppState state, Func<bool> allowed) { _state = state; _allowed = allowed; }

    public event Action? Changed;
    /// <summary>Raised with a one-line result after a run.</summary>
    public event Action<string>? Finished;
    public bool Busy => _running == 1;

    public static bool TryParseTime(string? text, out TimeOnly time)
        => TimeOnly.TryParseExact((text ?? "").Trim(), new[] { "HH:mm", "H:mm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out time);

    public void Start() => _timer = new System.Threading.Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(30));

    private AutoScheduler Scheduler() => new(_state.Schedule, () =>
    {
        var list = new List<Tenant>();
        foreach (var s in _state.Stations.ListStations())
        {
            if (!s.Station.IsActive || !s.ChainActive || s.GroupId is null) continue;
            if (_state.Stations.TenantFor(s.Station.Id) is { } t) list.Add(t);
        }
        return list;
    });

    private async Task TickAsync()
    {
        try { await CheckAsync(DateTime.Now); } catch { /* the next tick tries again; a failed run is reported by RunAsync */ }
    }

    /// <summary>Is it time (and not done today)? The day counts as done only when a run has finished, so a program closed in the middle of a run tries again when it next starts.</summary>
    public async Task CheckAsync(DateTime now)
    {
        var p = _state.Preferences;
        if (_disposed || !p.AutoScheduleEnabled || !_allowed() || Busy || _state.Schedule is null) return;
        if (!TryParseTime(p.AutoScheduleTime, out var at)) return;
        var today = DateOnly.FromDateTime(now); var key = today.ToString("yyyy-MM-dd");
        if (!AutoScheduler.RunsOn(p.AutoScheduleWeekdays, now.DayOfWeek)) return;   // not a day it runs on
        if (p.AutoScheduleLastRun == key) return;
        var due = today.ToDateTime(at);
        if (now < due) return;
        bool missed = now - due > TimeSpan.FromMinutes(15);   // full date and time, so a time near midnight does not wrap
        if (missed && !p.AutoScheduleCatchUp)
        {
            p.AutoScheduleLastRun = key;
            p.AutoScheduleLastResult = $"{now:ddd d MMM HH:mm}: the program was not open at {at:HH:mm}, so nothing was scheduled today.";
            _state.SavePrefs(); Changed?.Invoke();
            return;
        }
        var (completed, _) = await RunCoreAsync(today, missed ? "catch-up" : "scheduled");
        if (completed) { p.AutoScheduleLastRun = key; _state.SavePrefs(); }
    }

    /// <summary>Run now (also used by the "Run now" button). Days that already have a log are skipped, exactly as at the set time.</summary>
    public async Task<string> RunAsync(DateOnly? today = null, string how = "manual") => (await RunCoreAsync(today, how)).Line;

    private async Task<(bool Completed, string Line)> RunCoreAsync(DateOnly? today, string how)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return (false, "Already running.");
        Changed?.Invoke();
        string line; bool completed = true;
        try
        {
            var outcomes = await Scheduler().RunAsync(today ?? DateOnly.FromDateTime(DateTime.Today), _state.Preferences.AutoScheduleDays, _cts.Token);
            line = $"{DateTime.Now:ddd d MMM HH:mm} ({how}): " + AutoScheduler.Summarize(outcomes) + ".";
        }
        catch (OperationCanceledException) { Interlocked.Exchange(ref _running, 0); return (false, "Stopped."); }   // the program is closing
        catch (Exception e) { line = $"{DateTime.Now:ddd d MMM HH:mm} ({how}): failed: {e.Message}"; completed = false; }
        finally { Interlocked.Exchange(ref _running, 0); }
        _state.Preferences.AutoScheduleLastResult = line;
        _state.SavePrefs();
        Changed?.Invoke(); Finished?.Invoke(line);
        return (completed, line);
    }

    public void Dispose() { _disposed = true; try { _cts.Cancel(); } catch { } _timer?.Dispose(); }
}
