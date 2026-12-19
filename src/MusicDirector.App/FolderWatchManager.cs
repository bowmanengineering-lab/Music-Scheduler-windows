using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>Runs the watched folders while the program is open: file-system watchers on each enabled category's folder (a new file starts a scan
/// a few seconds later), a scan every minute (a network drive does not always send change events), and one shortly after start-up for anything
/// that arrived while the program was closed. The work itself is <see cref="FolderWatchService"/>.</summary>
public sealed class FolderWatchManager : IDisposable
{
    private readonly AppState _state;
    private readonly Func<bool> _allowed;     // false while the licence gate is up
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _gate = new();
    private System.Threading.Timer? _poll;
    private CancellationTokenSource _cts = new();
    private FolderWatchService? _svc; private Db? _svcDb;
    private int _debouncing;
    private bool _disposed;

    public FolderWatchManager(AppState state, Func<bool> allowed) { _state = state; _allowed = allowed; }

    public bool Paused
    {
        get => _state.Preferences.FolderWatchPaused;
        set { if (_state.Preferences.FolderWatchPaused == value) return; _state.Preferences.FolderWatchPaused = value; _state.SavePrefs(); Changed?.Invoke(); if (!value) Trigger(); }
    }
    public bool Scanning { get; private set; }
    public DateTime? LastScanAt { get; private set; }
    public WatchScanSummary? LastSummary { get; private set; }
    public int WatchedFolders { get; private set; }
    public string? LastError { get; private set; }
    public event Action? Changed;
    /// <summary>Songs imported by a scan (for a short notice).</summary>
    public event Action<int>? Imported;

    private FolderWatchService Service()
    {
        lock (_gate) return ServiceLocked();
    }

    private FolderWatchService ServiceLocked()
    {
        if (_svc is null || !ReferenceEquals(_svcDb, _state.Db))
        {
            var analyzer = new WatchAnalyzer(_state.Db, _state.Settings, _state.AiApply, _state.Intros, () => _state.Preferences.EomThresholdDb);
            _svc = new FolderWatchService(_state.Db, _state.Import, _state.Settings, analyzer); _svcDb = _state.Db;
        }
        return _svc;
    }

    public List<WatchEvent> Events(int count = 200) => _state.Tenant is { } t ? Service().RecentEvents(t, count) : new();
    public int PendingAnalyses => _state.Tenant is { } t ? Service().PendingCount(t) : 0;

    public void Start()
    {
        _ = Task.Run(RefreshWatchers);
        _poll = new System.Threading.Timer(_ => Trigger(immediately: true), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60));
    }

    /// <summary>The categories or the station changed: watch the right folders and look at them now.</summary>
    public void Refresh() { _ = Task.Run(RefreshWatchers); Trigger(); }   // off the UI thread: an unreachable share can take a while to answer

    private void RefreshWatchers()
    {
        lock (_gate)
        {
            foreach (var w in _watchers) { try { w.Dispose(); } catch { } }
            _watchers.Clear(); WatchedFolders = 0;
            if (_disposed || _state.Tenant is not { } t) return;
            List<Category> cats;
            try { using var c = _state.Db.Open(); cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND watch_enabled = 1 AND trim(coalesce(watch_folder, '')) != ''", new { g = t.GroupId }); }
            catch { return; }
            foreach (var cat in cats)
            {
                var folder = Path.IsPathRooted(cat.WatchFolder) ? cat.WatchFolder : Path.Combine(_state.Settings.MusicFolder, cat.WatchFolder);
                WatchedFolders++;
                try
                {
                    if (!Directory.Exists(folder)) continue;   // the timed scan reports it and keeps looking
                    var w = new FileSystemWatcher(folder) { IncludeSubdirectories = cat.WatchSubfolders, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime, EnableRaisingEvents = true };
                    w.Created += (_, _) => Trigger(); w.Renamed += (_, _) => Trigger(); w.Changed += (_, _) => Trigger();
                    w.Error += (_, _) => { /* the minute scan covers a watcher that gave up */ };
                    _watchers.Add(w);
                }
                catch { /* an unreachable share: the timed scan reports it */ }
            }
        }
        Changed?.Invoke();
    }

    /// <summary>Ask for a scan: events come in bursts while a file is being copied, so they are collapsed into one a few seconds later.</summary>
    private void Trigger(bool immediately = false)
    {
        if (_disposed) return;
        if (immediately) { _ = RunScanAsync(forced: false); return; }
        if (Interlocked.Exchange(ref _debouncing, 1) == 1) return;
        _ = Task.Run(async () => { await Task.Delay(5000); Interlocked.Exchange(ref _debouncing, 0); await RunScanAsync(forced: false); });
    }

    public Task ScanNowAsync() => RunScanAsync(forced: true);

    /// <summary>Look again and bring back files whose songs were deleted from the library.</summary>
    public Task ReimportDeletedAsync() { if (_state.Tenant is { } t) Service().ForgetImported(t); return RunScanAsync(forced: true); }

    private async Task RunScanAsync(bool forced)
    {
        if (_disposed || (!forced && (Paused || !_allowed())) || _state.Tenant is not { } t || _state.LicensingDisabled) return;
        lock (_gate) { if (Scanning) return; Scanning = true; }
        Changed?.Invoke();
        try
        {
            var r = await Task.Run(() => Service().ScanAsync(t, FilenameParser.FromKey(_state.Preferences.FilenamePattern), _cts.Token));
            if (r.AlreadyRunning) return;
            LastSummary = r; LastScanAt = DateTime.Now; LastError = null; WatchedFolders = r.Folders > 0 ? Math.Max(WatchedFolders, r.Folders) : WatchedFolders;
            if (r.Imported > 0) Imported?.Invoke(r.Imported);
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { LastError = e.Message; }
        finally { Scanning = false; Changed?.Invoke(); }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        _poll?.Dispose();
        lock (_gate) { foreach (var w in _watchers) { try { w.Dispose(); } catch { } } _watchers.Clear(); }
    }
}
