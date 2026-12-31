using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class LogRow : ObservableObject
{
    public ScheduleLog Log { get; }
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private int _unscheduled;   // empty music positions in this log
    partial void OnUnscheduledChanged(int value) { OnPropertyChanged(nameof(UnscheduledText)); OnPropertyChanged(nameof(HasUnscheduled)); }
    public bool HasUnscheduled => Unscheduled > 0;
    public string UnscheduledText => Unscheduled > 0 ? $"{Unscheduled} unscheduled" : "";
    public LogRow(ScheduleLog l) => Log = l;
    public string Date => Log.ScheduleDate.ToString("yyyy-MM-dd");
    public string Station => Log.StationName.Length > 0 ? Log.StationName : "—";
    public string Status => Log.Status.ToUpperInvariant();
    public string StatusColor => Log.Status switch { "generated" => "#3dbf7d", "draft" => "#e0a43c", "exported" => "#4f8ef7", _ => "#9aa1ad" };
}

public sealed partial class CategoryPick : ObservableObject
{
    public Category Category { get; }
    [ObservableProperty] private bool _isSelected = true;
    public CategoryPick(Category c) => Category = c;
}

public sealed partial class DayResultRow : ObservableObject
{
    public ScheduleService.DayResult Result { get; }
    [ObservableProperty] private bool _expanded;
    [ObservableProperty] private int _unscheduled;   // empty music positions in this log
    partial void OnUnscheduledChanged(int value) { OnPropertyChanged(nameof(UnscheduledText)); OnPropertyChanged(nameof(HasUnscheduled)); }
    public bool HasUnscheduled => Unscheduled > 0;
    public string UnscheduledText => Unscheduled > 0 ? $"{Unscheduled} unscheduled" : "";
    public DayResultRow(ScheduleService.DayResult r) { Result = r; _unscheduled = r.Unscheduled; }
    /// <summary>The rules audit's verdict on the day just generated (green: rules followed, amber: relaxed or empty, red: the engine broke a rule).</summary>
    public bool HasAudit => Result.Audit is not null;
    public string AuditText => Result.Audit?.Headline ?? "";
    public string AuditColor => Result.Audit?.Level switch { "error" => Converters.Ink.Danger, "warn" => Converters.Ink.Warn, _ => Converters.Ink.Ok };
    public string Date => Result.Date.ToString("yyyy-MM-dd");
    public bool HasSongs => Result.Songs.Count > 0;
    public string SongCount => $"{Result.Songs.Count} songs";
    public string ToggleLabel => Expanded ? "▲" : "▼";
    public List<SongLine> Songs => Result.Songs.Select(s => new SongLine(s.Time, s.Category, s.Title, s.Artist)).ToList();
    partial void OnExpandedChanged(bool value) => OnPropertyChanged(nameof(ToggleLabel));
}

public sealed record SongLine(string Time, string Category, string Title, string Artist);
public sealed record ClockChoice(string Id, string Name);
public sealed record GridChoiceItem(string Id, string Name);

public sealed class UnscheduledGroup
{
    public string LogId { get; init; } = "";
    public string Date { get; init; } = "";
    public List<ScheduleService.UnscheduledPosition> Positions { get; init; } = new();
    public string Count => $"{Positions.Count} unscheduled";
}

public sealed partial class ScheduleViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public ScheduleViewModel(MainViewModel main)
    {
        _main = main;
        // a license check that changed a station's state lifts or sets the banner; the handler lets go of itself once this page is gone
        var weak = new WeakReference<ScheduleViewModel>(this); Action? h = null;
        h = () => { if (weak.TryGetTarget(out var vm)) vm.RefreshLicenseBlock(); else main.StationLicensesChanged -= h; };
        main.StationLicensesChanged += h;
    }

    private void RefreshLicenseBlock()
    {
        try { var block = _main.Tenant is { } t && !_main.State.Schedule.IsLicensed(t) ? StationService.NotLicensedMessage : ""; OnUi(() => LicenseBlock = block); } catch { }
    }

    private static readonly HashSet<string> OpenedBuy = new();
    [ObservableProperty] private string _purchaseStatus = "";
    [ObservableProperty] private bool _purchaseBusy;

    /// <summary>"Check license now": asks the server; a station that is still not licensed is sent to the payment page for it, and this page then waits
    /// (checking every few seconds) until the payment has unlocked the station, so it comes back ready to schedule.</summary>
    [RelayCommand]
    private async Task CheckLicenseNow()
    {
        if (PurchaseBusy || _main.Tenant is not { } t) return;
        PurchaseBusy = true;
        try
        {
            PurchaseStatus = "Checking your license…";
            if (!await _main.CheckLicenseOnceAsync()) { PurchaseStatus = "Cannot reach the licensing server. Check your internet connection and try again."; return; }
            if (_main.State.Schedule.IsLicensed(t)) { Licensed(); return; }
            // the payment page opens once per station per run: a second press (payment slow to arrive) only checks again, so nobody is sent to pay twice
            if (OpenedBuy.Add(t.StationId))
            {
                try { using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(LicenseClient.BuyUrl(_main.State.EnsureInstallId(), t.StationId)) { UseShellExecute = true }); }
                catch (Exception e) { OpenedBuy.Remove(t.StationId); PurchaseStatus = "Could not open your browser: " + e.Message; return; }
            }
            PurchaseStatus = "Waiting for your payment in the browser (it can take a minute to arrive). This page unlocks by itself once it goes through.";
            var until = DateTime.UtcNow.AddMinutes(20);
            while (DateTime.UtcNow < until && ReferenceEquals(_main.Current, this) && _main.Tenant?.StationId == t.StationId)
            {
                await Task.Delay(TimeSpan.FromSeconds(5));
                if (await _main.CheckLicenseOnceAsync() && _main.State.Schedule.IsLicensed(t)) { Licensed(); return; }
            }
            PurchaseStatus = "Still not licensed. If you have paid, press Check license now again in a minute. (To open the payment page again, restart Music Director.)";
        }
        catch (Exception e) { PurchaseStatus = "License check failed: " + e.Message; }
        finally { PurchaseBusy = false; }
    }

    private void Licensed() { PurchaseStatus = "Licensed. You can schedule now."; LicenseBlock = ""; }

    public ObservableCollection<LogRow> Logs { get; } = new();
    public ObservableCollection<ClockChoice> Clocks { get; } = new();
    /// <summary>The default grid first (it also covers dates that have a grid assigned), then every other week grid: a one-off grid for every day of the run.</summary>
    public ObservableCollection<GridChoiceItem> GridChoices { get; } = new();
    public ObservableCollection<DayResultRow> Results { get; } = new();
    public ObservableCollection<string> ExportFailures { get; } = new();
    public ObservableCollection<string> DayErrors { get; } = new();
    public ObservableCollection<CategoryPick> Categories { get; } = new();
    public ObservableCollection<UnscheduledGroup> UnscheduledReport { get; } = new();

    [ObservableProperty] private bool _editTab;
    [ObservableProperty] private DateTimeOffset? _startDate = DateTimeOffset.Now;
    [ObservableProperty] private TimeSpan? _startTime = TimeSpan.Zero;
    [ObservableProperty] private DateTimeOffset? _endDate = DateTimeOffset.Now;
    [ObservableProperty] private TimeSpan? _endTime = new TimeSpan(23, 59, 0);
    [ObservableProperty] private ClockChoice? _clock;
    [ObservableProperty] private GridChoiceItem? _gridChoice;
    [ObservableProperty] private bool _generating;
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progressPct;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _showUnscheduled;
    [ObservableProperty] private bool _categoriesExpanded;
    [ObservableProperty] private string _categoryMessage = "";
    [ObservableProperty] private bool _unscheduling;
    [ObservableProperty] private string? _unscheduleMessage;
    [ObservableProperty] private bool _unscheduleOk;

    private CancellationTokenSource? _cts;
    private int _catVersion;
    private bool _catsLoading;   // the category list is being reloaded: Unschedule waits, so it never acts on a stale list

    public string StationName => _main.State.Tenant?.StationName ?? "";
    public bool HasLogs => Logs.Count > 0;
    /// <summary>Not empty while the station has no license: it cannot be scheduled (the Core refuses too; this only says so up front).</summary>
    [ObservableProperty] private string _licenseBlock = "";
    partial void OnLicenseBlockChanged(string value) => Recalc();
    public bool CanGenerate => StartDate is not null && EndDate is not null && !Generating && LicenseBlock.Length == 0;
    public int DayCount => StartDate is null || EndDate is null ? 1 : Math.Max(1, (EndDate.Value.Date - StartDate.Value.Date).Days + 1);
    public string GenerateLabel => Generating ? "Generating…" : DayCount == 1 ? "Generate" : $"Generate {DayCount} days";
    public int SelectedLogCount => Logs.Count(l => l.IsSelected);
    public bool AnySelected => SelectedLogCount > 0;
    public bool HasCategories => Categories.Count > 0;
    public string CategoryToggleLabel => Categories.All(c => c.IsSelected) ? "All Categories" : $"{Categories.Count(c => c.IsSelected)} of {Categories.Count} categories";
    public string CategoryChevron => CategoriesExpanded ? "▲" : "▼";
    public string UnscheduleLabel => Unscheduling ? "Clearing…" : SelectedLogCount > 1 ? $"Unschedule ({SelectedLogCount} days)" : "Unschedule";
    public bool CanUnschedule => AnySelected && !Unscheduling && !_catsLoading && Categories.Any(c => c.IsSelected);
    public bool HasResults => Results.Count > 0 || DayErrors.Count > 0 || Summary.Length > 0;

    partial void OnStartDateChanged(DateTimeOffset? value) { if (EndDate is null || EndDate < value) EndDate = value; Recalc(); }
    partial void OnEndDateChanged(DateTimeOffset? value) => Recalc();
    partial void OnGeneratingChanged(bool value) => Recalc();
    partial void OnCategoriesExpandedChanged(bool value) => OnPropertyChanged(nameof(CategoryChevron));
    partial void OnUnschedulingChanged(bool value) { OnPropertyChanged(nameof(UnscheduleLabel)); OnPropertyChanged(nameof(CanUnschedule)); }
    private void Recalc() { OnPropertyChanged(nameof(CanGenerate)); OnPropertyChanged(nameof(DayCount)); OnPropertyChanged(nameof(GenerateLabel)); }

    public override Task OnActivatedAsync() => RunAsync(() =>
    {
        var t = _main.Tenant;
        var clocks = _main.State.Clocks.ListClocks(t);
        var grids = _main.State.Clocks.ListGrids(t);
        var logs = _main.State.Schedule.ListVisibleLogs(t);
        var block = _main.State.Schedule.IsLicensed(t) ? "" : StationService.NotLicensedMessage;   // read now, not remembered from an earlier check
        OnUi(() =>
        {
            LicenseBlock = block;
            Clocks.Clear(); Clocks.Add(new ClockChoice("", "Use Clock Grid"));
            foreach (var c in clocks) Clocks.Add(new ClockChoice(c.Id, c.Name));
            if (Clock is null || Clocks.All(c => c.Id != Clock.Id)) Clock = Clocks[0];
            // the first item is the station's default grid (marked); it stands for "the default, plus any grid assigned to a date": the one-off choices follow
            var def = grids.FirstOrDefault(g => g.IsDefault && !g.IsHoliday);
            GridChoices.Clear(); GridChoices.Add(new GridChoiceItem("", def is null ? "Default grid" : def.Name + " (default)"));
            foreach (var g in grids.Where(g => g.Id != def?.Id).OrderBy(g => g.IsHoliday).ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase))
                GridChoices.Add(new GridChoiceItem(g.Id, g.IsHoliday ? g.Name + " (holiday)" : g.Name));
            if (GridChoice is null || GridChoices.All(g => g.Id != GridChoice.Id)) GridChoice = GridChoices[0];
            FillLogs(logs);
            // first date from tomorrow without a log
            var have = logs.Select(l => l.ScheduleDate).ToHashSet();
            var d = DateOnly.FromDateTime(DateTime.Today).AddDays(1);
            for (int i = 0; i < 365 && have.Contains(d); i++) d = d.AddDays(1);
            if (have.Contains(d)) d = DateOnly.FromDateTime(DateTime.Today);
            if (Results.Count == 0) { StartDate = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue)); EndDate = StartDate; }
            OnPropertyChanged(nameof(StationName));
        });
    });

    private void FillLogs(List<ScheduleLog> logs)
    {
        var selected = Logs.Where(l => l.IsSelected).Select(l => l.Log.Id).ToHashSet();
        Logs.Clear();
        foreach (var l in logs)
        {
            var row = new LogRow(l) { IsSelected = selected.Contains(l.Id) };
            row.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LogRow.IsSelected)) SelectionChanged(); };
            Logs.Add(row);
        }
        OnPropertyChanged(nameof(HasLogs));
        SelectionChanged();
        _ = LoadUnscheduledCountsAsync();
    }

    /// <summary>Fill in how many positions are empty in each log (a log edited since it was made shows its current number).</summary>
    private async Task LoadUnscheduledCountsAsync()
    {
        var t = _main.State.Tenant; if (t is null) return;
        try
        {
            var counts = await Task.Run(() => _main.State.Schedule.UnscheduledCounts(t));
            foreach (var r in Logs) r.Unscheduled = counts.GetValueOrDefault(r.Log.Id);
            foreach (var d in Results) if (d.Result.LogId is { } id) d.Unscheduled = counts.GetValueOrDefault(id);
        }
        catch { }
    }

    private void SelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedLogCount)); OnPropertyChanged(nameof(AnySelected)); OnPropertyChanged(nameof(UnscheduleLabel)); OnPropertyChanged(nameof(CanUnschedule));
        var sel = Logs.Where(l => l.IsSelected).Select(l => l.Log.ScheduleDate).ToList();
        CategoriesExpanded = false;
        if (sel.Count == 0) { Categories.Clear(); CategoryMessage = ""; OnPropertyChanged(nameof(HasCategories)); OnPropertyChanged(nameof(CanUnschedule)); return; }
        var version = ++_catVersion;
        var t = _main.State.Tenant;
        if (t is null) return;
        _catsLoading = true; OnPropertyChanged(nameof(CanUnschedule));
        _ = Task.Run(() =>
        {
            List<Category> cats; string msg = "";
            try { cats = _main.State.Schedule.ScheduledCategories(t, sel.Min(), sel.Max()); if (cats.Count == 0) msg = "No scheduled categories found."; }
            catch
            {
                try { cats = _main.State.Library.ListCategories(t).Where(c => c.IsMusic).OrderBy(c => c.Name).ToList(); }
                catch { cats = new(); msg = "Failed to load categories."; }
            }
            OnUi(() =>
            {
                if (version != _catVersion) return;
                _catsLoading = false;
                Categories.Clear();
                foreach (var c in cats)
                {
                    var p = new CategoryPick(c);
                    p.PropertyChanged += (_, _) => { OnPropertyChanged(nameof(CategoryToggleLabel)); OnPropertyChanged(nameof(CanUnschedule)); };
                    Categories.Add(p);
                }
                CategoryMessage = msg;
                OnPropertyChanged(nameof(HasCategories)); OnPropertyChanged(nameof(CategoryToggleLabel)); OnPropertyChanged(nameof(CanUnschedule));
            });
        });
    }

    [RelayCommand] private void ShowEdit() => EditTab = true;
    [RelayCommand] private void ShowSchedule() => EditTab = false;
    [RelayCommand] private void ToggleCategories() => CategoriesExpanded = !CategoriesExpanded;
    [RelayCommand] private void SelectAllLogs() { foreach (var l in Logs) l.IsSelected = true; }
    [RelayCommand] private void SelectNoLogs() { foreach (var l in Logs) l.IsSelected = false; }
    [RelayCommand] private void ToggleExpand(DayResultRow r) => r.Expanded = !r.Expanded;
    [RelayCommand] private void DismissUnscheduled() => ShowUnscheduled = false;

    [RelayCommand]
    private Task OpenLog(string logId) => _main.Navigate("log", new LogEditViewModel.OpenRequest(logId));

    [RelayCommand]
    private Task OpenPosition(ScheduleService.UnscheduledPosition pos)
    {
        var group = UnscheduledReport.FirstOrDefault(g => g.Positions.Contains(pos));
        ShowUnscheduled = false;
        return group is null ? Task.CompletedTask : _main.Navigate("log", new LogEditViewModel.OpenRequest(group.LogId, pos.Id));
    }

    [RelayCommand]
    private Task OpenGroup(UnscheduledGroup g) { ShowUnscheduled = false; return _main.Navigate("log", new LogEditViewModel.OpenRequest(g.LogId)); }

    [RelayCommand]
    private Task PrintSendRow(DayResultRow r) => r.Result.LogId is null ? Task.CompletedTask : PrintSend.ShowAsync(_main.State, _main.Tenant, r.Result.LogId);

    [RelayCommand]
    private Task PrintSendLog(LogRow r) => PrintSend.ShowAsync(_main.State, _main.Tenant, r.Log.Id);

    /// <summary>Print / send every ticked day together (oldest first).</summary>
    [RelayCommand]
    private Task PrintSendSelected()
    {
        var ids = Logs.Where(l => l.IsSelected).OrderBy(l => l.Log.ScheduleDate).Select(l => l.Log.Id).ToList();
        return ids.Count == 0 ? Task.CompletedTask : PrintSend.ShowAsync(_main.State, _main.Tenant, ids, null);
    }

    /// <summary>Right-click → Unschedule: this day and every day after it (never one day in the middle).</summary>
    [RelayCommand]
    private Task UnscheduleLog(LogRow r) => UnscheduleForward(r.Log.ScheduleDate, delete: false);

    /// <summary>Right-click → Delete: the same rule as Unschedule, so a day in the middle cannot be cut out.</summary>
    [RelayCommand]
    private Task DeleteLog(LogRow r) => UnscheduleForward(r.Log.ScheduleDate, delete: true);

    /// <summary>The Schedule menu's "Unschedule…": pick the first day, see what goes with it, confirm.</summary>
    [RelayCommand]
    public async Task UnscheduleFromDay()
    {
        var t = _main.State.Tenant; if (t is null) return;
        var days = (await Task.Run(() => _main.State.Schedule.ListVisibleLogs(t))).Select(l => l.ScheduleDate).OrderBy(d => d).ToList();
        if (days.Count == 0) { UnscheduleOk = false; UnscheduleMessage = "Nothing is scheduled."; return; }
        if (await UnscheduleDialog.PickAsync(days) is { } from) await UnscheduleForward(from, delete: false, alreadyConfirmed: true);
    }

    private async Task UnscheduleForward(DateOnly from, bool delete, bool alreadyConfirmed = false)
    {
        var t = _main.State.Tenant; if (t is null) return;
        try
        {
            var run = (await Task.Run(() => _main.State.Schedule.LogsFrom(t, from))).Select(l => l.ScheduleDate).ToList();
            if (run.Count == 0) return;
            var verb = delete ? "delete" : "unschedule";
            if (!alreadyConfirmed && !await Dialogs.ConfirmAsync(UnscheduleDialog.Describe(run, verb) + " The songs' play history is recomputed. Do you want to go ahead?",
                    delete ? "Delete" : "Unschedule", run.Count == 1 ? $"{(delete ? "Delete" : "Unschedule")} 1 day" : $"{(delete ? "Delete" : "Unschedule")} {run.Count} days")) return;
            var done = await Task.Run(() => _main.State.Schedule.UnscheduleFrom(t, from, null, true, delete));
            var fresh = await Task.Run(() => _main.State.Schedule.ListVisibleLogs(t));
            FillLogs(fresh); PruneResults(fresh);
            UnscheduleOk = true; UnscheduleMessage = $"{(delete ? "Deleted" : "Unscheduled")} {string.Join(", ", done.OrderBy(d => d).Select(d => d.ToString("yyyy-MM-dd")))}. The exported files stay as they are.";
        }
        catch (Exception e) { UnscheduleOk = false; UnscheduleMessage = e.Message; }
    }

    [RelayCommand]
    private async Task Generate()
    {
        if (!CanGenerate || StartDate is null || EndDate is null) return;
        Error = null; Results.Clear(); ExportFailures.Clear(); DayErrors.Clear(); Summary = ""; _skippedDays = _errorDays = 0; UnscheduledReport.Clear(); ShowUnscheduled = false;
        OnPropertyChanged(nameof(HasResults));
        var req = new ScheduleService.GenerateRequest
        {
            ScheduleDate = DateOnly.FromDateTime(StartDate.Value.Date), EndDate = DateOnly.FromDateTime(EndDate.Value.Date),
            StartTime = TimeOnly.FromTimeSpan(StartTime ?? TimeSpan.Zero), EndTime = TimeOnly.FromTimeSpan(EndTime ?? new TimeSpan(23, 59, 0)),
            ClockId = Clock?.Id ?? "",
            GridId = GridChoice?.Id ?? "",
        };
        if (req.EndDate < req.ScheduleDate) { Error = "end_date must be >= schedule_date"; return; }
        Tenant t;
        try { t = _main.Tenant; } catch (DomainException e) { Error = e.Message; return; }
        Generating = true; var total = DayCount; ProgressText = $"Scheduling day 1 of {total}…"; ProgressPct = 0;
        _cts = new CancellationTokenSource();
        var all = new List<ScheduleService.DayResult>();
        try
        {
            var progress = new Progress<(int Done, int Total)>(p => { ProgressPct = p.Total == 0 ? 0 : p.Done * 100.0 / p.Total; ProgressText = $"Scheduling day {Math.Min(p.Done + 1, p.Total)} of {p.Total}…"; });
            await _main.State.Schedule.GenerateAsync(t, req, r => OnUi(() => AddResult(r, all)), progress, _cts.Token);
        }
        catch (Exception e) { Error = e.Message.Length > 0 ? e.Message : "Generation failed."; }
        finally { Generating = false; if (GridChoices.Count > 0) GridChoice = GridChoices[0]; }   // a one-off grid choice does not stick to the next run
        // unscheduled report for created logs
        var created = all.Where(r => r.Status == "created" && r.LogId is not null).ToList();
        var groups = await Task.Run(() => created.Select(r =>
        {
            try { return new UnscheduledGroup { LogId = r.LogId!, Date = r.Date.ToString("yyyy-MM-dd"), Positions = _main.State.Schedule.Unscheduled(t, r.LogId!) }; }
            catch { return new UnscheduledGroup { LogId = r.LogId!, Date = r.Date.ToString("yyyy-MM-dd") }; }
        }).Where(g => g.Positions.Count > 0).ToList());
        UnscheduledReport.Clear();
        foreach (var g in groups) UnscheduledReport.Add(g);
        ShowUnscheduled = groups.Count > 0;
        var logs = await Task.Run(() => _main.State.Schedule.ListVisibleLogs(t));
        FillLogs(logs);
        var alive = logs.Select(l => l.Id).ToHashSet();   // a day unscheduled while this ran must not come back in the report
        foreach (var g in UnscheduledReport.Where(x => !alive.Contains(x.LogId)).ToList()) UnscheduledReport.Remove(g);
        if (UnscheduledReport.Count == 0) ShowUnscheduled = false;
    }

    /// <summary>A log that no longer exists must not stay in the "created" list or the unscheduled-positions report.</summary>
    private void PruneResults(List<ScheduleLog> logs)
    {
        var alive = logs.Select(l => l.Id).ToHashSet();
        foreach (var row in Results.Where(x => x.Result.LogId is not null && !alive.Contains(x.Result.LogId)).ToList()) Results.Remove(row);
        foreach (var g in UnscheduledReport.Where(x => !alive.Contains(x.LogId)).ToList()) UnscheduledReport.Remove(g);
        if (UnscheduledReport.Count == 0) ShowUnscheduled = false;
        var parts = new List<string>();
        if (Results.Count > 0) parts.Add($"✓ {Results.Count} created");
        if (_skippedDays > 0) parts.Add($"{_skippedDays} skipped");
        if (_errorDays > 0) parts.Add($"{_errorDays} errors");
        Summary = string.Join("   ", parts);
        OnPropertyChanged(nameof(HasResults));
    }

    private int _skippedDays, _errorDays;

    private void AddResult(ScheduleService.DayResult r, List<ScheduleService.DayResult> all)
    {
        all.Add(r);
        if (r.Status == "created" && r.LogId is not null)
        {
            Results.Add(new DayResultRow(r));
            try { _main.CloudBackups.QueueAuditUpload(_main.Tenant, r.LogId); } catch { /* advisory: a day is made whether or not support gets its audit */ }
        }
        foreach (var x in r.Exports.Where(x => !x.Ok)) ExportFailures.Add($"Export {x.Format} for {r.Date:yyyy-MM-dd} failed: {x.Error ?? "unknown error"}");
        if (r.Status == "error") DayErrors.Add($"{r.Date:yyyy-MM-dd}: {r.Error}");
        int c = all.Count(x => x.Status == "created"), s = all.Count(x => x.Status == "skipped"), e = all.Count(x => x.Status == "error");
        var parts = new List<string>();
        _skippedDays = s; _errorDays = e;
        if (c > 0) parts.Add($"✓ {c} created"); if (s > 0) parts.Add($"{s} skipped"); if (e > 0) parts.Add($"{e} errors");
        Summary = string.Join("   ", parts);
        OnPropertyChanged(nameof(HasResults));
    }

    // quick dates: the common cases take one click instead of a calendar
    [RelayCommand] private void StartToday() => StartDate = new DateTimeOffset(DateTime.Today);
    [RelayCommand] private void StartTomorrow() => StartDate = new DateTimeOffset(DateTime.Today.AddDays(1));
    [RelayCommand] private void EndSameDay() => EndDate = StartDate;
    [RelayCommand] private void EndWeek() { if (StartDate is { } d) EndDate = d.AddDays(6); }

    [RelayCommand]
    private void CancelGenerate() => _cts?.Cancel();

    [RelayCommand]
    private async Task Unschedule()
    {
        if (!CanUnschedule) return;
        var t = _main.State.Tenant;
        if (t is null) return;
        var picked = Logs.Where(l => l.IsSelected).Select(l => l.Log).ToList();
        var cats = Categories.Where(c => c.IsSelected).Select(c => c.Category.Id).ToList();
        bool wholeDay = Categories.All(c => c.IsSelected);   // every category ticked = the whole day: the log goes away completely
        // a day is never taken out alone: the earliest ticked day and every day after it
        var from = picked.Min(l => l.ScheduleDate);
        var run = (await Task.Run(() => _main.State.Schedule.LogsFrom(t, from))).Select(l => l.ScheduleDate).ToList();
        var extra = run.Count - picked.Count;
        var msg = UnscheduleDialog.Describe(run) + (wholeDay ? "" : " Only the ticked categories are cleared.") + " The songs' play history is recomputed. Do you want to go ahead?";
        if (!await Dialogs.ConfirmAsync(msg, "Unschedule", run.Count == 1 ? "Unschedule 1 day" : $"Unschedule {run.Count} days")) return;
        Unscheduling = true; UnscheduleMessage = null;
        var failures = new List<string>();
        var cleared = new List<DateOnly>();
        await Task.Run(() =>
        {
            try { cleared = _main.State.Schedule.UnscheduleFrom(t, from, cats, wholeDay); }
            catch (Exception e) { failures.Add(e.Message); }
        });
        Unscheduling = false;
        if (failures.Count > 0) { UnscheduleOk = false; UnscheduleMessage = "Stopped: " + string.Join("; ", failures); }
        else
        {
            var doneMsg = $"Done: unscheduled {string.Join(", ", cleared.OrderBy(d => d).Select(d => d.ToString("yyyy-MM-dd")))}. The exported files stay as they are.";
            UnscheduleOk = true; UnscheduleMessage = doneMsg;
            _ = Task.Delay(15000).ContinueWith(_ => OnUi(() => { if (UnscheduleMessage == doneMsg) UnscheduleMessage = null; }));
        }
        foreach (var l in Logs) l.IsSelected = false;
        try { var fresh = await Task.Run(() => _main.State.Schedule.ListVisibleLogs(t)); FillLogs(fresh); PruneResults(fresh); } catch (Exception e) { UnscheduleOk = false; UnscheduleMessage = "Unscheduled, but the log list could not be refreshed: " + e.Message; }
    }
}
