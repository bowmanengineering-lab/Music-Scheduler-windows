using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Platform.Storage;
using MusicDirector.Core.Import;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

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

    public bool ShareLibrary { get => !OwnLibrary; set => OwnLibrary = !value; }
    public bool CanRun => !Working && FilePath.Trim().Length > 0;
    public bool CanImport => CanRun && Previewed;
    public bool CanCancel => Working;

    partial void OnFilePathChanged(string value) { Previewed = false; Notify(); }
    partial void OnStationNameChanged(string value) => Previewed = false;
    partial void OnOwnLibraryChanged(bool value) { Previewed = false; OnPropertyChanged(nameof(ShareLibrary)); }
    partial void OnHistoryDaysChanged(decimal value) => Previewed = false;
    partial void OnWorkingChanged(bool value) => Notify();
    partial void OnPreviewedChanged(bool value) => Notify();
    private void Notify() { foreach (var p in new[] { nameof(CanRun), nameof(CanImport), nameof(CanCancel), nameof(CanLink) }) OnPropertyChanged(p); }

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
        Error = null; Report = ""; Status = "Reading the backup (this takes a moment)…"; Working = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token; var path = FilePath.Trim(); var opts = Options(); var db = _main.State.Db; var current = _main.State.Tenant;   // may be none: an own library does not need one
        try
        {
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
            OnUi(() => _main.RefreshStations());
            if (await Dialogs.ConfirmAsync(res.Message + "\n\nSwitch to the new station now? (Then use \"Link audio files by cut id\" to point its songs at their files.)", "Station created", "Switch to it", "Stay here"))
                _main.State.SetStation(res.StationId);
        }
        catch (NatMusException e) { Error = e.Message; Status = ""; }
        catch (DomainException e) { Error = e.Message; Status = ""; }
        catch (OperationCanceledException) { Status = "Stopped; nothing was created."; }
        catch (Exception e) { Error = "Import failed, nothing was created: " + e.Message; Status = ""; }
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
