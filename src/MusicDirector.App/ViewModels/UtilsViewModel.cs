using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Text.Json.Nodes;
using MusicDirector.Core.CloudBackup;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

/// <summary>One line of the backup list.</summary>
public sealed class BackupRow
{
    public CloudBackupInfo Info { get; }
    public BackupRow(CloudBackupInfo info) => Info = info;
    public string When => Info.CreatedAt.ToLocalTime().ToString("ddd d MMM yyyy, HH:mm");
    public string Size => Info.SizeBytes >= 1_048_576 ? $"{Info.SizeBytes / 1_048_576.0:0.0} MB" : $"{Math.Max(1, Info.SizeBytes / 1024)} KB";
    public string Label => (Info.Label ?? "") + (Info.Mine || string.IsNullOrWhiteSpace(Info.Machine) ? "" : ((Info.Label ?? "").Length > 0 ? " · " : "") + "from " + Info.Machine);
}

/// <summary>One recorded unscheduled play.</summary>
public sealed record ExtraRow(string Id, string When, string Title, string Artist, string Source);

/// <summary>One line of the watched-folder activity list.</summary>
public sealed class WatchEventRow
{
    public MusicDirector.Core.Models.WatchEvent Event { get; }
    public string Category { get; }
    public WatchEventRow(MusicDirector.Core.Models.WatchEvent e, string category) { Event = e; Category = category; }
    public string When => DateTime.SpecifyKind(Event.At, DateTimeKind.Utc).ToLocalTime().ToString("ddd d MMM, HH:mm");
    public string Mark => Event.Kind switch { "imported" => "+", "analysed" => "✓", "problem" => "!", "folder-missing" => "?", _ => "–" };
    public string Kind => Event.Kind switch { "imported" => "added", "analysed" => "analysed", "skipped" => "skipped", "folder-missing" => "folder missing", _ => "problem" };
    public string Text => Event.Message;
    public string File => string.IsNullOrEmpty(Event.Path) ? "" : System.IO.Path.GetFileName(Event.Path);
}

/// <summary>Utils: things that look after the installation itself. Today: cloud backup and restore.</summary>
public sealed partial class UtilsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private CloudBackupManager Cloud => _main.CloudBackups;

    public ObservableCollection<BackupRow> Backups { get; } = new();
    [ObservableProperty] private bool _available;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _lastBackupText = "";
    [ObservableProperty] private string _keepText = "";
    [ObservableProperty] private bool _working;
    [ObservableProperty] private string _workingText = "";

    public bool HasBackups => Backups.Count > 0;

    // ── automatic scheduling ──
    private AutoScheduleManager Auto => _main.AutoSchedule;
    private AppState.Prefs AutoPrefs => _main.State.Preferences;
    public bool AutoEnabled
    {
        get => AutoPrefs.AutoScheduleEnabled;
        set
        {
            if (AutoPrefs.AutoScheduleEnabled == value) return;
            AutoPrefs.AutoScheduleEnabled = value;
            // switched on after today's time has passed: the first automatic run is tomorrow's (Run now is there for an immediate one)
            if (value && AutoScheduleManager.TryParseTime(AutoPrefs.AutoScheduleTime, out var at) && DateTime.Now.TimeOfDay >= at.ToTimeSpan()) AutoPrefs.AutoScheduleLastRun = DateTime.Today.ToString("yyyy-MM-dd");
            _main.State.SavePrefs(); OnPropertyChanged(); OnPropertyChanged(nameof(AutoStatus));
        }
    }
    public string AutoTime
    {
        get => AutoPrefs.AutoScheduleTime;
        set
        {
            if (!AutoScheduleManager.TryParseTime(value, out var t)) { OnPropertyChanged(); AutoError = "Enter the time as HH:MM, for example 02:00."; return; }
            AutoError = null; AutoPrefs.AutoScheduleTime = t.ToString("HH:mm"); _main.State.SavePrefs(); OnPropertyChanged(); OnPropertyChanged(nameof(AutoStatus));
        }
    }
    public decimal AutoDays { get => AutoPrefs.AutoScheduleDays; set { var d = (int)Math.Clamp(value, 1, 31); if (AutoPrefs.AutoScheduleDays == d) return; AutoPrefs.AutoScheduleDays = d; _main.State.SavePrefs(); OnPropertyChanged(); OnPropertyChanged(nameof(AutoStatus)); } }
    public bool AutoMon { get => AutoDay(1); set => SetAutoDay(1, value, nameof(AutoMon)); }
    public bool AutoTue { get => AutoDay(2); set => SetAutoDay(2, value, nameof(AutoTue)); }
    public bool AutoWed { get => AutoDay(3); set => SetAutoDay(3, value, nameof(AutoWed)); }
    public bool AutoThu { get => AutoDay(4); set => SetAutoDay(4, value, nameof(AutoThu)); }
    public bool AutoFri { get => AutoDay(5); set => SetAutoDay(5, value, nameof(AutoFri)); }
    public bool AutoSat { get => AutoDay(6); set => SetAutoDay(6, value, nameof(AutoSat)); }
    public bool AutoSun { get => AutoDay(0); set => SetAutoDay(0, value, nameof(AutoSun)); }
    private bool AutoDay(int d) => (AutoPrefs.AutoScheduleWeekdays & 127) == 0 || (AutoPrefs.AutoScheduleWeekdays & (1 << d)) != 0;
    private void SetAutoDay(int d, bool on, string name)
    {
        var mask = (AutoPrefs.AutoScheduleWeekdays & 127) == 0 ? 127 : AutoPrefs.AutoScheduleWeekdays & 127;
        var next = on ? mask | (1 << d) : mask & ~(1 << d);
        if (next == 0) { OnPropertyChanged(name); return; }   // at least one day stays on (untick the main box to stop it)
        if (next == mask) return;
        AutoPrefs.AutoScheduleWeekdays = next; _main.State.SavePrefs(); OnPropertyChanged(name);
    }
    public bool AutoCatchUp { get => AutoPrefs.AutoScheduleCatchUp; set { if (AutoPrefs.AutoScheduleCatchUp == value) return; AutoPrefs.AutoScheduleCatchUp = value; _main.State.SavePrefs(); OnPropertyChanged(); } }
    [ObservableProperty] private string? _autoError;
    public bool AutoBusy => Auto.Busy;
    public string AutoStatus =>
        (AutoPrefs.AutoScheduleEnabled
            ? $"On: at {AutoPrefs.AutoScheduleTime} every day, the next {AutoPrefs.AutoScheduleDays} day{(AutoPrefs.AutoScheduleDays == 1 ? "" : "s")} from tomorrow that {(AutoPrefs.AutoScheduleDays == 1 ? "has" : "have")} no log {(AutoPrefs.AutoScheduleDays == 1 ? "is" : "are")} scheduled and exported. A day that already has a log is left alone."
            : "Off.")
        + (string.IsNullOrEmpty(AutoPrefs.AutoScheduleLastResult) ? "" : "\nLast run: " + AutoPrefs.AutoScheduleLastResult);
    [RelayCommand]
    private async Task AutoRunNow()
    {
        OnPropertyChanged(nameof(AutoBusy));
        await Auto.RunAsync(how: "run now");
        OnUi(() => { OnPropertyChanged(nameof(AutoStatus)); OnPropertyChanged(nameof(AutoBusy)); });
    }

    // ── chunk files (CART / SCOT) ──
    public ObservableCollection<NamedChoice> ChunkCategories { get; } = new();
    [ObservableProperty] private NamedChoice? _chunkCategory;
    [ObservableProperty] private bool _chunkAllowOutside = true;
    [ObservableProperty] private bool _chunkReplaceAll;   // every selected song, not only those missing a value
    [ObservableProperty] private bool _chunkBusy;
    [ObservableProperty] private string _chunkStatus = "";
    public ObservableCollection<string> ChunkProblems { get; } = new();
    public bool HasChunkProblems => ChunkProblems.Count > 0;
    private CancellationTokenSource? _chunkCts;

    private void LoadChunkCategories()
    {
        var keep = ChunkCategory?.Id;
        ChunkCategories.Clear(); ChunkCategories.Add(new NamedChoice("", "All songs"));
        try { foreach (var c in _main.State.Library.ListCategories(_main.Tenant).OrderBy(x => x.Name)) ChunkCategories.Add(new NamedChoice(c.Id, c.Name)); } catch { }
        ChunkCategory = ChunkCategories.FirstOrDefault(x => x.Id == keep) ?? ChunkCategories[0];
    }

    private async Task RunChunks(bool dryRun)
    {
        if (ChunkBusy) return;
        ChunkBusy = true; ChunkProblems.Clear(); OnPropertyChanged(nameof(HasChunkProblems));
        ChunkStatus = dryRun ? "Checking…" : "Writing…";
        _chunkCts = new CancellationTokenSource();
        var cat = string.IsNullOrEmpty(ChunkCategory?.Id) ? null : ChunkCategory!.Id;
        var progress = new Progress<MusicDirector.Core.Services.ChunkSyncProgress>(p => ChunkStatus = $"{(dryRun ? "Checking" : "Writing")}… {p.Done} of {p.Total}  {p.Title}");
        try
        {
            var r = await _main.State.ChunkSync.RunAsync(_main.Tenant, cat, dryRun, _main.State.Settings.MusicFolder, ChunkAllowOutside, progress, _chunkCts.Token, 8, ChunkReplaceAll);
            if (r.Busy) { ChunkStatus = MusicDirector.Core.Services.ChunkSyncService.Summarize(r); return; }
            ChunkStatus = (r.Cancelled ? "Stopped. " : "") + (dryRun
                ? $"{r.Checked} WAV songs looked at: {r.Complete} already complete, {r.Written} need chunk data ({r.CartChunksAdded} of them have no CART chunk), {r.Skipped} skipped, {r.Failed} with problems. Nothing was changed."
                : $"{r.Checked} WAV songs looked at: {r.Written} files updated ({r.CartChunksAdded} got a new CART chunk), {r.Complete} already complete, {r.Skipped} skipped, {r.Failed} with problems.");
            foreach (var line in r.Problems.Take(200)) ChunkProblems.Add(line);
            OnPropertyChanged(nameof(HasChunkProblems));
        }
        catch (Exception e) { ChunkStatus = "Failed: " + e.Message; }
        finally { ChunkBusy = false; }
    }

    [RelayCommand] private Task CheckChunks() => RunChunks(true);
    /// <summary>"Write missing chunk data" also writes MP3 tags, library-wide: the confirmation says so, with the counts.</summary>
    [RelayCommand]
    private async Task WriteChunks()
    {
        var cat = string.IsNullOrEmpty(ChunkCategory?.Id) ? null : ChunkCategory!.Id;
        var n = await Task.Run(() => _main.State.ChunkSync.CountAudioFilesInCategory(_main.Tenant, cat));
        var scope = cat is null ? "the whole library" : "the category \"" + ChunkCategory!.Label + "\"";
        var what = ChunkReplaceAll
            ? "\"Run ALL selected songs\" is ticked: " + MusicDirector.Core.Services.ChunkSyncService.WriteScopeText + " WAV intro and EOM already in a file are replaced by the library's."
            : "Only values a file does not have yet are filled in (an empty chunk value, an empty tag); nothing already in a file is replaced. WAV files without CART/SCOT chunks get them.";
        if (!await Dialogs.ConfirmAsync($"This writes into the audio files of {scope}: up to {n.Wav} WAV file{(n.Wav == 1 ? "" : "s")} (CART/SCOT chunks) and up to {n.Mp3} MP3 file{(n.Mp3 == 1 ? "" : "s")} (ID3 tags: title, artist, album, genre, year, BPM).\n\n{what}\n\nFiles are changed in place. Continue?", "Write chunk data and tags", "Write")) return;
        await RunChunks(false);
    }
    [RelayCommand] private void StopChunks() => _chunkCts?.Cancel();

    // ── preview file differences (read-only) ──
    public ObservableCollection<PreviewRow> PreviewList { get; } = new();
    [ObservableProperty] private bool _previewBusy;
    [ObservableProperty] private bool _hasPreview;
    [ObservableProperty] private string _previewStatus = "";
    private MusicDirector.Core.Services.ChunkPreview? _preview;
    private string? _previewCategory;   // what the list on screen was made for: "write now" checks the same scope again first
    private CancellationTokenSource? _previewCts;
    public bool CanWritePreview => _preview is { Differences.Count: > 0 } && !PreviewBusy;
    partial void OnPreviewBusyChanged(bool value) => OnPropertyChanged(nameof(CanWritePreview));

    [RelayCommand]
    private async Task PreviewDifferences()
    {
        if (PreviewBusy) return;
        PreviewBusy = true; PreviewList.Clear(); _preview = null; HasPreview = false; PreviewStatus = "Checking…";
        _previewCts = new CancellationTokenSource();
        var cat = string.IsNullOrEmpty(ChunkCategory?.Id) ? null : ChunkCategory!.Id;
        _previewCategory = cat;
        var tenant = _main.Tenant; var folder = _main.State.Settings.MusicFolder; var token = _previewCts.Token;
        var progress = new Progress<MusicDirector.Core.Services.ChunkSyncProgress>(p => PreviewStatus = $"Checking… {p.Done} of {p.Total}  {p.Title}");
        try
        {
            var p = await Task.Run(() => _main.State.ChunkSync.PreviewDifferences(tenant, folder, null, cat, progress, token));
            _preview = p;
            foreach (var r in PreviewRowBuilder.Flatten(p, 500)) PreviewList.Add(r);
            HasPreview = true;
            var lines = PreviewRowBuilder.RowCount(p);
            PreviewStatus = (p.Cancelled ? "Stopped. " : "") + $"{p.Differences.Count} of {p.Checked} files differ from the library"
                + (p.Unreadable.Count > 0 ? $"; {p.Unreadable.Count} could not be checked" : "")
                + (lines > 500 ? $". Showing the first 500 of {lines} lines; Export as CSV has all of them." : ".") + " Nothing was changed.";
        }
        catch (Exception e) { PreviewStatus = "Failed: " + e.Message; }
        finally { PreviewBusy = false; OnPropertyChanged(nameof(CanWritePreview)); }
    }

    [RelayCommand] private void CancelPreview() => _previewCts?.Cancel();

    [RelayCommand]
    private async Task ExportPreviewCsv()
    {
        if (_preview is null) return;
        var path = await Dialogs.SaveFileAsync("Save the file differences", $"file-differences-{DateTime.Now:yyyy-MM-dd}.csv", new[] { Dialogs.CsvType });
        if (path is null) return;
        var csv = MusicDirector.Core.Services.ChunkSyncService.PreviewToCsv(_preview);
        try { await Task.Run(() => MusicDirector.Core.Services.WatchLogExporter.Save(path, csv)); _main.ShowTransient("Saved the differences to " + path, 8000); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Dialogs.AlertAsync("The file could not be written (it may be open in Excel): " + e.Message); }
    }

    /// <summary>
    /// Write the differing files: the differences are worked out again right now (the list on screen may be old: a file or the library may have changed since), the
    /// confirmation gives the final count, and the sync runs for exactly those songs.
    /// </summary>
    [RelayCommand]
    private async Task WriteDifferingFiles()
    {
        if (PreviewBusy || _preview is null) return;
        PreviewBusy = true; PreviewStatus = "Checking again before writing…";
        MusicDirector.Core.Services.ChunkPreview fresh;
        var tenant = _main.Tenant; var folder = _main.State.Settings.MusicFolder; var cat = _previewCategory;
        try { fresh = await Task.Run(() => _main.State.ChunkSync.PreviewDifferences(tenant, folder, null, cat)); }
        catch (Exception e) { PreviewStatus = "Failed: " + e.Message; PreviewBusy = false; return; }
        PreviewBusy = false;
        if (fresh.Differences.Count == 0) { PreviewStatus = "Nothing differs any more: no file was written."; await PreviewDifferences(); return; }
        var ids = fresh.Differences.Select(d => d.SongId).ToList();
        var wav = fresh.Differences.Count(d => d.Kind == "WAV chunks"); var mp3 = fresh.Differences.Count - wav;
        if (!await Dialogs.ConfirmAsync($"{ids.Count} audio file{(ids.Count == 1 ? "" : "s")} differ from the library right now ({wav} WAV chunk{(wav == 1 ? "" : "s")} / {mp3} MP3 tag{(mp3 == 1 ? "" : "s")}).\n\n{MusicDirector.Core.Services.ChunkSyncService.WriteScopeText}\n\nThe library is not changed. Write these {ids.Count} files now?", "Write file differences", "Write files")) { await PreviewDifferences(); return; }
        await ChunkSyncUi.RunAsync(_main, ids, timers: true);
        await PreviewDifferences();   // what is left (nothing, unless a file could not be written)
    }

    // ── watched folders ──
    public ObservableCollection<WatchEventRow> WatchEvents { get; } = new();
    [ObservableProperty] private string _watchStatus = "";
    public bool WatchPaused => _main.FolderWatch.Paused;
    public string WatchPauseLabel => _main.FolderWatch.Paused ? "Resume watching" : "Pause watching";
    public bool HasWatchEvents => WatchEvents.Count > 0;

    private void RefreshWatch()
    {
        var w = _main.FolderWatch;
        var cats = new Dictionary<string, string>();
        try { foreach (var c in _main.State.Library.ListCategories(_main.Tenant)) cats[c.Id] = c.Name; } catch { }
        WatchEvents.Clear();
        foreach (var e in w.Events(150)) WatchEvents.Add(new WatchEventRow(e, e.CategoryId is not null && cats.TryGetValue(e.CategoryId, out var n) ? n : ""));
        var pending = w.PendingAnalyses;
        WatchStatus = _main.State.LicensingDisabled ? "Watched folders are off in this run."
            : w.WatchedFolders == 0 ? "No category watches a folder. Open Categories, edit a music category and tick \"Watch a folder\"."
            : (w.Paused ? "Paused. " : $"Watching {w.WatchedFolders} folder{(w.WatchedFolders == 1 ? "" : "s")}. ")
              + (w.Scanning ? "Looking now… " : w.LastScanAt is { } at ? $"Last look {at:HH:mm:ss}" + (w.LastSummary is { } sm ? $" (added {sm.Imported}, analysed {sm.Analysed}, problems {sm.Problems})" : "") + ". " : "Not looked yet. ")
              + (pending > 0 ? $"{pending} song{(pending == 1 ? " is" : "s are")} waiting for analysis and kept out of the scheduler until done. " : "")
              + (w.LastError is { } er ? "Error: " + er : "");
        OnPropertyChanged(nameof(WatchPaused)); OnPropertyChanged(nameof(WatchPauseLabel)); OnPropertyChanged(nameof(HasWatchEvents));
    }

    [RelayCommand] private async Task ScanNow() { await _main.FolderWatch.ScanNowAsync(); OnUi(RefreshWatch); }
    [RelayCommand] private async Task ReimportDeleted() { await _main.FolderWatch.ReimportDeletedAsync(); OnUi(RefreshWatch); }
    [RelayCommand] private void TogglePauseWatch() { _main.FolderWatch.Paused = !_main.FolderWatch.Paused; RefreshWatch(); }
    [RelayCommand] private void RefreshWatchList() => RefreshWatch();

    /// <summary>Save the folder watcher's record of imported songs as a CSV. Read-only: nothing in the library or on disk changes.</summary>
    [RelayCommand]
    private async Task ExportWatchLog()
    {
        var (ok, includeOther) = await Dialogs.ConfirmWithOptionAsync(
            "Save the folder watcher's list of imported songs as a spreadsheet (CSV): when, category, file, song, and whether the song is still in the library.\n\nIt only reads the log: nothing in the library or on disk is changed.",
            "Also include skipped and problem events", "Export watcher import log", "Choose file…");
        if (!ok) return;
        var tenant = _main.Tenant; var folder = _main.State.Settings.MusicFolder;
        var exporter = new Core.Services.WatchLogExporter(_main.State.Db);
        Core.Services.WatchExport export;
        try { export = await Task.Run(() => exporter.Build(tenant, folder, includeOther)); }
        catch (Exception e) { await Dialogs.AlertAsync("The watcher log could not be read: " + e.Message); return; }
        if (export.Imported == 0 && (!includeOther || export.Other == 0)) { await Dialogs.AlertAsync("The folder watcher has not imported anything yet."); return; }
        var path = await Dialogs.SaveFileAsync("Save the watcher import log", Core.Services.WatchLogExporter.SuggestedFileName(tenant, DateTime.Now), new[] { Dialogs.CsvType });
        if (path is null) return;
        try
        {
            await Task.Run(() => Core.Services.WatchLogExporter.Save(path, export.Csv));
            _main.ShowTransient($"Exported {export.Imported} song{(export.Imported == 1 ? "" : "s")}{(includeOther && export.Other > 0 ? $" and {export.Other} other event{(export.Other == 1 ? "" : "s")}" : "")} to {path}", 10000);
        }
        catch (IOException e) { await Dialogs.AlertAsync("The file could not be written (it may be open in Excel): " + e.Message); }
        catch (UnauthorizedAccessException e) { await Dialogs.AlertAsync("The file could not be written (read-only or no permission): " + e.Message); }
    }
    public string InstallId => _main.State.Preferences.InstallId ?? "";

    public bool AutoBackup
    {
        get => Cloud.Auto;
        set { if (Cloud.Auto != value) { Cloud.Auto = value; OnPropertyChanged(); } }
    }

    // ── As-played log (reconcile with what aired) ──
    public sealed record AsPlayedSystemChoice(string Key, string Label);
    public List<AsPlayedSystemChoice> AsPlayedSystems { get; } = new() { new("futuri", "Futuri Automation"), new("playit", "PlayIt"), new("custom", "Custom") };
    public List<DelimiterChoice> Delimiters { get; } = new() { new(",", ", comma"), new("\t", "⇥ tab"), new("|", "| pipe"), new(";", "; semicolon") };
    [ObservableProperty] private AsPlayedSystemChoice? _asPlayedSystem;
    [ObservableProperty] private string _asPlayedFolder = "";
    [ObservableProperty] private string _asPlayedFile = "";
    [ObservableProperty] private bool _asPlayedAuto;
    [ObservableProperty] private string _asPlayedTime = "09:00";
    [ObservableProperty] private DayChoice? _asPlayedDayOffset;
    [ObservableProperty] private bool _asPlayedSeveralStations;
    [ObservableProperty] private DelimiterChoice? _asPlayedDelimiter;
    [ObservableProperty] private bool _asPlayedHasHeader = true;
    [ObservableProperty] private string _asPlayedTimeColumn = "";
    [ObservableProperty] private string _asPlayedArtistColumn = "";
    [ObservableProperty] private string _asPlayedTitleColumn = "";
    [ObservableProperty] private string _asPlayedTimeFormats = "";
    [ObservableProperty] private string _asPlayedResolves = "";
    [ObservableProperty] private string _asPlayedAutoStatus = "";
    [ObservableProperty] private bool _asPlayedBusy;
    [ObservableProperty] private string _asPlayedInferNote = "";
    public ObservableCollection<ExtraRow> Extras { get; } = new();
    public bool HasExtras => Extras.Count > 0;

    /// <summary>The unscheduled plays recorded in the last 30 days (with Remove for a wrong one).</summary>
    private void LoadExtras()
    {
        if (_main.State.Tenant is not { } t) return;
        var list = _main.State.AsPlayed.ListExtraViews(t, DateTime.Now.AddDays(-30), DateTime.Now.AddDays(1));
        OnUi(() =>
        {
            Extras.Clear();
            foreach (var x in list) Extras.Add(new ExtraRow(x.Id, x.PlayedAt.ToString("yyyy-MM-dd HH:mm:ss"), x.Title, x.Artist, x.Source));
            OnPropertyChanged(nameof(HasExtras));
        });
    }

    [RelayCommand]
    private async Task RemoveExtra(ExtraRow row)
    {
        if (_main.State.Tenant is not { } t) return;
        try { await Task.Run(() => _main.State.AsPlayed.RemoveExtraPlay(t, row.Id)); await Task.Run(LoadExtras); }
        catch (Exception e) { Error = e.Message; }
    }
    private string _exportOutputPath = "";   // the saved export folder ({export} in the templates)
    private bool _loadingAsPlayed;
    private DateOnly? _sampleDate;   // the date in the name of the file just picked: "Resolves to" shows that file, until a different file is picked
    [ObservableProperty] private string _asPlayedFolderTip = "";
    private int _asPlayedVersion;
    public sealed record DayChoice(int Offset, string Label);
    public List<DayChoice> DayChoices { get; } = new() { new(0, "today"), new(1, "yesterday") };
    /// <summary>The "Reconcile ... now" button names the file it will read.</summary>
    public string AsPlayedNowLabel => (AsPlayedDayOffset?.Offset ?? 0) == 0 ? "Reconcile today's file now" : "Reconcile yesterday's file now";
    public string AsPlayedNowTip => $"Does what the daily run does, now: the file dated {((AsPlayedDayOffset?.Offset ?? 0) == 0 ? "today" : "yesterday")}, through the same sanity check";
    partial void OnAsPlayedDayOffsetChanged(DayChoice? value) { OnPropertyChanged(nameof(AsPlayedNowLabel)); OnPropertyChanged(nameof(AsPlayedNowTip)); }
    public bool AsPlayedIsCustom => AsPlayedSystem?.Key == "custom";
    private static AsPlayedProfile AsPlayedPreset(string? key) => AsPlayedProfile.Preset(key) ?? AsPlayedProfile.Futuri;
    public string AsPlayedFolderDefault => AsPlayedPreset(AsPlayedSystem?.Key).FolderTemplate;
    public string AsPlayedFileDefault => AsPlayedPreset(AsPlayedSystem?.Key).FileTemplate;
    public string AsPlayedTimeFormatsDefault => string.Join("; ", AsPlayedProfile.DefaultTimeFormats);
    partial void OnAsPlayedSystemChanged(AsPlayedSystemChoice? value)
    {
        OnPropertyChanged(nameof(AsPlayedIsCustom)); OnPropertyChanged(nameof(AsPlayedFolderDefault)); OnPropertyChanged(nameof(AsPlayedFileDefault)); OnPropertyChanged(nameof(AsPlayedStationNote));
        RefreshAsPlayedResolves();
    }
    partial void OnAsPlayedFolderChanged(string value) { OnPropertyChanged(nameof(AsPlayedStationNote)); RefreshAsPlayedResolves(); }
    partial void OnAsPlayedFileChanged(string value) { OnPropertyChanged(nameof(AsPlayedStationNote)); RefreshAsPlayedResolves(); }
    partial void OnAsPlayedSeveralStationsChanged(bool value) => OnPropertyChanged(nameof(AsPlayedStationNote));
    /// <summary>With several stations, one shared file path would make every station read the same file.</summary>
    public string AsPlayedStationNote => AsPlayedService.NeedsStationToken(AsPlayedSeveralStations, AsPlayedFolder, AsPlayedFile, AsPlayedPreset(AsPlayedSystem?.Key))
        ? "With several stations, include {station} in the folder or file name so each station reads its own file." : "";

    /// <summary>What the as-played fields describe (for the sample path, and to save).</summary>
    private SettingsService.Update AsPlayedUpdate() => new()
    {
        AsPlayedSystem = AsPlayedSystem?.Key ?? "futuri", AsPlayedFolder = AsPlayedFolder, AsPlayedFile = AsPlayedFile, AsPlayedAuto = AsPlayedAuto, AsPlayedTime = AsPlayedTime, AsPlayedDayOffset = AsPlayedDayOffset?.Offset ?? 0,
        AsPlayedFormat = new JsonObject
        {
            ["delimiter"] = AsPlayedDelimiter?.Value ?? ",", ["hasHeader"] = AsPlayedHasHeader,
            ["timeColumn"] = AsPlayedTimeColumn.Trim(), ["artistColumn"] = AsPlayedArtistColumn.Trim(), ["titleColumn"] = AsPlayedTitleColumn.Trim(),
            ["timeFormats"] = new JsonArray(AsPlayedTimeFormats.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
        },
    };

    private MusicDirector.Core.Models.AppSettings AsPlayedSettings()
    {
        var u = AsPlayedUpdate();
        return new() { AsPlayedSystem = u.AsPlayedSystem, AsPlayedFolder = u.AsPlayedFolder, AsPlayedFile = u.AsPlayedFile, AsPlayedFormat = u.AsPlayedFormat, ExportOutputPath = _exportOutputPath };
    }

    private void LoadAsPlayed()
    {
        var s = _main.State.Settings.Get();
        var several = _main.State.Stations.ListStations().Count(x => x.Station.IsActive) > 1;
        OnUi(() =>
        {
            _loadingAsPlayed = true;
            _sampleDate = null; AsPlayedFolderTip = "";
            _exportOutputPath = s.ExportOutputPath ?? "";
            AsPlayedSystem = AsPlayedSystems.FirstOrDefault(x => x.Key == (s.AsPlayedSystem ?? "futuri")) ?? AsPlayedSystems[0];
            AsPlayedFolder = s.AsPlayedFolder ?? ""; AsPlayedFile = s.AsPlayedFile ?? ""; AsPlayedAuto = s.AsPlayedAuto;
            AsPlayedTime = string.IsNullOrWhiteSpace(s.AsPlayedTime) ? "09:00" : s.AsPlayedTime;
            AsPlayedDayOffset = DayChoices.FirstOrDefault(x => x.Offset == s.AsPlayedDayOffset) ?? DayChoices[0];
            AsPlayedSeveralStations = several;
            var fmt = s.AsPlayedFormat as JsonObject; var def = AsPlayedProfile.Futuri;
            string F(string k, string d) => fmt?[k] is JsonValue v && v.ToString() is { Length: > 0 } x ? x : d;
            AsPlayedDelimiter = Delimiters.FirstOrDefault(d => d.Value == F("delimiter", ",")) ?? Delimiters[0];
            AsPlayedHasHeader = fmt?["hasHeader"] is JsonValue hv && hv.TryGetValue<bool>(out var hh) ? hh : true;
            AsPlayedTimeColumn = F("timeColumn", def.TimeColumn); AsPlayedArtistColumn = F("artistColumn", def.ArtistColumn); AsPlayedTitleColumn = F("titleColumn", def.TitleColumn);
            AsPlayedTimeFormats = fmt?["timeFormats"] is JsonArray fa ? string.Join("; ", fa.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)) : "";
            _loadingAsPlayed = false;
            AsPlayedAutoStatus = AsPlayedStatusText();
            RefreshAsPlayedResolves();
        });
        LoadExtras();
    }

    /// <summary>"Resolves to: ..." for today, with a note when the file is there. The existence check can be slow on a network share, so it runs off the UI thread.</summary>
    private void RefreshAsPlayedResolves()
    {
        if (_loadingAsPlayed) return;
        var version = ++_asPlayedVersion;
        var t = _main.State.Tenant;
        if (t is null) { AsPlayedResolves = ""; return; }
        var s = AsPlayedSettings();
        var svc = _main.State.AsPlayed;
        var dbPath = _main.State.Db.Path;
        var sample = _sampleDate;
        _ = Task.Run(() =>
        {
            string text;
            try
            {
                var day = sample ?? DateOnly.FromDateTime(DateTime.Today);
                var r = AsPlayedService.ResolvePath(s, svc.StationCode(t), day, dbPath);
                var which = sample is null ? "today's file" : $"the file for {day:yyyy-MM-dd}";
                text = r.Path is null ? "Problem: " + r.Problem : r.Path + (File.Exists(r.Path) ? $"   ({which} is there)" : $"   (no {which} yet)");
            }
            catch (Exception e) { text = "Problem: " + e.Message; }
            OnUi(() => { if (version == _asPlayedVersion) AsPlayedResolves = text; });
        });
    }

    private string AsPlayedStatusText()
    {
        var a = _main.AsPlayedAuto;
        var ran = a.LastRun is { } r ? $"Last reconciled {r:yyyy-MM-dd HH:mm}: {a.LastSummary}" : "";
        if (a.LastError is { Length: > 0 } err) return "Last problem: " + err + (ran.Length > 0 ? "   " + ran : "");
        return ran.Length > 0 ? ran : AsPlayedAuto ? "Not reconciled yet." : "Off.";
    }

    [RelayCommand]
    private async Task SaveAsPlayed()
    {
        Error = null;
        try
        {
            var u = AsPlayedUpdate();
            await Task.Run(() => _main.State.Settings.SaveAsPlayed(u));
            LoadAsPlayed();
            Flash("As-played settings saved.");
        }
        catch (Exception e) { Error = e.Message; }
    }

    private static readonly Avalonia.Platform.Storage.FilePickerFileType AsPlayedFiles = new("As-played logs") { Patterns = new[] { "*.csv", "*.txt", "*.log" } };

    /// <summary>Choose an as-played file and fill the templates from it: the folder (with {export} and {station} where they fit), the file name (the date in it as
    /// tokens) and, when its first line is a header, the layout. Everything stays editable; "Resolves to" shows at once whether the guess is right.</summary>
    [RelayCommand]
    private async Task BrowseAsPlayed()
    {
        var t = _main.State.Tenant;
        var svc = _main.State.AsPlayed;
        string code = "";
        if (t is not null) { try { code = await Task.Run(() => svc.StationCode(t)); } catch { } }
        // start in the folder the current templates point at, else the export folder, else Documents
        string? start = null;
        try
        {
            var r = AsPlayedService.ResolvePath(AsPlayedSettings(), code, DateOnly.FromDateTime(DateTime.Today), _main.State.Db.Path);
            if (r.Path is not null && Path.GetDirectoryName(r.Path) is { } dir && Directory.Exists(dir)) start = dir;
            else if (AsPlayedService.ExportFolder(_exportOutputPath) is { Length: > 0 } ef && Directory.Exists(ef)) start = ef;
        }
        catch { }
        start ??= Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var file = await Dialogs.PickFileAsync("Choose an as-played file", new[] { AsPlayedFiles, Avalonia.Platform.Storage.FilePickerFileTypes.All }, start);
        if (file is null) return;
        var (folder, name, note, layout, fields, tokenized, fileDate) = await Task.Run(() =>
        {
            var info = new FileInfo(file);
            var inferred = AsPlayedService.InferFileTemplate(info.Name, info.LastWriteTime, code);
            var folderT = info.DirectoryName ?? "";   // the folder as it is: the real path goes in the box
            DetectedLayout? lay = null; (char Delimiter, int Count)? guess = null;
            try   // only the first few KB of the file are ever read
            {
                var first = AsPlayedService.ReadFirstLine(file, 4096);
                lay = AsPlayedService.DetectLayout(first);
                if (lay is null) guess = AsPlayedService.GuessFields(first);
            }
            catch { }
            return (folderT, inferred.Template, inferred.Note, lay, guess, AsPlayedService.InferFolderTemplate(folderT, _exportOutputPath, code), inferred.Date);
        });
        var preset = AsPlayedPreset(AsPlayedSystem?.Key);
        _sampleDate = fileDate;
        AsPlayedFolder = folder; AsPlayedFile = name;   // always the actual folder; {export} / {station} are only suggested below
        AsPlayedFolderTip = !string.Equals(tokenized, folder, StringComparison.OrdinalIgnoreCase) ? $"Tip: {tokenized} is the same folder (it keeps working if the export folder or station changes)." : "";
        var different = !string.Equals(tokenized, preset.FolderTemplate, StringComparison.OrdinalIgnoreCase) || !string.Equals(name, preset.FileTemplate, StringComparison.OrdinalIgnoreCase);
        var def = AsPlayedProfile.Futuri;
        var usable = layout is not null && layout.Problem is null ? layout : null;
        if (usable is not null)
        {
            bool sameLayout = usable.Delimiter == ',' && usable.TimeColumn.Equals(def.TimeColumn, StringComparison.OrdinalIgnoreCase)
                && usable.ArtistColumn.Equals(def.ArtistColumn, StringComparison.OrdinalIgnoreCase) && usable.TitleColumn.Equals(def.TitleColumn, StringComparison.OrdinalIgnoreCase);
            if (!sameLayout) different = true;
        }
        else if (layout is null && fields is { Count: 3 } && AsPlayedSystem?.Key == "custom") different = true;
        if (different && AsPlayedSystem?.Key != "custom") AsPlayedSystem = AsPlayedSystems.First(x => x.Key == "custom");
        var layoutNote = "";
        if (AsPlayedSystem?.Key == "custom")
        {
            // a custom system always takes the layout of the file just chosen
            if (usable is not null)
            {
                AsPlayedDelimiter = Delimiters.FirstOrDefault(d => d.Value == usable.Delimiter.ToString()) ?? Delimiters[0];
                AsPlayedHasHeader = true;
                AsPlayedTimeColumn = usable.TimeColumn; AsPlayedArtistColumn = usable.ArtistColumn; AsPlayedTitleColumn = usable.TitleColumn;
                layoutNote = " Header read: " + usable.TimeColumn + " / " + usable.ArtistColumn + " / " + usable.TitleColumn + ".";
            }
            else if (layout?.Problem is { } problem) layoutNote = " " + problem + " The layout fields were left as they were.";
            else if (fields is { Count: 3 } f3)
            {
                AsPlayedDelimiter = Delimiters.FirstOrDefault(d => d.Value == f3.Delimiter.ToString()) ?? Delimiters[0];
                AsPlayedHasHeader = false;
                AsPlayedTimeColumn = "1"; AsPlayedArtistColumn = "2"; AsPlayedTitleColumn = "3";
                layoutNote = " No header line: columns set to 1, 2, 3.";
            }
            else layoutNote = " The layout could not be read from the first line; the layout fields were left as they were.";
        }
        else if (layout?.Problem is { } p2) layoutNote = " " + p2;
        AsPlayedInferNote = note + layoutNote;
    }

    [RelayCommand] private async Task ReconcileNow() { await _main.ReconcileAsPlayedAsync(); await Task.Run(LoadExtras); }

    /// <summary>The daily run's own path, now: the configured day's file through the sanity guard; the result or the reason is shown in the status line.</summary>
    [RelayCommand]
    private async Task ReconcileYesterday()
    {
        if (AsPlayedBusy || _main.State.Tenant is not { } t) return;
        AsPlayedBusy = true;
        try
        {
            var (ok, text) = await Task.Run(() => _main.AsPlayedAuto.RunNow(t, DateTime.Now));
            AsPlayedAutoStatus = ok ? "Reconciled " + text : "Not done: " + text;
        }
        finally { AsPlayedBusy = false; }
    }

    /// <summary>The "Import from Natural Music" section.</summary>
    private NatMusImportViewModel? _natMus;
    public NatMusImportViewModel NatMus => _natMus ??= new NatMusImportViewModel(_main);
    /// <summary>What the Station backup tab shows; null on the other tabs, so they never build it.</summary>
    public NatMusImportViewModel? NatMusForView => ShowSecStation ? NatMus : null;

    /// <summary>Which part of this page is on screen: auto, asplayed, files, watched, station or backup (each is its own entry under Automation, Add Music or Settings).</summary>
    public string Section { get; }
    public bool ShowSecAuto => Section == "auto";
    public bool ShowSecAsPlayed => Section == "asplayed";
    public bool ShowSecFiles => Section == "files";
    public bool ShowSecWatched => Section == "watched";
    public bool ShowSecStation => Section == "station";
    public bool ShowSecBackup => Section == "backup";

    public UtilsViewModel(MainViewModel main, string section = "auto")
    {
        _main = main; Section = section;
        Cloud.Changed += OnCloudChanged;
        _main.FolderWatch.Changed += () => OnUi(RefreshWatch);
        _main.AutoSchedule.Changed += () => OnUi(() => { OnPropertyChanged(nameof(AutoStatus)); OnPropertyChanged(nameof(AutoBusy)); });
        _main.AsPlayedAuto.Changed += () => { OnUi(() => AsPlayedAutoStatus = AsPlayedStatusText()); _ = Task.Run(LoadExtras); };
        Backups.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasBackups));
    }

    private bool _restarting;   // once a restore is on its way the page stays as it is: no buttons come back to life before the program closes

    private void OnCloudChanged() => OnUi(() => { if (_restarting) return; Working = Cloud.Running; if (Cloud.Running && WorkingText.Length == 0) WorkingText = "Working…"; if (!Cloud.Running) WorkingText = ""; RefreshTexts(); });

    private void RefreshTexts()
    {
        Available = Cloud.Available;
        LastBackupText = Cloud.LastBackupUtc is { } t ? $"Last backup: {t.ToLocalTime():ddd d MMM yyyy, HH:mm}" : "No backup has been made from this computer yet.";
        if (Cloud.LastError is { } err) Error = err;
        OnPropertyChanged(nameof(AutoBackup)); OnPropertyChanged(nameof(HasBackups));
        StatusText = _main.State.LicensingDisabled ? "Licensing is off in this run, so cloud backup is not available."
            : Cloud.Mismatch ? "The licensing server holds a different backup secret for this installation (the program's settings were lost or copied from another computer). Ask for the backup secret to be reset for the install id below; the next licence check registers it again."
            : Available ? "Cloud backup is on for this installation. A copy of the database is kept on the licensing server."
            : "Cloud backup is a licensed feature and is not switched on for this installation. Ask StreaminDemon to turn it on for the install id below; it appears here after the next licence check (at start-up or within a few hours).";
    }

    public override async Task OnActivatedAsync()
    {
        RefreshTexts(); RefreshWatch(); LoadChunkCategories();
        await Task.Run(LoadAsPlayed);
        if (ShowSecBackup) await RefreshListAsync();   // the cloud list is a network call: only the Backup tab needs it
    }

    [RelayCommand]
    private Task Refresh() => RefreshListAsync();

    private async Task RefreshListAsync()
    {
        Backups.Clear(); KeepText = "";
        OnPropertyChanged(nameof(HasBackups));
        if (!Cloud.Available) return;
        await RunAsync(async () =>
        {
            try
            {
                var (list, keep) = await Cloud.ListAsync();
                foreach (var b in list) Backups.Add(new BackupRow(b));
                KeepText = $"The newest {keep} backups are kept; older ones are removed by the server.";
                OnPropertyChanged(nameof(HasBackups));
            }
            catch (CloudBackupException e) { Error = e.Message; }
        });
    }

    [RelayCommand]
    private async Task BackUpNow()
    {
        if (!Cloud.Available || Cloud.Running) return;
        Error = null; WorkingText = "Backing up…"; Working = true;
        try
        {
            var info = await Cloud.BackUpNowAsync();
            Flash($"Backed up ({new BackupRow(info).Size}).", 4000);
        }
        catch (CloudBackupException e) { Error = e.Message; }
        finally { Working = false; WorkingText = ""; RefreshTexts(); }
        await RefreshListAsync();
    }

    [RelayCommand]
    private async Task Restore(BackupRow row)
    {
        if (!Cloud.Available || Cloud.Running) return;
        if (_main.State.ActiveBpmJob?.IsRunning == true || _main.State.ActiveIntroJob?.IsRunning == true)
        { await Dialogs.AlertAsync("A background job (BPM or intro detection) is still running. Let it finish, or cancel it, before restoring a backup."); return; }
        if (!await Dialogs.ConfirmAsync(
                $"Restore the backup from {row.When}?\n\nMusic Director will close and start again to finish the restore. The database now in use is not deleted: it is kept next to the restored one, in a file named musicdirector.db.before-restore-… in the same folder.\n\nAnything you change after that backup, or before the restart, is not in the restored data.",
                "Restore backup", "Restore and restart")) return;
        Error = null; WorkingText = "Downloading the backup…"; Working = true;
        try { await Cloud.StageRestoreAsync(row.Info); }
        catch (Exception e)
        {
            Error = e is CloudBackupException ? e.Message : "The backup could not be prepared: " + e.Message;
            try { PendingRestore.Unstage(_main.State.Db.Path); } catch { }
            Working = false; WorkingText = ""; return;
        }
        _restarting = true; WorkingText = "Restarting…";
        if (!AppRestart.Now())
        {
            // nothing was started: forget the staged restore, so it cannot be applied by surprise at some later start
            _restarting = false; PendingRestore.Unstage(_main.State.Db.Path);
            Error = "Music Director could not restart itself, so nothing was restored. Close and start it yourself, then try the restore again.";
            Working = false; WorkingText = "";
        }
    }

    [RelayCommand]
    private async Task DeleteBackup(BackupRow row)
    {
        if (!Cloud.Available) return;
        if (!await Dialogs.ConfirmAsync($"Delete the backup from {row.When}? This cannot be undone.", "Delete backup", "Delete")) return;
        try { await Cloud.DeleteAsync(row.Info); }
        catch (CloudBackupException e) { Error = e.Message; return; }
        await RefreshListAsync();
    }
}
