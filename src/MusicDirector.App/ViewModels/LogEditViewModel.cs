using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Controls;
using MusicDirector.App.Views;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed record FlagChip(string Text, string Color, string Tip);

public sealed partial class EntryRow : ObservableObject
{
    public ScheduleService.EntryView View { get; }
    public ScheduleEntry Entry => View.Entry;
    public Category? Category { get; }
    public string DisplayTime { get; set; } = "—";
    public bool CanMoveUp { get; set; }
    public bool CanMoveDown { get; set; }
    public bool HasMixNext { get; set; }
    [ObservableProperty] private bool _highlighted;
    [ObservableProperty] private bool _selected;
    [ObservableProperty] private bool _mixPlaying;

    public EntryRow(ScheduleService.EntryView v, Category? cat) { View = v; Category = cat; }

    public string Id => Entry.Id;
    public bool HasSong => Entry.SongId is not null && Entry.Song is not null;
    public bool IsMusic => View.IsMusic;
    public bool IsUnscheduled => IsMusic && Entry.SongId is null;
    public bool IsSpotBreak => View.PositionType == "spot_break";
    public string CatCode => Category?.ShortCode ?? "—";
    public string CatColor => Category?.Color ?? "#888888";
    public bool IsTimesync => View.PositionType == "timesync";
    public string Title => HasSong ? Entry.Song!.Title : IsUnscheduled ? "UNSCHEDULED POSITION" : IsTimesync ? "⏱ TIMESYNC — next hour starts at :00"
        : IsSpotBreak ? (View.EventTitle.Length > 0 ? View.EventTitle : View.EventId.Length > 0 ? View.EventId : "Spot Break") + (View.EventStartsAtSeconds is int s ? $"  @ {s / 60:00}:{s % 60:00}" : "")
        : View.Notes.Length > 0 ? View.Notes : Category?.Name ?? "—";
    public string TitleColor => IsUnscheduled ? Converters.Ink.Danger : IsTimesync ? Converters.Ink.Muted : IsSpotBreak ? Converters.Ink.Warn : HasSong ? Converters.Ink.Text : Converters.Ink.Muted;
    public bool TitleItalic => !HasSong && !IsUnscheduled && !IsSpotBreak && View.Notes.Length > 0;
    public string Artist => Entry.Song?.Artist?.Name ?? "";
    public string Dur => HasSong ? Converters.Fmt.Ms(Entry.Song!.DurationMs) : "";
    public string Score => double.TryParse(Entry.RotationScore, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d.ToString("0.0") : "";
    public double Opacity => IsMusic ? 1 : 0.55;
    public bool ShowPick => IsUnscheduled;
    public bool ShowReplace => IsMusic && HasSong;
    public List<FlagChip> Flags
    {
        get
        {
            var list = new List<FlagChip>();
            if (Entry.IsLocked) list.Add(new("🔒", Converters.Ink.Muted, "Locked"));
            if (Entry.WasManual) list.Add(new("M", Converters.Ink.Blue, "Manual"));
            foreach (var v in Entry.RuleViolations.OfType<JsonObject>())
            {
                var sev = v["severity"]?.GetValue<string>() ?? "soft";
                if (sev == "unscheduled") continue;
                var color = v["color"]?.GetValue<string>() ?? (sev == "hard" ? "#dc3545" : "#f6ad55");
                var tip = v["label"]?.GetValue<string>() ?? v["rule"]?.GetValue<string>() ?? "";
                list.Add(new(sev == "hard" ? "!" : "~", color, tip));
            }
            return list;
        }
    }
    public string UnscheduledReason
    {
        get
        {
            var first = Entry.RuleViolations.OfType<JsonObject>().FirstOrDefault();
            if (first is null) return "Unscheduled";
            if (first["rule"]?.GetValue<string>() == "no_candidate") return first["reason"]?.GetValue<string>() ?? "No candidates available";
            return string.Join(", ", Entry.RuleViolations.OfType<JsonObject>().Select(v => v["label"]?.GetValue<string>() ?? v["rule"]?.GetValue<string>() ?? ""));
        }
    }
}

public sealed partial class CandidateRow : ObservableObject
{
    public ScheduleService.Candidate Candidate { get; }
    [ObservableProperty] private bool _selected;
    // Schedule map shown on hover: this song's plays and the artist's other plays (loaded once)
    [ObservableProperty] private IReadOnlyList<BubblePlay>? _mapPlays;
    [ObservableProperty] private IReadOnlyList<BubblePlay>? _mapArtistPlays;
    public bool MapRequested { get; set; }
    public CandidateRow(ScheduleService.Candidate c) => Candidate = c;
    public Song Song => Candidate.Song;
    public string Title => Song.Title;
    public string Artist => Song.Artist?.Name ?? "";
    public string Dur => Converters.Fmt.Ms(Song.DurationMs);
    public string Score => Candidate.RotationScore >= 9999 ? "∞" : Candidate.RotationScore.ToString("0.0");
    public int HardCount => Candidate.Violations.Count(v => v.IsHard);
    public bool FailsHard => !Candidate.PassesHard;
    public string Warn => FailsHard ? $"⚠{HardCount}" : "";
    public string BorderColor => Candidate.PassesHard ? Converters.Ink.Ok : Converters.Ink.Danger;
    public string ViolationText => string.Join(", ", Candidate.Violations.Select(v => v.Label.Length > 0 ? v.Label : v.RuleName));
}

public sealed class LibSongRow
{
    public Song Song { get; }
    public LibSongRow(Song s) => Song = s;
    public string Title => Song.Title;
    public string Artist => Song.Artist?.Name ?? "";
    public string Dur => Converters.Fmt.Ms(Song.DurationMs);
    public string CatCode => Song.Category?.ShortCode ?? "";
    public string CatColor => Song.Category?.Color ?? "#888888";
}

public sealed partial class LogEditViewModel : ViewModelBase
{
    public sealed record OpenRequest(string LogId, string? HighlightEntryId = null);

    private readonly MainViewModel _main;
    private readonly OpenRequest? _request;
    private bool _requestHandled;
    private List<Category> _musicCats = new();

    public LogEditViewModel(MainViewModel main, OpenRequest? req)
    {
        _main = main; _request = req;
        TransitionPlayer.Instance.PropertyChanged += (_, _) => { foreach (var r in Entries) r.MixPlaying = TransitionPlayer.Instance.PlayingEntryId == r.Id; };
    }

    public ObservableCollection<LogRow> Logs { get; } = new();
    public ObservableCollection<EntryRow> Entries { get; } = new();
    public ObservableCollection<CandidateRow> Candidates { get; } = new();
    public ObservableCollection<LibSongRow> LibrarySongs { get; } = new();
    public ObservableCollection<LibSongRow> FallbackSongs { get; } = new();
    public ObservableCollection<CategoryChoice> MusicCategories { get; } = new();
    public ObservableCollection<CategoryChoice> LibraryCategories { get; } = new();
    public ObservableCollection<EntryRow> UnscheduledRows { get; } = new();

    [ObservableProperty] private ScheduleService.LogView? _log;
    [ObservableProperty] private bool _loadingLog;
    [ObservableProperty] private string? _reorderError;
    [ObservableProperty] private string? _sendWarning;
    [ObservableProperty] private bool _libraryTab;
    /// <summary>The candidates/library panel; opened by Pick or right-click → Replace, closed with ✕.</summary>
    [ObservableProperty] private bool _panelOpen;
    [ObservableProperty] private EntryRow? _selectedEntry;
    [ObservableProperty] private bool _loadingCandidates;
    [ObservableProperty] private CandidateRow? _selectedCandidate;
    [ObservableProperty] private CategoryChoice? _fallbackCategory;
    [ObservableProperty] private bool _loadingFallback;
    [ObservableProperty] private string _librarySearch = "";
    [ObservableProperty] private CategoryChoice? _libraryCategory;
    [ObservableProperty] private bool _libraryLoading;
    [ObservableProperty] private int _libraryTotal;
    [ObservableProperty] private bool _showUnscheduled;
    [ObservableProperty] private IReadOnlyList<BubblePlay>? _bubblePlays;
    [ObservableProperty] private IReadOnlyList<BubblePlay>? _bubbleArtistPlays;
    [ObservableProperty] private string _bubbleArtist = "";
    [ObservableProperty] private string _bubbleNote = "";
    private bool _bubblePinned;
    [ObservableProperty] private string _bubbleTitle = "";
    [ObservableProperty] private bool _showBubble;
    private List<Song> _libraryAll = new();
    private int _unschedIndex = -1;
    public event Action<EntryRow>? ScrollTo;

    public bool HasLog => Log is not null;
    public bool HasLogs => Logs.Count > 0;
    public string LogDate => Log?.Log.ScheduleDate.ToString("yyyy-MM-dd") ?? "";
    public string LogStation => Log?.Log.StationName ?? "";
    public int UnscheduledCount => Entries.Count(e => e.IsUnscheduled);
    public bool HasUnscheduled => UnscheduledCount > 0;
    public string UnscheduledBadge => $"{UnscheduledCount} unscheduled";
    public string UnscheduledHeading => $"{UnscheduledCount} Unscheduled Position{(UnscheduledCount == 1 ? "" : "s")}";
    public string CandidatesHeading => SelectedEntry is null ? "Select a slot" : $"Candidates for {SelectedEntry.DisplayTime}";
    public bool HasSelectedEntry => SelectedEntry is not null;
    public bool NoCandidates => !LoadingCandidates && HasSelectedEntry && Candidates.Count == 0;
    public bool HasCandidateSelected => SelectedCandidate is not null;
    public bool LibraryCapped => LibraryTotal > 200;
    public string LibraryCapText => $"Showing the first 200 of {LibraryTotal} songs — search or pick a category to narrow the list.";
    public bool ShowLibraryCat => LibraryCategory?.Id is null;

    partial void OnLogChanged(ScheduleService.LogView? value) { OnPropertyChanged(nameof(HasLog)); OnPropertyChanged(nameof(LogDate)); OnPropertyChanged(nameof(LogStation)); }
    partial void OnSelectedEntryChanged(EntryRow? value) { foreach (var e in Entries) e.Selected = e == value; OnPropertyChanged(nameof(CandidatesHeading)); OnPropertyChanged(nameof(HasSelectedEntry)); OnPropertyChanged(nameof(NoCandidates)); }
    partial void OnSelectedCandidateChanged(CandidateRow? value) { foreach (var c in Candidates) c.Selected = c == value; OnPropertyChanged(nameof(HasCandidateSelected)); if (value is not null) _ = ShowCandidateMap(value, pinned: true); }
    partial void OnLoadingCandidatesChanged(bool value) => OnPropertyChanged(nameof(NoCandidates));
    partial void OnLibrarySearchChanged(string value) => ApplyLibrary();
    partial void OnLibraryCategoryChanged(CategoryChoice? value) { OnPropertyChanged(nameof(ShowLibraryCat)); _ = LoadLibrary(); }
    partial void OnLibraryTabChanged(bool value) { if (value && _libraryAll.Count == 0) _ = LoadLibrary(); }
    partial void OnFallbackCategoryChanged(CategoryChoice? value) => _ = LoadFallback();

    public override async Task OnActivatedAsync()
    {
        await RunAsync(() =>
        {
            var t = _main.Tenant;
            var logs = _main.State.Schedule.ListLogs(t);
            var cats = _main.State.Library.ListCategories(t).Where(c => c.IsMusic).ToList();
            var today = DateOnly.FromDateTime(DateTime.Today);
            OnUi(() =>
            {
                _musicCats = cats;
                MusicCategories.Clear(); MusicCategories.Add(new CategoryChoice(null, "— select —"));
                LibraryCategories.Clear(); LibraryCategories.Add(new CategoryChoice(null, "All Categories"));
                foreach (var c in cats) { MusicCategories.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}")); LibraryCategories.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}")); }
                if (FallbackCategory is null) FallbackCategory = MusicCategories[0];
                if (LibraryCategory is null) LibraryCategory = LibraryCategories[0];
                Logs.Clear();
                foreach (var l in logs.Where(l => l.ScheduleDate >= today).OrderBy(l => l.ScheduleDate)) Logs.Add(new LogRow(l));
                OnPropertyChanged(nameof(HasLogs));
            });
        });
        if (_request is not null && !_requestHandled)
        {
            _requestHandled = true;
            await OpenLog(_request.LogId, _request.HighlightEntryId);
        }
        else if (Log is not null) await ReloadLog();
    }

    public override bool CanDeactivate() { TransitionPlayer.Instance.Stop(); return true; }

    [RelayCommand]
    private Task OpenRow(LogRow row) => OpenLog(row.Log.Id, null);

    [RelayCommand]
    private Task PrintSendRow(LogRow row) => PrintSend.ShowAsync(_main.State, _main.Tenant, row.Log.Id);

    public async Task OpenLog(string logId, string? highlight)
    {
        TransitionPlayer.Instance.Stop();
        SelectedEntry = null; SelectedCandidate = null; Candidates.Clear(); ShowBubble = false; ShowUnscheduled = false; ReorderError = null; SendWarning = null;
        LoadingLog = true;
        try
        {
            var view = await Task.Run(() => _main.State.Schedule.GetLog(_main.Tenant, logId));
            Log = view;
            BuildRows(view);
            var target = highlight is not null ? Entries.FirstOrDefault(e => e.Id == highlight) : Entries.FirstOrDefault(e => e.IsUnscheduled);
            if (target is not null) Highlight(target);
        }
        catch (Exception e) { Error = "Error: " + (e.Message.Length > 0 ? e.Message : "Failed to load log"); }
        finally { LoadingLog = false; }
    }

    private async Task ReloadLog()
    {
        if (Log is null) return;
        var id = Log.Log.Id;
        try
        {
            var view = await Task.Run(() => _main.State.Schedule.GetLog(_main.Tenant, id));
            Log = view; BuildRows(view);
        }
        catch (Exception e) { Error = "Error: " + e.Message; }
    }

    private void BuildRows(ScheduleService.LogView view)
    {
        var selectedId = SelectedEntry?.Id;
        var ordered = view.Entries.OrderBy(e => e.Entry.Position).ToList();
        var rows = ordered.Select(e => new EntryRow(e, e.Entry.CategoryId is string cid ? view.Categories.GetValueOrDefault(cid) : null)).ToList();
        // display times per hour
        foreach (var hourGroup in rows.GroupBy(r => r.Entry.Hour))
        {
            var list = hourGroup.ToList();
            double running = 0;
            for (int i = 0; i < list.Count; i++)
            {
                var r = list[i]; var v = r.View;
                double show;
                if (AnchorOf(v) is int s) { show = s * 1000.0; running = show + v.BreakDurationMs; }
                else
                {
                    show = running;
                    var len = r.HasSong ? r.Entry.Song!.DurationMs : v.PositionType != "music" ? v.BreakDurationMs : 0;
                    running += len;
                    var nextAnchor = list.Skip(i + 1).Select(x => AnchorOf(x.View)).FirstOrDefault(x => x is not null);
                    if (nextAnchor is int na) running = Math.Min(running, na * 1000.0);
                }
                var totalSec = (int)Math.Round(show / 1000);
                r.DisplayTime = $"{r.Entry.Hour:00}:{totalSec / 60:00}:{totalSec % 60:00}";
                r.CanMoveUp = i > 0; r.CanMoveDown = i < list.Count - 1;
            }
        }
        for (int i = 0; i < rows.Count; i++)
        {
            if (!rows[i].HasSong) continue;
            for (int j = i + 1; j < rows.Count; j++)
            {
                // into the next song, or out into a break: both can be previewed
                if (rows[j].IsSpotBreak || rows[j].HasSong) { rows[i].HasMixNext = true; break; }
            }
        }
        Entries.Clear();
        foreach (var r in rows) { r.MixPlaying = TransitionPlayer.Instance.PlayingEntryId == r.Id; Entries.Add(r); }
        UnscheduledRows.Clear(); foreach (var r in rows.Where(r => r.IsUnscheduled)) UnscheduledRows.Add(r);
        SelectedEntry = selectedId is null ? null : Entries.FirstOrDefault(e => e.Id == selectedId);
        foreach (var p in new[] { nameof(UnscheduledCount), nameof(HasUnscheduled), nameof(UnscheduledBadge), nameof(UnscheduledHeading) }) OnPropertyChanged(p);
    }

    /// <summary>A spot break's hard start: the clock position's own start, else the event's.</summary>
    private static int? AnchorOf(ScheduleService.EntryView v) => v.PositionType == "spot_break" && v.OffsetSeconds > 0 ? v.OffsetSeconds : v.EventStartsAtSeconds;

    private void Highlight(EntryRow row)
    {
        foreach (var e in Entries) e.Highlighted = e == row;
        ScrollTo?.Invoke(row);
    }

    [RelayCommand] private void PrevUnscheduled() => StepUnscheduled(-1);
    [RelayCommand] private void NextUnscheduled() => StepUnscheduled(1);

    private void StepUnscheduled(int delta)
    {
        var list = Entries.Where(e => e.IsUnscheduled).ToList();
        if (list.Count == 0) return;
        _unschedIndex = ((_unschedIndex + delta) % list.Count + list.Count) % list.Count;
        Highlight(list[_unschedIndex]);
    }

    [RelayCommand] private void ToggleUnscheduled() => ShowUnscheduled = !ShowUnscheduled;

    [RelayCommand]
    private void GoToUnscheduled(EntryRow row) { ShowUnscheduled = false; Highlight(row); }

    [RelayCommand]
    private async Task PrintSendLog()
    {
        if (Log is null) return;
        if (UnscheduledCount > 0)
        {
            SendWarning = $"⚠ This log has {UnscheduledCount} unscheduled position{(UnscheduledCount == 1 ? "" : "s")}. Fill all positions before sending.";
            _ = Task.Delay(5000).ContinueWith(_ => OnUi(() => SendWarning = null));
            return;
        }
        await PrintSend.ShowAsync(_main.State, _main.Tenant, Log.Log.Id);
    }

    [RelayCommand]
    private void CloseLog()
    {
        TransitionPlayer.Instance.Stop();
        Log = null; Entries.Clear(); SelectedEntry = null; Candidates.Clear(); ShowBubble = false; _bubblePinned = false; ShowUnscheduled = false; Error = null; PanelOpen = false;
        _ = _main.Navigate("schedule");   // the Schedule page lists the logs
    }

    [RelayCommand] private void ClearSelection() { SelectedEntry = null; PanelOpen = false; }
    [RelayCommand] private void OpenLibraryPanel() { LibraryTab = true; PanelOpen = true; }

    // ── Candidates / assign ───────────────────────────────────────────────────

    [RelayCommand]
    public async Task Pick(EntryRow row)
    {
        if (Log is null) return;
        SelectedEntry = row; LibraryTab = false; SelectedCandidate = null; ShowBubble = false; PanelOpen = true;
        Candidates.Clear(); LoadingCandidates = true;
        try
        {
            var list = await Task.Run(() => _main.State.Schedule.Candidates(_main.Tenant, Log.Log.Id, row.Id));
            if (SelectedEntry != row) return;
            Candidates.Clear(); foreach (var c in list) Candidates.Add(new CandidateRow(c));
        }
        catch (Exception e) { Error = e.Message; }
        finally { LoadingCandidates = false; }
    }

    [RelayCommand] private void SelectCandidate(CandidateRow c) => SelectedCandidate = c;

    [RelayCommand]
    private Task AssignCandidate(CandidateRow c) => AssignSong(c.Song.Id);

    [RelayCommand]
    private Task AssignSelectedCandidate() => SelectedCandidate is null ? Task.CompletedTask : AssignSong(SelectedCandidate.Song.Id);

    [RelayCommand]
    private Task AssignLibrary(LibSongRow s) => SelectedEntry is null ? Task.CompletedTask : AssignSong(s.Song.Id);

    private async Task AssignSong(string songId)
    {
        if (Log is null || SelectedEntry is null) return;
        var logId = Log.Log.Id; var entryId = SelectedEntry.Id;
        try
        {
            await Task.Run(() => _main.State.Schedule.ReplaceEntry(_main.Tenant, logId, entryId, songId));
            SelectedEntry = null; Candidates.Clear(); SelectedCandidate = null; ShowBubble = false; PanelOpen = false;
            await ReloadLog();
        }
        catch (Exception e) { await Dialogs.AlertAsync(e.Message.Length > 0 ? e.Message : "That song could not be placed here."); }
    }

    private async Task LoadFallback()
    {
        FallbackSongs.Clear();
        if (FallbackCategory?.Id is not string cid) return;
        LoadingFallback = true;
        try
        {
            var songs = await Task.Run(() => _main.State.Library.ListSongs(_main.Tenant, categoryId: cid));
            foreach (var s in songs.Where(s => s.IsActive && !s.IsHoldback)) FallbackSongs.Add(new LibSongRow(s));
        }
        catch (Exception e) { Error = e.Message; }
        finally { LoadingFallback = false; }
    }

    [RelayCommand]
    private async Task Unschedule(EntryRow row)
    {
        if (Log is null) return;
        if (!await Dialogs.ConfirmAsync("Remove song?", "Clear position", "Yes", "No")) return;
        var logId = Log.Log.Id;
        try { await Task.Run(() => _main.State.Schedule.UnscheduleEntry(_main.Tenant, logId, row.Id)); await ReloadLog(); }
        catch (Exception e) { Error = e.Message; }
    }

    /// <summary>Rows move within their own hour (the rule the arrow buttons had).</summary>
    public bool CanDropOn(EntryRow row, EntryRow target) => row != target && row.Entry.Hour == target.Entry.Hour;

    /// <summary>Drag and drop: the row takes the target row's place, the rest shift by one.</summary>
    private bool _moving;

    public async Task MoveTo(EntryRow row, EntryRow target)
    {
        if (Log is null || _moving || !CanDropOn(row, target)) return;
        _moving = true;
        try { await MoveToCore(row, target); } finally { _moving = false; }
    }

    private async Task MoveToCore(EntryRow row, EntryRow target)
    {
        row = Entries.FirstOrDefault(e => e.Id == row.Id) ?? row; target = Entries.FirstOrDefault(e => e.Id == target.Id) ?? target;
        var list = Entries.ToList();
        var i = list.IndexOf(row); var j = list.IndexOf(target);
        if (i < 0 || j < 0) return;
        list.RemoveAt(i); list.Insert(j, row);
        var ids = list.Select(e => e.Id).ToList();
        var logId = Log.Log.Id;
        try { await Task.Run(() => _main.State.Schedule.Reorder(_main.Tenant, logId, ids)); ReorderError = null; }
        catch (Exception e) { ReorderError = $"⚠ The new order could not be saved ({e.Message}). The log has been reloaded."; }
        await ReloadLog();
        var moved = Entries.FirstOrDefault(e => e.Id == row.Id);
        if (moved is not null) Highlight(moved);
    }

    [RelayCommand] private Task MoveUp(EntryRow row) => Move(row, -1);
    [RelayCommand] private Task MoveDown(EntryRow row) => Move(row, 1);

    private async Task Move(EntryRow row, int delta)
    {
        if (Log is null || _moving) return;
        _moving = true;
        try { await MoveCore(row, delta); } finally { _moving = false; }
    }

    private async Task MoveCore(EntryRow row, int delta)
    {
        row = Entries.FirstOrDefault(e => e.Id == row.Id) ?? row;   // the grid may still hold the pre-reload object
        var list = Entries.ToList();
        var i = list.IndexOf(row); var j = i + delta;
        if (i < 0 || j < 0 || j >= list.Count || list[j].Entry.Hour != row.Entry.Hour) return;
        (list[i], list[j]) = (list[j], list[i]);
        var ids = list.Select(e => e.Id).ToList();
        var logId = Log.Log.Id;
        try { await Task.Run(() => _main.State.Schedule.Reorder(_main.Tenant, logId, ids)); ReorderError = null; }
        catch (Exception e) { ReorderError = $"⚠ The new order could not be saved ({e.Message}). The log has been reloaded."; }
        await ReloadLog();
        var moved = Entries.FirstOrDefault(e => e.Id == row.Id);
        if (moved is not null) Highlight(moved);
    }

    [RelayCommand] private void DismissReorderError() => ReorderError = null;

    public async Task EditSong(EntryRow row)
    {
        if (!row.HasSong) return;
        var owner = MainWindow; if (owner is null) return;
        var songs = Entries.Where(e => e.HasSong).Select(e => e.Entry.SongId!).Distinct().ToList();
        var win = new SongEditWindow(new SongEditViewModel(_main, row.Entry.SongId!, songs));
        var edited = await win.ShowDialog<bool>(owner);
        if (edited || win.SavedAny) await ReloadLog();
    }

    // ── Mix preview ───────────────────────────────────────────────────────────

    [RelayCommand]
    private void MixPreview(EntryRow row)
    {
        var tp = TransitionPlayer.Instance;
        if (tp.IsPlaying) { tp.Stop(); return; }
        var list = Entries.ToList(); var i = list.IndexOf(row);
        EntryRow? next = null; bool intoBreak = false;
        for (int j = i + 1; j < list.Count; j++) { if (list[j].IsSpotBreak) { intoBreak = true; break; } if (list[j].HasSong) { next = list[j]; break; } }
        if (!row.HasSong || (next is null && !intoBreak)) return;
        var folder = _main.State.Settings.MusicFolder;
        var pa = AudioPaths.ResolveAudioFile(row.Entry.Song!.FilePath, folder);
        if (pa is null) { Error = "Audio file not found for the transition preview."; return; }
        bool started;
        if (next is null) started = tp.StartSolo(row.Id, pa, row.Entry.Song!.DurationMs, row.Entry.Song!.SeguePointMs);
        else
        {
            var pb = AudioPaths.ResolveAudioFile(next.Entry.Song!.FilePath, folder);
            if (pb is null) { Error = "Audio file not found for the transition preview."; return; }
            started = tp.Start(row.Id, pa, pb, row.Entry.Song!.DurationMs, row.Entry.Song!.SeguePointMs);
        }
        if (!started) Error = tp.Error; else Flash(tp.Status, 6000);
    }

    // ── Bubble map ────────────────────────────────────────────────────────────

    /// <summary>The 📅 button on a row: show that song's map in the large overlay, kept open until closed.</summary>
    public Task ShowEntryBubble(EntryRow row)
    {
        if (!row.HasSong) return Task.CompletedTask;
        _bubblePinned = true; SelectedCandidate = null;
        BubbleArtist = row.Artist; BubbleNote = "";
        return LoadBubble(row.Entry.Song!);
    }

    private async Task LoadBubble(Song song)
    {
        BubbleTitle = song.Title; ShowBubble = true; BubblePlays = null; BubbleArtistPlays = null;
        var (plays, artist) = await LoadMaps(song);
        if (BubbleTitle != song.Title) return;   // the pointer moved on
        BubblePlays = plays; BubbleArtistPlays = artist;
    }

    /// <summary>Hovering (pinned false) or clicking (pinned true) a candidate shows its map over the log.</summary>
    public async Task ShowCandidateMap(CandidateRow c, bool pinned)
    {
        if (!pinned && _bubblePinned) return;    // a pinned map stays until closed
        _bubblePinned = pinned;
        BubbleTitle = c.Title; BubbleArtist = c.Artist; BubbleNote = c.FailsHard ? "Fails hard rules: " + c.ViolationText : c.ViolationText.Length > 0 ? "Soft: " + c.ViolationText : "";
        ShowBubble = true;
        await LoadCandidateMap(c);
        if (BubbleTitle == c.Title) { BubblePlays = c.MapPlays; BubbleArtistPlays = c.MapArtistPlays; }
    }

    /// <summary>The pointer left the candidate list: an unpinned map goes away.</summary>
    public void CandidatesLeft() { if (!_bubblePinned) ShowBubble = false; }

    /// <summary>(this song's plays, the artist's other plays) as map points; empty lists on error.</summary>
    private async Task<(IReadOnlyList<BubblePlay> Song, IReadOnlyList<BubblePlay> Artist)> LoadMaps(Song song)
    {
        try
        {
            var t = _main.Tenant;
            return await Task.Run(() =>
            {
                var (p1, f1) = _main.State.Schedule.SongScheduleGrid(t, song.Id);
                var (p2, f2) = song.ArtistId.Length > 0 ? _main.State.Schedule.ArtistScheduleGrid(t, song.ArtistId, song.Id) : (new(), new());
                static BubblePlay Pt(ScheduleService.GridPlay p) => new(DateOnly.FromDateTime(p.ScheduledTime), p.ScheduledTime.Hour);
                return ((IReadOnlyList<BubblePlay>)p1.Concat(f1).Select(Pt).ToList(), (IReadOnlyList<BubblePlay>)p2.Concat(f2).Select(Pt).ToList());
            });
        }
        catch { return (Array.Empty<BubblePlay>(), Array.Empty<BubblePlay>()); }
    }

    /// <summary>Hovering a candidate: load its map once so the tooltip can show it.</summary>
    public async Task LoadCandidateMap(CandidateRow c)
    {
        if (c.MapRequested) return;
        c.MapRequested = true;
        var (plays, artist) = await LoadMaps(c.Song);
        c.MapPlays = plays; c.MapArtistPlays = artist;
    }

    [RelayCommand] private void HideBubble() { ShowBubble = false; _bubblePinned = false; }

    // ── Library tab ───────────────────────────────────────────────────────────

    [RelayCommand] private void ShowCandidatesTab() => LibraryTab = false;
    [RelayCommand] private void ShowLibraryTab() => LibraryTab = true;

    private async Task LoadLibrary()
    {
        LibraryLoading = true;
        try
        {
            var cid = LibraryCategory?.Id;
            _libraryAll = await Task.Run(() => _main.State.Library.ListSongs(_main.Tenant, categoryId: cid, activeOnly: true));
            ApplyLibrary();
        }
        catch (Exception e) { Error = e.Message; }
        finally { LibraryLoading = false; }
    }

    private void ApplyLibrary()
    {
        var q = LibrarySearch.Trim().ToLowerInvariant();
        var list = _libraryAll.Where(s => q.Length == 0 || s.Title.ToLowerInvariant().Contains(q) || (s.Artist?.Name ?? "").ToLowerInvariant().Contains(q)).ToList();
        LibraryTotal = list.Count;
        LibrarySongs.Clear(); foreach (var s in list.Take(200)) LibrarySongs.Add(new LibSongRow(s));
        OnPropertyChanged(nameof(LibraryCapped)); OnPropertyChanged(nameof(LibraryCapText));
    }
}
