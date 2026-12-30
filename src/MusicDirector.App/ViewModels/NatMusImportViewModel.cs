using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Platform.Storage;
using MusicDirector.Core.Import;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

/// <summary>A station the update mode can apply a newer backup to.</summary>
public sealed record UpdateStationChoice(string Id, string Name, string GroupId, string Note)
{
    public string Label => Note.Length > 0 ? $"{Name}  ({Note})" : Name;
}

/// <summary>The "Import from Natural Music" section of Utils: preview and import a Natural Music backup as a new station, then link the audio files of its
/// songs by cut id. These are operations, not saved settings (the choices are asked for each time), so there is no Save button here.</summary>
public sealed partial class NatMusImportViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public NatMusImportViewModel(MainViewModel main) { _main = main; }

    [ObservableProperty] private string _filePath = "";
    [ObservableProperty] private string _stationName = "";
    [ObservableProperty] private bool _ownLibrary = true;
    [ObservableProperty] private decimal _historyDays = 90;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _report = "";
    [ObservableProperty] private bool _working;
    [ObservableProperty] private bool _previewed;
    private CancellationTokenSource? _cts;

    // ── update mode: a newer backup applied to a station an older one made ──
    [ObservableProperty] private bool _updateMode;
    [ObservableProperty] private UpdateStationChoice? _updateStation;
    [ObservableProperty] private bool _updateClocks;
    [ObservableProperty] private bool _updateRules;
    [ObservableProperty] private bool _switchOffMissing;
    /// <summary>The backup is from another station than the one the station was imported from, and that is meant.</summary>
    [ObservableProperty] private bool _allowDifferentStation;
    /// <summary>Red text above the report: an older backup, or one of another station.</summary>
    [ObservableProperty] private string _alert = "";
    private NatMusUpdatePreview? _lastUpdate;
    public System.Collections.ObjectModel.ObservableCollection<UpdateStationChoice> UpdateStations { get; } = new();
    public bool CreateMode { get => !UpdateMode; set => UpdateMode = !value; }
    public string RunLabel => UpdateMode ? "Update the station…" : "Import as a new station…";
    partial void OnUpdateModeChanged(bool value)
    {
        Previewed = false; Report = ""; Status = "";
        OnPropertyChanged(nameof(CreateMode)); OnPropertyChanged(nameof(RunLabel));
        if (value) LoadUpdateStations();
    }
    partial void OnUpdateStationChanged(UpdateStationChoice? value) { Previewed = false; LengthsReady = false; GridDatesReady = false; OnPropertyChanged(nameof(CanLengths)); OnPropertyChanged(nameof(CanLengthsApply)); OnPropertyChanged(nameof(CanGridDatesApply)); }
    partial void OnUpdateClocksChanged(bool value) => Previewed = false;
    partial void OnUpdateRulesChanged(bool value) => Previewed = false;
    partial void OnSwitchOffMissingChanged(bool value) => Previewed = false;
    partial void OnAllowDifferentStationChanged(bool value) => Previewed = false;

    private void LoadUpdateStations()
    {
        UpdateStations.Clear();
        try
        {
            var imp = new NatMusImporter(_main.State.Db);
            foreach (var s in _main.State.Stations.ListStations().OrderBy(x => x.Station.Name))
            {
                if (s.GroupId is null) continue;
                var m = imp.GetMarker(s.Station.Id);
                UpdateStations.Add(new UpdateStationChoice(s.Station.Id, s.Station.Name, s.GroupId, m is null ? "no import record: matched by cut id and title" : m.Text));
            }
        }
        catch (Exception e) { Error = e.Message; }
        UpdateStation = UpdateStations.FirstOrDefault(x => x.Id == _main.State.Tenant?.StationId) ?? UpdateStations.FirstOrDefault();
    }

    private NatMusUpdateOptions UpdateOptions() => new() { HistoryDays = (int)Math.Clamp(HistoryDays, 0, 3650), ReimportClocks = UpdateClocks, ReimportRules = UpdateRules, SwitchOffMissing = SwitchOffMissing, AllowDifferentStation = AllowDifferentStation };

    private Tenant? UpdateTarget() => UpdateStation is { } u ? _main.State.Stations.TenantFor(u.Id) : null;

    private static string UpdateText(NatMusUpdatePreview p)
    {
        var sb = new System.Text.StringBuilder(p.Summary());
        void Section(string title, IReadOnlyCollection<string> lines) { if (lines.Count == 0) return; sb.AppendLine().AppendLine().AppendLine(title); foreach (var l in lines) sb.AppendLine("  • " + l); }
        Section("EXAMPLES", p.Examples.Take(30).ToList());
        Section("NOT IN THE NEWER BACKUP (kept)", p.NotInBackup);
        Section("DELETED IN THE APP, NOT RESTORED", p.DeletedInApp);
        Section("SWITCH-OFF SKIPPED", p.SwitchOffSkipped);
        Section("CLOCKS AND GRIDS KEPT", p.ClocksKept);
        Section("IMPORTED RULES KEPT", p.RulesKeptEdited);
        Section("CHECK THESE", p.Warnings);
        return sb.ToString().TrimEnd();
    }

    public bool ShareLibrary { get => !OwnLibrary; set => OwnLibrary = !value; }
    public bool CanRun => !Working && FilePath.Trim().Length > 0;
    public bool CanImport => CanRun && Previewed && (!UpdateMode || UpdateStation is not null);
    public bool CanCancel => Working;

    partial void OnFilePathChanged(string value) { Previewed = false; LengthsReady = false; GridDatesReady = false; Notify(); OnPropertyChanged(nameof(CanLengths)); }
    partial void OnStationNameChanged(string value) => Previewed = false;
    partial void OnOwnLibraryChanged(bool value) { Previewed = false; OnPropertyChanged(nameof(ShareLibrary)); }
    partial void OnHistoryDaysChanged(decimal value) => Previewed = false;
    partial void OnWorkingChanged(bool value) => Notify();
    partial void OnPreviewedChanged(bool value) => Notify();
    private void Notify() { foreach (var p in new[] { nameof(CanRun), nameof(CanImport), nameof(CanCancel), nameof(CanLink), nameof(CanLengths), nameof(CanLengthsApply), nameof(CanGridDatesApply) }) OnPropertyChanged(p); }

    private NatMusOptions Options() => new() { StationName = StationName, OwnLibrary = OwnLibrary, HistoryDays = (int)Math.Clamp(HistoryDays, 0, 3650) };

    [RelayCommand]
    private async Task Browse()
    {
        var types = new[] { new FilePickerFileType("Natural Music backup") { Patterns = new[] { "*.zip", "*.nmd", "*.NMD" } } };
        var p = await Dialogs.PickFileAsync("Natural Music backup (.zip) or database (.NMD)", types, FilePath);
        if (p is not null) FilePath = p;
    }

    [RelayCommand]
    private void CancelRun() => _cts?.Cancel();

    [RelayCommand]
    private async Task Preview()
    {
        if (!CanRun) return;
        Error = null; Report = ""; Alert = ""; _lastUpdate = null; Status = "Reading the backup (this takes a moment)…"; Working = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var opts = Options(); var db = _main.State.Db; var current = _main.State.Tenant;   // may be none: an own library does not need one
        try
        {
            if (UpdateMode)
            {
                var target = UpdateTarget();
                if (target is null) { Error = "Pick the station to update."; Status = ""; return; }
                var up = await Task.Run(() => { using var usrc = NatMusFileSource.Open(path); return new NatMusImporter(db).PreviewUpdate(usrc, target, UpdateOptions(), ct); }, ct);
                Report = UpdateText(up); _lastUpdate = up;
                Alert = up.OlderBackup ? "This backup is OLDER than the one this station was last imported from or updated with." : "";
                Status = up.AnyChange || up.ClocksReplaced || up.RulesReplaced ? "Preview done. Nothing has been changed." : "Preview done: the station is already up to date with this backup.";
                Previewed = true;
                return;
            }
            var prev = await Task.Run(() =>
            {
                using var src = NatMusFileSource.Open(path);
                return new NatMusImporter(db).Preview(src, opts, current, ct);
            }, ct);
            if (StationName.Trim().Length == 0 && prev.PlannedStationName.Length > 0) { var keep = prev.PlannedStationName; StationName = keep; }
            Report = PreviewText(prev);
            Status = prev.NameTaken ? $"A station named \"{prev.PlannedStationName}\" already exists; pick another name." : "Preview done. Nothing has been changed.";
            Previewed = !prev.NameTaken;
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped."; }
        catch (Exception e) { Error = e.Message; Status = ""; }
        finally { Working = false; }
    }

    private static string PreviewText(NatMusPreview p)
    {
        var sb = new System.Text.StringBuilder(p.Summary());
        void Section(string title, IReadOnlyCollection<string> lines) { if (lines.Count == 0) return; sb.AppendLine().AppendLine().AppendLine(title); foreach (var l in lines) sb.AppendLine("  • " + l); }
        Section("CHECK THESE", p.Warnings);
        Section("NOT IMPORTED", p.Skipped);
        Section("RULES", p.RuleReport);
        return sb.ToString().TrimEnd();
    }

    [RelayCommand]
    private async Task Import()
    {
        if (!CanImport) return;
        if (UpdateMode) { await RunUpdate(); return; }
        var current = _main.State.Tenant;
        if (!OwnLibrary && current is null) { Error = "Sharing a library needs a station to be selected first (it names the group). Pick a station, or import into a library of its own."; return; }
        var name = StationName.Trim();
        var where = OwnLibrary ? "in a new group of its own, with its own library" : "in the current group, adding its songs, artists and categories to that group's shared library";
        if (!await Dialogs.ConfirmAsync($"Create the station \"{name}\" {where}?\n\nExisting stations are not changed. The station needs a license before it can be scheduled, printed or exported.", "Import from Natural Music", "Import")) return;
        Error = null; Working = true; Status = "Reading the backup…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var opts = Options(); var db = _main.State.Db; var tenant = current;
        var progress = new Progress<string>(s => Status = s);
        try
        {
            var res = await Task.Run(() =>
            {
                using var src = NatMusFileSource.Open(path);
                return new NatMusImporter(db).Import(src, tenant, opts, progress, ct);
            }, ct);
            Status = res.Message;
            Notice = res.Message;
            Previewed = false;
            OnUi(() => { _main.RefreshStations(); _main.RequestLicenseCheckSoon(); });
            if (await Dialogs.ConfirmAsync(res.Message + "\n\nSwitch to the new station now? (Then use \"Link audio files by cut id\" to point its songs at their files.)", "Station created", "Switch to it", "Stay here"))
                _main.State.SetStation(res.StationId);
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped; nothing was created."; }
        catch (Exception e) { Error = "Import failed, nothing was created: " + e.Message; Status = ""; }
        finally { Working = false; }
    }

    // ── one-time: planned break and news lengths for clocks imported before they carried them ──
    [ObservableProperty] private bool _lengthsReady;
    public bool CanLengths => !Working && UpdateStation is not null && FilePath.Trim().Length > 0;
    partial void OnLengthsReadyChanged(bool value) => OnPropertyChanged(nameof(CanLengthsApply));
    public bool CanLengthsApply => CanLengths && LengthsReady;

    [RelayCommand]
    private async Task PreviewLengths()
    {
        if (!CanLengths) return;
        var target = UpdateTarget();
        if (target is null) { Error = "Pick the station."; return; }
        Error = null; Report = ""; Alert = ""; LengthsReady = false; Working = true; Status = "Reading the backup…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var db = _main.State.Db;
        try
        {
            var p = await Task.Run(() => { using var src = NatMusFileSource.Open(path); return new NatMusImporter(db).PreviewLengths(src, target, ct); }, ct);
            var sb = new System.Text.StringBuilder(p.Summary());
            if (p.Examples.Count > 0) { sb.AppendLine().AppendLine().AppendLine("EXAMPLES"); foreach (var e in p.Examples) sb.AppendLine("  • " + e); }
            if (p.Skipped.Count > 0) { sb.AppendLine().AppendLine().AppendLine("LEFT ALONE"); foreach (var e in p.Skipped.Take(40)) sb.AppendLine("  • " + e); }
            Report = sb.ToString().TrimEnd();
            Status = p.AnyChange ? "Preview done. Nothing has been changed." : "Preview done: there is nothing to set (the clocks already have their lengths, or none came from the import).";
            LengthsReady = p.AnyChange;
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped."; }
        catch (Exception e) { Error = e.Message; Status = ""; }
        finally { Working = false; }
    }

    [RelayCommand]
    private async Task ApplyLengths()
    {
        if (!CanLengthsApply) return;
        var target = UpdateTarget();
        if (target is null) { Error = "Pick the station."; return; }
        if (!await Dialogs.ConfirmAsync($"Set the planned break and news lengths on the imported clocks of \"{target.StationName}\"?\n\nOnly clocks still as the import made them are touched; nothing else changes. It can be run again safely.", "Planned lengths", "Apply")) return;
        Error = null; Working = true; Status = "Reading the backup…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var db = _main.State.Db;
        try
        {
            var p = await Task.Run(() => { using var src = NatMusFileSource.Open(path); return new NatMusImporter(db).ApplyLengths(src, target, ct); }, ct);
            Report = p.Summary(); Status = Notice = $"Set {p.PositionsGivenLength} planned lengths in {p.ClocksUpdated} clocks of {target.StationName}.";
            LengthsReady = false;
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped; nothing was changed."; }
        catch (Exception e) { Error = "Nothing was changed: " + e.Message; Status = ""; }
        finally { Working = false; }
    }

    // ── one-time: the backup's dated setups assigned to the imported week grids ──
    [ObservableProperty] private bool _gridDatesReady;
    partial void OnGridDatesReadyChanged(bool value) => OnPropertyChanged(nameof(CanGridDatesApply));
    public bool CanGridDatesApply => CanLengths && GridDatesReady;

    [RelayCommand]
    private async Task PreviewGridDates()
    {
        if (!CanLengths) return;
        var target = UpdateTarget();
        if (target is null) { Error = "Pick the station."; return; }
        Error = null; Report = ""; Alert = ""; GridDatesReady = false; Working = true; Status = "Reading the backup…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var db = _main.State.Db;
        try
        {
            var p = await Task.Run(() => { using var src = NatMusFileSource.Open(path); return new NatMusImporter(db).PreviewGridDates(src, target, ct); }, ct);
            var sb = new System.Text.StringBuilder(p.Summary());
            if (p.Lines.Count > 0) { sb.AppendLine().AppendLine().AppendLine("DATES"); foreach (var e in p.Lines.Take(60)) sb.AppendLine("  • " + e); }
            if (p.Skipped.Count > 0) { sb.AppendLine().AppendLine().AppendLine("LEFT OUT"); foreach (var e in p.Skipped.Take(40)) sb.AppendLine("  • " + e); }
            Report = sb.ToString().TrimEnd();
            Status = p.AnyChange ? "Preview done. Nothing has been changed." : "Preview done: there are no dates to assign.";
            GridDatesReady = p.AnyChange;
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped."; }
        catch (Exception e) { Error = e.Message; Status = ""; }
        finally { Working = false; }
    }

    [RelayCommand]
    private async Task ApplyGridDates()
    {
        if (!CanGridDatesApply) return;
        var target = UpdateTarget();
        if (target is null) { Error = "Pick the station."; return; }
        if (!await Dialogs.ConfirmAsync($"Assign the backup's dated setups to the imported week grids of \"{target.StationName}\"?\n\nOnly dates are added (see the Log Grid page); dates you entered yourself are never touched, and it can be run again safely.", "Grid dates", "Assign")) return;
        Error = null; Working = true; Status = "Reading the backup…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var db = _main.State.Db;
        try
        {
            var p = await Task.Run(() => { using var src = NatMusFileSource.Open(path); return new NatMusImporter(db).ApplyGridDates(src, target, ct); }, ct);
            Report = p.Summary(); Status = Notice = $"Assigned {p.Added} dated setups on {target.StationName}.";
            GridDatesReady = false;
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped; nothing was changed."; }
        catch (Exception e) { Error = "Nothing was changed: " + e.Message; Status = ""; }
        finally { Working = false; }
    }

    private async Task RunUpdate()
    {
        var target = UpdateTarget();
        if (target is null) { Error = "Pick the station to update."; return; }
        var warn = new System.Text.StringBuilder($"Apply this backup to \"{target.StationName}\"?\n\nNew songs, artists and categories are added; a song field changes only if you have not changed it in the app. Songs, files and plays are never deleted.");
        if (_lastUpdate is { } lu)
        {
            warn.Append($"\n\nAs previewed: {lu.SongsAdded} songs added, {lu.SongsChanged} changed, {lu.PlaysToAdd} plays added");
            if (UpdateClocks) warn.Append($", {lu.ClocksNew} clocks and {lu.WeekGridsNew} grids replaced ({lu.LogEntriesUnlinked} log entries lose their clock link)");
            if (UpdateRules) warn.Append($", {lu.RulesNew} imported rules replaced");
            if (SwitchOffMissing) warn.Append($", {lu.SongsSwitchedOff} songs switched off");
            warn.Append('.');
            if (lu.OlderBackup) warn.Append("\n\nWARNING: this backup is OLDER than the one the station was last imported from or updated with.");
            if (lu.Legacy) warn.Append("\n\nThis station has no record of what was imported: only blank fields are filled this time, and what was imported is recorded for later updates.");
        }
        if (UpdateClocks) warn.Append("\n\nCLOCKS AND WEEK GRIDS WILL BE REPLACED by the backup's (the station's own are lost).");
        if (UpdateRules) warn.Append("\n\nThe IMPORTED RULES will be replaced by the backup's; rules you added yourself are kept.");
        if (SwitchOffMissing) warn.Append("\n\nSongs the newer backup no longer has will be switched off.");
        if (!await Dialogs.ConfirmAsync(warn.ToString(), "Update from Natural Music", "Update")) return;
        Error = null; Working = true; Status = "Reading the backup…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var db = _main.State.Db; var opts = UpdateOptions();
        var progress = new Progress<string>(s => Status = s);
        try
        {
            var r = await Task.Run(() => { using var src = NatMusFileSource.Open(path); return new NatMusImporter(db).Update(src, target, opts, progress, ct); }, ct);
            Report = UpdateText(r);
            Status = Notice = $"Updated {target.StationName}: {r.SongsAdded} songs added, {r.SongsChanged} changed, {r.PlaysToAdd} plays added.";
            Previewed = false;
            _main.RequestLicenseCheckSoon();
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped; nothing was changed."; }
        catch (Exception e) { Error = "The update failed, nothing was changed: " + e.Message; Status = ""; }
        finally { Working = false; }
    }

    // ── Step 2: link audio files ──

    [ObservableProperty] private string _audioFolder = "";
    [ObservableProperty] private string _linkReport = "";
    [ObservableProperty] private bool _linkReady;
    /// <summary>Also link the matches that need review (a short or all-digit cut id found only as a word in a file name). Off unless ticked.</summary>
    [ObservableProperty] private bool _linkReview;
    private NatMusAudioLinker.LinkPlan? _linkPlan;

    public bool CanLink => !Working && AudioFolder.Trim().Length > 0;
    partial void OnAudioFolderChanged(string value) { LinkReady = false; _linkPlan = null; OnPropertyChanged(nameof(CanLink)); }

    [RelayCommand]
    private async Task BrowseAudio()
    {
        var p = await Dialogs.PickFolderAsync("Folder with the audio files", AudioFolder.Length > 0 ? AudioFolder : _main.State.Settings.MusicFolder);
        if (p is not null) AudioFolder = p;
    }

    [RelayCommand]
    private async Task PreviewLink()
    {
        if (!CanLink) return;
        var tenant = _main.State.Tenant;
        if (tenant is null) { Error = "No station is selected. Switch to the station whose songs should get their files."; return; }
        Error = null; LinkReport = ""; LinkReady = false; Working = true; Status = "Looking through the folder…";
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var folder = AudioFolder.Trim(); var db = _main.State.Db; var music = _main.State.Settings.MusicFolder;
        try
        {
            var plan = await Task.Run(() => new NatMusAudioLinker(db).Preview(tenant, folder, ct, music), ct);
            _linkPlan = plan;
            var sb = new System.Text.StringBuilder(plan.Summary + $"  (library of {tenant.StationName}'s group)");
            void Section(string title, IEnumerable<string> lines, int max = 200) { var l = lines.ToList(); if (l.Count == 0) return; sb.AppendLine().AppendLine().AppendLine(title); foreach (var x in l.Take(max)) sb.AppendLine("  • " + x); if (l.Count > max) sb.AppendLine($"  … and {l.Count - max} more"); }
            Section("CHECK", plan.Warnings);
            Section("WILL BE LINKED", plan.Matches.Select(m => $"{m.Artist} - {m.Title}  ->  {m.File}  ({m.How})"));
            Section("NEEDS REVIEW (not linked unless you tick the box below)", plan.NeedsReview.Select(m => $"{m.Artist} - {m.Title}  [{m.CutId}]  ->  {m.File}  ({m.How})"));
            Section("AMBIGUOUS (skipped)", plan.Ambiguous.Select(m => $"{m.Artist} - {m.Title}  [{m.CutId}]: {m.Reason}"));
            Section("NO FILE FOUND", plan.Missing.Select(m => $"{m.Artist} - {m.Title}  [{m.CutId}]"), 100);
            LinkReport = sb.ToString().TrimEnd();
            LinkReady = plan.Matches.Count > 0 || plan.NeedsReview.Count > 0;
            Status = "Preview done. No song has been changed.";
        }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped."; }
        catch (Exception e) { Error = e.Message; Status = ""; }
        finally { Working = false; }
    }

    [RelayCommand]
    private async Task ApplyLink()
    {
        if (_linkPlan is not { } plan) return;
        var review = LinkReview ? plan.NeedsReview.Select(m => m.SongId).ToList() : new List<string>();
        var count = plan.Matches.Count + review.Count;
        if (count == 0) return;
        if (!await Dialogs.ConfirmAsync($"Set the audio file of {count} songs of {plan.Tenant.StationName}'s library? Songs that already have a file are not changed.", "Link audio files", "Link")) return;
        Error = null; Working = true;
        var db = _main.State.Db;
        try
        {
            var n = await Task.Run(() => new NatMusAudioLinker(db).Apply(plan, review));
            Status = Notice = $"Linked {n} songs to their files.";
            LinkReady = false; _linkPlan = null;
        }
        catch (Exception e) { Error = e.Message; }
        finally { Working = false; }
    }
}
