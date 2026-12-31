using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed record StationChoice(string Id, string Label);

public sealed partial class MainViewModel : ObservableObject
{
    public AppState State { get; }

    [ObservableProperty] private ViewModelBase? _current;
    [ObservableProperty] private string _page = "";
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private StationChoice? _selectedStation;
    public ObservableCollection<StationChoice> Stations { get; } = new();

    private readonly Dictionary<string, ViewModelBase> _pages = new();
    private bool _switching;

    /// <summary>Cloud backup of this install (a licensed feature).</summary>
    public CloudBackupManager CloudBackups { get; }

    /// <summary>Categories that watch a folder: new files are imported while the program is open.</summary>
    public FolderWatchManager FolderWatch { get; }

    /// <summary>Automatic scheduling: at a set time, days that have no log yet are scheduled.</summary>
    public AutoScheduleManager AutoSchedule { get; }

    /// <summary>The as-played log: reconciles the logs with what aired, by itself when Settings says so.</summary>
    public AsPlayedAutoService AsPlayedAuto { get; }

    public MainViewModel(AppState state)
    {
        State = state;
        CloudBackups = new CloudBackupManager(state, () => CachedAuthorization);
        AutoSchedule = new AutoScheduleManager(state, () => !LicenseGate);
        AutoSchedule.Finished += line => OnUiPost(() => ShowTransient("Automatic scheduling: " + line));
        FolderWatch = new FolderWatchManager(state, () => !LicenseGate);
        AsPlayedAuto = new AsPlayedAutoService(() => state.AsPlayed, () => state.Tenant, () => !LicenseGate && !state.LicensingDisabled);
        FolderWatch.Imported += n => OnUiPost(() => ShowTransient($"Folder watch: {n} new song{(n == 1 ? "" : "s")} added to the library."));
        RefreshStations();
        if (state.StartupNotes.Count > 0) Notice = string.Join(" ", state.StartupNotes);
        RefreshFaaiInBackground();   // the station's FAAI breaknotes are brought up to date when the program starts
        state.TenantChanged += () =>
        {
            RefreshStations();
            FolderWatch.Refresh();
            RefreshFaaiInBackground();
            if (Current is not null) _ = Current.OnActivatedAsync();
        };
        _ = Navigate("schedule");
    }

    /// <summary>Pull the active breaknotes from FAAI for the current station when its address and key are saved. Quiet: no credentials, no network or a refusal just leaves the breaknotes pulled earlier.</summary>
    public void RefreshFaaiInBackground()
    {
        var t = State.Tenant; if (t?.StationId is not { } sid) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var cfg = State.Faai.GetConfig(sid);
                if (cfg.Url.Length == 0 || !cfg.HasKey) return;
                await State.Faai.SyncAsync(t);
            }
            catch { /* the clock editor's refresh shows the reason when it is needed */ }
        });
    }

    public void RefreshStations()
    {
        _switching = true;
        Stations.Clear();
        var list = State.Stations.ListStations();
        bool multiGroup = list.Select(s => s.GroupId).Distinct().Count() > 1;
        foreach (var s in list)
            Stations.Add(new StationChoice(s.Station.Id, multiGroup && s.GroupName is not null ? $"{s.Station.Name} ({s.GroupName})" : s.Station.Name));
        SelectedStation = Stations.FirstOrDefault(s => s.Id == State.Tenant?.StationId) ?? Stations.FirstOrDefault();
        _switching = false;
    }

    partial void OnSelectedStationChanged(StationChoice? value)
    {
        if (_switching || value is null || value.Id == State.Tenant?.StationId) return;
        if (Current is not null && !Current.CanDeactivate()) { RefreshStations(); return; }
        _pages.Clear();   // every page refetches for the new station
        State.SetStation(value.Id);
        var page = Page;
        Current = null;
        _ = Navigate(page);
    }

    public bool IsSchedule => Page == "schedule";
    public bool IsLog => Page == "log";
    // the headings in the top bar: a group is lit while any of its pages is showing, and its pages are the tab strip below
    public bool IsScheduleGroup => IsSchedule || IsLog || IsGrid || IsClocks || IsRules;
    /// <summary>One sidebar entry, two tabs: Clocks and the week grid.</summary>
    public bool IsClocksGroup => IsClocks || IsGrid;
    /// <summary>One sidebar entry, four tabs: Songs, Artists, Categories, Events (the analyzer and intro review open from Songs and stay under it).</summary>
    public bool IsLibraryGroup => IsLibrary || IsArtists || IsCategories || IsEvents || IsAi || IsIntros;
    public bool IsToolsGroup => IsAi || IsIntros || IsUtils;
    /// <summary>Detect Intros is reached from AI Tools: it lights that tab.</summary>
    public bool IsAiTab => IsAi || IsIntros;
    /// <summary>The tab strip is there only while a page of a group is open (Settings, Admin and the like have none).</summary>
    public bool HasTabs => IsClocksGroup || IsLibraryGroup || IsAutomationGroup || IsAddMusicGroup || IsSettingsGroup;
    public bool IsGrid => Page == "grid";
    public bool IsLibrary => Page == "library";
    public bool IsClocks => Page == "clocks";
    public bool IsEvents => Page == "events";
    public bool IsRules => Page == "rules";
    public bool IsCategories => Page == "categories";
    public bool IsArtists => Page == "artists";
    public bool IsImport => Page == "import";
    public bool IsAi => Page == "ai";
    /// <summary>The Songs entry stays lit on the AI analyzer and intro review pages: they are opened from the song list.</summary>
    public bool IsSongsArea => IsLibrary || IsAi || IsIntros;
    public bool IsIntros => Page == "intros";
    public bool IsUtils => Page == "utils";
    public bool IsUtilAsPlayed => Page == "util-asplayed";
    public bool IsUtilFiles => Page == "util-files";
    public bool IsUtilWatched => Page == "util-watched";
    public bool IsUtilStation => Page == "util-station";
    public bool IsUtilBackup => Page == "util-backup";
    // ---- light / dark / system switch in the sidebar
    public bool IsThemeLight => State.Preferences.Theme == "light";
    public bool IsThemeDark => State.Preferences.Theme == "dark";
    public bool IsThemeSystem => State.Preferences.Theme is not ("light" or "dark");

    [RelayCommand]
    private void SetTheme(string key)
    {
        ThemeService.Apply(key);
        State.Preferences.Theme = key == "system" ? null : key;
        try { State.SavePrefs(); } catch { /* the choice still applies for this session */ }
        OnPropertyChanged(nameof(IsThemeLight)); OnPropertyChanged(nameof(IsThemeDark)); OnPropertyChanged(nameof(IsThemeSystem));
    }

    public bool IsSettings => Page == "settings";
    public bool IsSetAi => Page == "set-ai";
    public bool IsSetLicense => Page == "set-license";
    public bool IsSetOutput => Page == "set-output";
    /// <summary>Automation: auto-scheduling, as-played, log export and print format.</summary>
    public bool IsAutomationGroup => IsUtils || IsUtilAsPlayed || IsSetOutput;
    /// <summary>Add Music: import audio, the file tools, watched folders, import of a station backup.</summary>
    public bool IsAddMusicGroup => IsImport || IsUtilFiles || IsUtilWatched || IsUtilStation;
    /// <summary>Settings: General, AI and FAAI, License, Backup, Stations and Groups.</summary>
    public bool IsSettingsGroup => IsSettings || IsSetAi || IsSetLicense || IsUtilBackup || IsAdmin;
    public bool IsAdmin => Page == "admin";

    /// <summary>The page name shown in the header beside the station.</summary>
    public string PageTitle => Page switch
    {
        "schedule" => "Schedule", "log" => "Edit Log", "grid" => "Week Program Grid", "clocks" => "Format Clocks", "rules" => "Scheduling Rules",
        "library" => "Song Library", "artists" => "Artists", "categories" => "Categories", "events" => "Events", "import" => "Import Audio Files",
        "ai" => "AI Song Analyzer", "intros" => "Detect Intros", "utils" => "Automatic Scheduling", "util-asplayed" => "As-Played Reconcile", "set-output" => "Log Export & Print",
        "util-files" => "Audio File Tools", "util-watched" => "Watched Folders", "util-station" => "Import a Station Backup",
        "settings" => "Settings", "set-ai" => "AI & FAAI", "set-license" => "License", "util-backup" => "Cloud Backup", "admin" => "Stations & Groups",
        _ => "",
    };

    partial void OnPageChanged(string value)
    {
        foreach (var p in new[] { nameof(PageTitle), nameof(IsAutomationGroup), nameof(IsAddMusicGroup), nameof(IsSettingsGroup), nameof(IsUtilAsPlayed), nameof(IsUtilFiles), nameof(IsUtilWatched), nameof(IsUtilStation), nameof(IsUtilBackup), nameof(IsSetAi), nameof(IsSetLicense), nameof(IsSetOutput), nameof(IsClocksGroup), nameof(IsSongsArea), nameof(IsScheduleGroup), nameof(IsLibraryGroup), nameof(IsToolsGroup), nameof(IsAiTab), nameof(HasTabs), nameof(IsSchedule), nameof(IsLog), nameof(IsGrid), nameof(IsLibrary), nameof(IsClocks), nameof(IsEvents), nameof(IsRules), nameof(IsCategories), nameof(IsArtists), nameof(IsImport), nameof(IsAi), nameof(IsIntros), nameof(IsUtils), nameof(IsSettings), nameof(IsAdmin) })
            OnPropertyChanged(p);
    }

    /// <summary>Pages that other pages open with a parameter (e.g. a log id) are created fresh.</summary>
    public async Task Navigate(string page, object? parameter = null)
    {
        if (Current is not null && Page != page && !Current.CanDeactivate()) return;
        if (parameter is not null) _pages.Remove(page);
        if (!_pages.TryGetValue(page, out var vm))
        {
            vm = Create(page, parameter);
            _pages[page] = vm;
        }
        Page = page;
        _pageParameter = parameter;
        Current = vm;
        await vm.OnActivatedAsync();
    }

    /// <summary>"Reconcile with as-played…" in the Schedule menu and in Utils: ask for the day, find its file, preview and apply, then refresh the page on screen.</summary>
    public async Task ReconcileAsPlayedAsync()
    {
        if (LicenseGate) return;
        if (State.Tenant is not { } t) { Notice = "No station is selected."; return; }
        try
        {
            if (await AsPlayedFlow.PickDateAsync(State, t, AsPlayedService.TargetDate(DateTime.Now, State.Settings.Get().AsPlayedDayOffset)) is not { } date) return;
            if (await AsPlayedFlow.ReconcileAsync(State, t, date) is not { } r) return;
            ShowTransient($"As-played {date:yyyy-MM-dd}: {r.Moved} moved, {r.Missed} did not air.");
            if (Current is LogEditViewModel or ScheduleViewModel) await Current.OnActivatedAsync();
        }
        catch (Exception e) { Notice = "The as-played reconcile failed: " + e.Message; }
    }

    private object? _pageParameter;
    private static readonly HashSet<string> KeepOnThemeChange = new() { "import", "ai", "intros", "settings", "set-ai", "set-license", "set-output", "util-backup", "util-station" };

    [RelayCommand]
    private Task NavigateTo(string page) => Navigate(page);

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    private bool _themeRefreshing;

    /// <summary>The theme changed. Cached pages are dropped (they hold colours made for the old theme), and the page on
    /// screen is rebuilt with its own parameter, unless it holds work a rebuild would lose (unsaved edits, scanned rows,
    /// a running job): that page keeps its layout, switches its theme-aware parts at once, and shows its category
    /// colours in the new theme the next time it is opened.</summary>
    public void RefreshTheme()
    {
        if (_themeRefreshing) return;
        _themeRefreshing = true;
        try
        {
            var page = Page; var param = _pageParameter; var cur = Current;
            var keep = cur is null || cur.HoldsWork || KeepOnThemeChange.Contains(page) || cur.Busy;
            _pages.Clear();
            if (keep) { if (cur is not null) _pages[page] = cur; return; }
            Current = null;
            _ = RebuildAsync(page, param);
        }
        finally { _themeRefreshing = false; }
    }

    private async Task RebuildAsync(string page, object? param)
    {
        try { await Navigate(page, param); }
        catch (Exception e) { Notice = "Could not redraw the page for the new theme: " + e.Message; }
    }

    // ── Updates ───────────────────────────────────────────────────────────────
    /// <summary>Set by the start-up check or by Settings; Settings shows it when opened.</summary>
    public UpdateInfo? AvailableUpdate { get; set; }
    public string? UpdateCheckMessage { get; private set; }

    /// <summary>Add to the banner rather than replace what it already says (start-up notes matter).</summary>
    /// <summary>Show a result in the top banner for a few seconds (it goes away by itself; Dismiss closes it sooner).</summary>
    public async void ShowTransient(string text, int ms = 7000)
    {
        var before = Notice;
        Notice = string.IsNullOrEmpty(before) ? text : text + "  ·  " + before;   // keep an earlier notice (licence, update) underneath
        var shown = Notice;
        try { await Task.Delay(ms); } catch { }
        if (Notice == shown) Notice = before;                                    // back to what was there
    }

    public void AddNotice(string msg) => Notice = string.IsNullOrEmpty(Notice) ? msg : Notice + " " + msg;

    /// <summary>One quiet look at start-up; a newer build becomes a notice pointing at Settings.</summary>
    public async Task CheckForUpdatesQuietly()
    {
        if (State.LicensingDisabled) return;
        var (u, msg) = await UpdateService.CheckAsync();
        UpdateCheckMessage = msg;
        if (Current is SettingsViewModel s && !s.UpdateBusy) { s.AvailableUpdate = u; s.UpdateStatus = msg; }
        if (u is null) return;
        AvailableUpdate = u;
        if (Current is SettingsViewModel { Section: "general" }) return;   // the General tab shows it itself
        AddNotice($"Music Director {u.VersionText} is available. Open Settings to download and install it.");
    }

    // ── Licensing ─────────────────────────────────────────────────────────────
    // The app registers itself with the licensing server and stays locked (LicenseGate) until the
    // install is authorized there. An authorization seen within the last 30 days carries the app
    // through server outages; a pending or revoked answer locks it.

    [ObservableProperty] private bool _licenseGate;
    [ObservableProperty] private string _licenseTitle = "Checking this installation…";
    [ObservableProperty] private string _licenseDetail = "";
    [ObservableProperty] private bool _licenseChecking;
    [ObservableProperty] private string _licenseLastCheckText = "";
    public string LicenseInstallId => State.Preferences.InstallId ?? "";
    public string LicenseMachine => Environment.MachineName + " · " + Environment.UserName;
    public string LicenseSummary => State.LicensingDisabled ? "Licensing is off in this run." :
        (State.Preferences.LicenseStatus ?? "not checked yet") + (State.Preferences.LicenseCheckedAt is { } at ? $" (last confirmed {at.ToLocalTime():yyyy-MM-dd HH:mm})" : "");
    private static readonly TimeSpan LicenseGrace = TimeSpan.FromDays(30);
    private CancellationTokenSource? _licenseCts;
    private int _licenseMisses;   // consecutive check-ins with no usable answer

    private bool CachedAuthorization => State.Preferences.LicenseStatus == "authorized"
        && State.Preferences.LicenseCheckedAt is { } at && DateTime.UtcNow - at < LicenseGrace;

    /// <summary>Called once after start-up. Locks the window unless a recent authorization is cached,
    /// then checks in: every minute while locked; while authorized, at start-up and then at each local midnight.</summary>
    public void StartLicensing()
    {
        if (State.LicensingDisabled) return;
        State.EnsureInstallId();
        OnPropertyChanged(nameof(LicenseInstallId));
        LicenseGate = !CachedAuthorization;
        _licenseCts = new CancellationTokenSource();
        _ = LicenseLoop(_licenseCts.Token);
    }

    /// <summary>After a licence check that confirmed the feature: the once-a-day cloud backup, in the background. A failure is shown once as a notice.</summary>
    private async Task RunAutoBackup()
    {
        try
        {
            if (await CloudBackups.MaybeAutoBackUpAsync() is { } problem && (problem != _lastBackupNotice || DateTime.UtcNow - _lastBackupNoticeAt > TimeSpan.FromHours(24)))
            { _lastBackupNotice = problem; _lastBackupNoticeAt = DateTime.UtcNow; OnUiPost(() => AddNotice(problem)); }   // the same problem is told once a day, not at every check
        }
        catch { /* never let a backup problem reach the licence check */ }
    }

    private string? _lastBackupNotice; private DateTime _lastBackupNoticeAt;

    private static void OnUiPost(Action a) { if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) a(); else Avalonia.Threading.Dispatcher.UIThread.Post(a); }

    private async Task LicenseLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await CheckLicense(ct);
            // locked: every minute; locked and the server not answering: every 5 minutes after 3 misses; authorized: the check at start-up, then the next local midnight
            // (a few minutes of spread so every install does not call in the same second), and each midnight after that
            var delay = !LicenseGate ? UntilNextMidnight(DateTime.Now, Random.Shared.Next(0, 300)) : _licenseMisses >= 3 ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(60);
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Time from <paramref name="now"/> to the next local midnight plus <paramref name="spreadSeconds"/>.</summary>
    public static TimeSpan UntilNextMidnight(DateTime now, int spreadSeconds = 0) => now.Date.AddDays(1).AddSeconds(spreadSeconds) - now;

    [RelayCommand]
    private Task RetryLicense() => CheckLicense(CancellationToken.None);

    private bool _lastReached;   // the newest check-in got an answer from the server

    /// <summary>One license check, waiting for one already running first. True when the server answered (whatever it said); the station states are applied as for any check.</summary>
    public async Task<bool> CheckLicenseOnceAsync()
    {
        if (State.LicensingDisabled) return true;
        for (var i = 0; i < 100 && LicenseChecking; i++) await Task.Delay(200);
        await CheckLicense(CancellationToken.None);
        return _lastReached;
    }

    private bool _licenseRecheck;   // a check was asked for while one was running: the running one may have sent the station list before the change

    /// <summary>Asks for a license check right away (a station was created, imported or renamed) instead of waiting for the loop; one already running
    /// is followed by another, so the new name is sure to be reported. Does nothing when licensing is off.</summary>
    public void RequestLicenseCheckSoon()
    {
        if (State.LicensingDisabled) return;
        OnUiPost(() => { if (LicenseChecking) _licenseRecheck = true; else _ = CheckLicense(CancellationToken.None); });
    }

    /// <summary>The "Check license now" button next to a not-licensed message.</summary>
    [RelayCommand]
    private void CheckLicenseNow() => RequestLicenseCheckSoon();

    /// <summary>Raised after a license check changed what the server says about a station, so open pages can read the gate again.</summary>
    public event Action? StationLicensesChanged;

    /// <summary>Where each station's license comes from, as the server last said (subscription, included, admin); kept for this run only, refreshed by every check-in.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, string> StationSources { get; } = new();

    /// <summary>Applies the stations an activation code unlocked exactly as a check-in reply is applied, tells open pages, and asks for a check-in so the
    /// install-level status follows. Returns how many stations changed.</summary>
    public int ApplyRedeemed(IReadOnlyList<StationLicensing.StationDecision>? decisions)
    {
        var changed = 0;
        try { changed = StationLicensing.ApplyDecisions(State.Db, decisions); } catch { }
        StationLicensing.RememberSources(StationSources, decisions);
        OnUiPost(() => StationLicensesChanged?.Invoke());
        RequestLicenseCheckSoon();
        return changed;
    }

    private async Task CheckLicense(CancellationToken ct)
    {
        if (LicenseChecking || State.LicensingDisabled) return;
        LicenseChecking = true;
        try
        {
            string? stations = null; List<string>? names = null; List<(string Id, string Name, DateTime? CreatedAt)>? list = null;
            try { list = StationLicensing.StationList(State.Db); names = list.Select(x => x.Name).ToList(); stations = string.Join(", ", names); } catch { }
            var r = await LicenseClient.CheckInAsync(State.EnsureInstallId(), stations, ct, State.EnsureBackupSecret(), names, list);   // null when it could not be saved: then no hash is sent
            var prefs = State.Preferences;
            _lastReached = r.Status != LicenseStatus.Unreachable;
            if (r.Status != LicenseStatus.Unreachable) _licenseMisses = 0;
            switch (r.Status)
            {
                case LicenseStatus.Authorized:
                    prefs.LicenseStatus = "authorized"; prefs.LicenseCheckedAt = DateTime.UtcNow;
                    // licensed extras the server switched on (or off) for this install; the backup token arrives once, so it is kept
                    prefs.CloudBackupEnabled = r.CloudBackup; prefs.CloudBackupState = r.BackupState; prefs.CloudBackupMaxBytes = r.BackupMaxBytes;
                    State.SavePrefs();
                    // what the server decided per station (an older server says nothing: nothing changes); kept in the database so it holds offline
                    StationLicensing.RememberSources(StationSources, r.StationDecisions);
                    try { if (StationLicensing.ApplyDecisions(State.Db, r.StationDecisions) > 0) OnUiPost(() => StationLicensesChanged?.Invoke()); } catch { }
                    CloudBackups.NotifyChanged();   // an open Utils page follows the licence (feature switched on or off)
                    LicenseGate = false; LicenseTitle = "Authorized"; LicenseDetail = r.Message;
                    _ = RunAutoBackup();
                    break;
                case LicenseStatus.Pending when r.IsNew && CachedAuthorization:
                    // the server has never seen this install id although we hold a recent authorization (its
                    // database was restored, or the row was deleted): stay usable for the grace period, say so
                    AddNotice("This installation has re-registered with the licensing server and is waiting to be authorized again.");
                    break;
                case LicenseStatus.Pending:
                    if (prefs.LicenseStatus != "pending") { prefs.LicenseStatus = "pending"; prefs.LicenseCheckedAt = DateTime.UtcNow; State.SavePrefs(); }
                    LicenseGate = true; LicenseTitle = "Waiting for authorization";
                    LicenseDetail = "This installation has registered with the licensing server and is waiting to be authorized. It checks again every minute and unlocks on its own; there is nothing to enter here.";
                    break;
                case LicenseStatus.Revoked:
                    prefs.LicenseStatus = "revoked"; prefs.LicenseCheckedAt = DateTime.UtcNow; State.SavePrefs();
                    LicenseGate = true; LicenseTitle = "This installation has been disabled"; LicenseDetail = r.Message;
                    break;
                default:
                    _licenseMisses++;
                    if (CachedAuthorization) { LicenseGate = false; }
                    else
                    {
                        LicenseGate = true; LicenseTitle = "Cannot reach the licensing server";
                        LicenseDetail = r.Message + $" The program must reach {LicenseClient.BaseUrl} to be authorized. It tries again every minute.";
                    }
                    break;
            }
            LicenseLastCheckText = $"Last check {DateTime.Now:HH:mm:ss}";
            OnPropertyChanged(nameof(LicenseSummary));
        }
        finally
        {
            LicenseChecking = false;
            if (_licenseRecheck) { _licenseRecheck = false; _ = CheckLicense(CancellationToken.None); }
        }
    }

    private ViewModelBase Create(string page, object? parameter) => page switch
    {
        "schedule" => new ScheduleViewModel(this),
        "log" => new LogEditViewModel(this, parameter as LogEditViewModel.OpenRequest),
        "grid" => new WeekGridViewModel(this),
        "library" => new LibraryViewModel(this),
        "clocks" => new ClocksViewModel(this, parameter as ClocksViewModel.OpenRequest),
        "events" => new EventsViewModel(this),
        "rules" => new RulesViewModel(this),
        "categories" => new CategoriesViewModel(this),
        "artists" => new ArtistsViewModel(this),
        "import" => new ImportViewModel(this),
        "ai" => new AiAnalysisViewModel(this, parameter as AiAnalysisViewModel.Scope),
        "intros" => new DetectIntrosViewModel(this),
        "utils" => new UtilsViewModel(this, "auto"),
        "util-asplayed" => new UtilsViewModel(this, "asplayed"),
        "util-files" => new UtilsViewModel(this, "files"),
        "util-watched" => new UtilsViewModel(this, "watched"),
        "util-station" => new UtilsViewModel(this, "station"),
        "util-backup" => new UtilsViewModel(this, "backup"),
        "settings" => new SettingsViewModel(this, "general"),
        "set-ai" => new SettingsViewModel(this, "ai"),
        "set-license" => new SettingsViewModel(this, "license"),
        "set-output" => new SettingsViewModel(this, "output"),
        "admin" => new AdminViewModel(this),
        _ => new ScheduleViewModel(this),
    };

    public bool CanClose() => Current?.CanDeactivate() ?? true;

    public Tenant Tenant => State.RequireTenant();
}
