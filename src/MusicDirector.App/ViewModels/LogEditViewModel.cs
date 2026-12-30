using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Controls;
using MusicDirector.App.Views;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Scheduler;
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
    /// <summary>A line that is an event rather than a song: a FAAI breaknote, or a liner, jingle, sweeper, news or promo event.</summary>
    public bool IsEventItem => !HasSong && View.PositionType is "faai" or "liner" or "jingle" or "sweeper" or "news" or "promo" && (View.EventTitle.Length > 0 || View.EventId.Length > 0);
    private string EventLabel => View.EventTitle.Length > 0 ? View.EventTitle : View.EventId;
    private string EventKind => View.PositionType switch { "faai" => "FAAI", "liner" => "Liner", "jingle" => "Jingle", "sweeper" => "Sweeper", "news" => "News", "promo" => "Promo", _ => View.PositionType };
    public string CatCode => IsEventItem && Category is null ? View.PositionType switch { "faai" => "FAAI", "liner" => "LIN", "jingle" => "JNG", "sweeper" => "SWP", "news" => "NWS", "promo" => "PRO", _ => "—" } : Category?.ShortCode ?? "—";
    public string CatColor => IsEventItem && Category is null ? View.PositionType switch { "faai" => "#2c7be5", "jingle" => "#d35400", "sweeper" => "#16a085", "news" => "#8A2D1E", "promo" => "#8e44ad", _ => "#7f8c8d" } : Category?.Color ?? "#888888";
    public bool IsTimesync => View.PositionType == "timesync";
    public string Title => HasSong ? Entry.Song!.Title : IsUnscheduled ? "UNSCHEDULED POSITION" : IsTimesync ? "⏱ TIMESYNC — next hour starts at :00"
        : IsSpotBreak ? (View.EventTitle.Length > 0 ? View.EventTitle : View.EventId.Length > 0 ? View.EventId : "Spot Break") + (View.EventStartsAtSeconds is int s ? $"  @ {s / 60:00}:{s % 60:00}" : "")
        : IsEventItem ? $"{EventKind}: {EventLabel}"
        : View.Notes.Length > 0 ? View.Notes : Category?.Name ?? "—";
    public string TitleColor => IsUnscheduled ? Converters.Ink.Danger : IsTimesync ? Converters.Ink.Muted : IsSpotBreak ? Converters.Ink.Warn : HasSong || IsEventItem ? Converters.Ink.Text : Converters.Ink.Muted;
    public bool TitleItalic => !HasSong && !IsUnscheduled && !IsSpotBreak && View.Notes.Length > 0;
    public string Artist => Entry.Song?.Artist?.Name ?? "";
    public string Dur => HasSong ? Converters.Fmt.Ms(Entry.Song!.DurationMs) : IsEventItem && View.BreakDurationMs > 0 ? Converters.Fmt.Ms(View.BreakDurationMs) : "";
    public string Score => IsEventItem ? "" : double.TryParse(Entry.RotationScore, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d.ToString("0.0") : "";
    public double Opacity => IsMusic || IsEventItem ? 1 : 0.55;
    public bool ShowPick => IsUnscheduled;
    public bool ShowReplace => IsMusic && HasSong;
    /// <summary>What really aired (the as-played reconcile or a person's call): the time, "did not air", or nothing when it was never reconciled.</summary>
    public bool DidNotAir => Entry.AirStatus == "missed";
    public string AiredText => DidNotAir ? "did not air" : Entry.AirStatus == "played" ? (Entry.PlayedAt is { } p ? p.ToString("HH:mm:ss") : "as scheduled") : "";
    public string AiredTip => Entry.AirStatus is null ? "" : (Entry.AirManual ? "Set by hand. " : "From the as-played log. ") + (DidNotAir ? "This play does not count against the song." : "");
    public string AiredColor => DidNotAir ? Converters.Ink.Danger : Entry.PlayedAt is { } p2 && Entry.ScheduledTime is { } s && p2 != s ? Converters.Ink.Text : Converters.Ink.Muted;
    public bool CanSetAir => IsMusic && HasSong;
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
    [ObservableProperty] private IReadOnlyList<BubbleProjection>? _mapProjected;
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

/// <summary>One line of the "In the log" strip on the candidate card: a neighbouring song, the candidate itself, or a break between songs.</summary>
public sealed record CtxRow(string Time, string Title, string Artist, string Dur, string Detail, bool IsCandidate, bool IsBreak, string Transition)
{
    public bool HasTransition => Transition.Length > 0;
    public string Mark => IsCandidate ? "▶" : IsBreak ? "⏸" : "";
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
    /// <summary>The candidate card's "In the log" strip: at least two songs before the slot, the candidate, at least two songs after.</summary>
    public ObservableCollection<CtxRow> BubbleContext { get; } = new();
    public bool HasBubbleContext => BubbleContext.Count > 0;
    private Song? _ctxPrev, _ctxCand, _ctxNext;
    private string _ctxPrevId = "", _ctxNextId = "";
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

    // ── Rules audit badge: the verdict on the open day, refreshed (debounced, off the UI thread) after every change ──
    [ObservableProperty] private AuditSummary? _auditSummary;
    [ObservableProperty] private bool _auditBusy;
    private string? _auditLogId;
    private int _auditVersion;
    public bool HasAudit => AuditSummary is not null;
    public string AuditText => AuditSummary?.Headline ?? "";
    public string AuditColor => AuditSummary?.Level switch { "error" => Converters.Ink.Danger, "warn" => Converters.Ink.Warn, _ => Converters.Ink.Ok };
    partial void OnAuditSummaryChanged(AuditSummary? value) { OnPropertyChanged(nameof(HasAudit)); OnPropertyChanged(nameof(AuditText)); OnPropertyChanged(nameof(AuditColor)); }

    /// <summary>Re-check the open day about half a second after the last change. The audit is advisory: it never blocks the editor and a failure just hides the badge.</summary>
    private void RefreshAudit()
    {
        var version = ++_auditVersion;
        var log = Log;
        if (log is null) { AuditSummary = null; _auditLogId = null; return; }
        var id = log.Log.Id;
        if (_auditLogId != id) AuditSummary = null;   // a different day: do not show the last one's verdict
        Tenant t;
        try { t = _main.Tenant; } catch { return; }
        _ = Task.Run(async () =>
        {
            await Task.Delay(500);
            if (version != _auditVersion) return;
            AuditSummary? sm = null;
            try { sm = _main.State.Schedule.AuditSummaryOf(t, id); } catch { }
            OnUi(() => { if (version == _auditVersion && Log?.Log.Id == id) { AuditSummary = sm; _auditLogId = id; } });
        });
    }

    /// <summary>Save the full plain-text audit of this day, to send for analysis.</summary>
    [RelayCommand]
    private async Task SaveAudit()
    {
        if (Log is null || AuditBusy) return;
        var logId = Log.Log.Id;
        var station = Log.Log.StationName.Length > 0 ? Log.Log.StationName : _main.State.Tenant?.StationName ?? "";
        var date = Log.Log.ScheduleDate;
        AuditBusy = true;
        try
        {
            var path = await Dialogs.SaveFileAsync("Save rules audit", Audit.SuggestedFileName(station, date), new[] { Dialogs.TextType });
            if (path is null) return;
            var t = _main.Tenant;
            var text = await Task.Run(() => Audit.Render(_main.State.Schedule.AuditLog(t, logId)));
            await File.WriteAllTextAsync(path, text, new System.Text.UTF8Encoding(false));
            await Dialogs.AlertAsync("Rules audit saved to " + path);
        }
        catch (Exception e) { await Dialogs.AlertAsync("The rules audit could not be saved: " + e.Message); }
        finally { AuditBusy = false; }
    }

    /// <summary>Send this day's audit to the licensing server so support can read it (the same report as Rules audit, saved to the cloud).</summary>
    [RelayCommand]
    private async Task SendAuditToSupport()
    {
        if (Log is null || SendAuditBusy) return;
        var logId = Log.Log.Id;
        var t = _main.Tenant;
        SendAuditBusy = true;   // its own flag: not held by the Rules audit save, nor by the background uploads after a Generate
        try
        {
            var info = await _main.CloudBackups.SendAuditAsync(t, logId);
            await Dialogs.AlertAsync($"The rules audit for {info.Date} was sent to support ({info.Headline}).");
        }
        catch (Exception e) { await Dialogs.AlertAsync("The rules audit could not be sent: " + e.Message); }
        finally { SendAuditBusy = false; }
    }

    [ObservableProperty] private bool _sendAuditBusy;

    /// <summary>"Why": the pool this slot was filled from, the rules the pick relaxed and why the other candidates lost.</summary>
    [RelayCommand]
    public async Task Why(EntryRow row)
    {
        if (Log is null || !row.IsMusic) return;
        var logId = Log.Log.Id;
        try
        {
            var t = _main.Tenant;
            var res = await Task.Run(() => _main.State.Schedule.ExplainEntry(t, logId, row.Id));
            await ExplainDialog.ShowAsync($"{row.DisplayTime}  {row.CatCode}  {row.Title}" + (row.Artist.Length > 0 ? " — " + row.Artist : ""), res);
        }
        catch (Exception e) { await Dialogs.AlertAsync("This slot could not be explained: " + e.Message); }
    }

    [ObservableProperty] private IReadOnlyList<BubblePlay>? _bubblePlays;
    [ObservableProperty] private IReadOnlyList<BubblePlay>? _bubbleArtistPlays;
    [ObservableProperty] private IReadOnlyList<BubbleProjection>? _bubbleProjected;
    [ObservableProperty] private string _bubbleArtist = "";
    [ObservableProperty] private string _bubbleNote = "";
    private bool _bubblePinned;
    [ObservableProperty] private string _bubbleTitle = "";
    [ObservableProperty] private bool _showBubble;
    private List<Song> _libraryAll = new();
    private int _unschedIndex = -1;
    public event Action<EntryRow>? ScrollTo;
    /// <summary>Raised to bring a row to the top of the grid (the hour shortcuts).</summary>
    public event Action<EntryRow>? ScrollToTop;
    /// <summary>The hours this log has entries for, for the shortcut strip.</summary>
    public ObservableCollection<int> Hours { get; } = new();

    [RelayCommand]
    private void GoToHour(int hour)
    {
        var row = Entries.FirstOrDefault(e => e.Entry.Hour == hour);
        if (row is null) return;
        SelectedEntry = row;
        ScrollToTop?.Invoke(row);
    }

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
            var logs = _main.State.Schedule.ListVisibleLogs(t);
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

    // ── Which clock built this log ──
    private Dictionary<string, string> _clockNames = new();
    private Dictionary<string, string> _entryClock = new();
    private string? _mainClock;
    [ObservableProperty] private string _clockLabel = "";
    public IReadOnlyList<(string Id, string Name)> UsedClocks => _clockNames.Select(k => (k.Key, k.Value)).OrderBy(x => x.Item1 == _mainClock ? 0 : 1).ThenBy(x => x.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    /// <summary>The clock a position came from (the log's own clock when the position no longer points at one).</summary>
    public (string Id, string Name)? ClockOf(EntryRow row)
    {
        if (!_entryClock.TryGetValue(row.Id, out var id))
        {
            if (!string.IsNullOrEmpty(row.Entry.ClockPositionId)) return null;   // its position is gone: do not guess
            id = _mainClock;
        }
        return id is not null && _clockNames.TryGetValue(id, out var n) ? (id, n) : null;
    }
    private void LoadClocks(ScheduleService.LogView view)
    {
        try { (_clockNames, _entryClock, _mainClock) = _main.State.Schedule.LogClocks(_main.Tenant, view.Log.Id); }
        catch { _clockNames = new(); _entryClock = new(); _mainClock = null; }
        var list = UsedClocks;
        ClockLabel = list.Count == 0 ? "" : list.Count == 1 ? $"Clock: {list[0].Name}" : $"Clocks: {string.Join(", ", list.Select(c => c.Name))} (by hour)";
    }
    /// <summary>Open a clock in the clock editor (asks first when this log has unsaved work).</summary>
    public Task OpenClock(string clockId, EntryRow? row = null)
    {
        var at = row ?? SelectedEntry;   // the log is reopened on this line, where you left off
        var pos = row is not null && _entryClock.GetValueOrDefault(row.Id) == clockId && !string.IsNullOrEmpty(row.Entry.ClockPositionId) ? row.Entry.ClockPositionId : null;
        var back = Log is null ? null : new OpenRequest(Log.Log.Id, at?.Id);
        return _main.Navigate("clocks", new ClocksViewModel.OpenRequest(clockId, pos, back, "← Back to log " + LogDate));
    }

    private void BuildRows(ScheduleService.LogView view)
    {
        LoadClocks(view);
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
        Hours.Clear(); foreach (var h in rows.Select(r => r.Entry.Hour).Distinct().OrderBy(h => h)) Hours.Add(h);
        Entries.Clear();
        foreach (var r in rows) { r.MixPlaying = TransitionPlayer.Instance.PlayingEntryId == r.Id; Entries.Add(r); }
        UnscheduledRows.Clear(); foreach (var r in rows.Where(r => r.IsUnscheduled)) UnscheduledRows.Add(r);
        SelectedEntry = selectedId is null ? null : Entries.FirstOrDefault(e => e.Id == selectedId);
        foreach (var p in new[] { nameof(UnscheduledCount), nameof(HasUnscheduled), nameof(UnscheduledBadge), nameof(UnscheduledHeading) }) OnPropertyChanged(p);
        RefreshAudit();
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

    // ── What aired (the as-played log) ──
    [ObservableProperty] private bool _reconcileBusy;

    /// <summary>Find the as-played file for this day (a picker when it is not where the settings say), show what reconciling would do, and apply it when asked.</summary>
    [RelayCommand]
    private async Task ReconcileAsPlayed()
    {
        if (Log is null || ReconcileBusy) return;
        var date = Log.Log.ScheduleDate; var t = _main.Tenant; var svc = _main.State.AsPlayed;
        ReconcileBusy = true;
        try
        {
            var rp = await Task.Run(() => svc.ResolvePath(t, date));
            var path = rp.Path;
            if (path is null || !await Task.Run(() => File.Exists(path)))
            {
                var why = rp.Path is null ? $"The as-played file for {date:yyyy-MM-dd} cannot be located from the settings ({rp.Problem})." : $"There is no as-played file at {rp.Path}";
                if (!await Dialogs.ConfirmAsync(why + "\n\nChoose the file to reconcile with?", "Reconcile with as-played", "Choose file…")) return;
                path = await Dialogs.PickFileAsync($"As-played file for {date:yyyy-MM-dd}", new[] { Dialogs.CsvType, Dialogs.TextType, Avalonia.Platform.Storage.FilePickerFileTypes.All }, rp.Path);
                if (path is null) return;
            }
            var file = path;
            var plan = await Task.Run(() => svc.PlanFromFile(t, date, file));
            if (plan.RowCount == 0)
            {
                await Dialogs.AlertAsync("No lines could be read from that file." + (plan.Problems.Count > 0 ? "\nFirst problem: " + plan.Problems[0] : ""), "Reconcile with as-played");
                return;
            }
            if (!await AsPlayedDialog.ShowAsync(plan, file)) return;
            var r = await Task.Run(() => svc.Apply(plan));
            await ReloadLog();
            Flash($"Reconciled: {r.Moved} moved, {r.Missed} did not air.");
        }
        catch (Exception e) { await Dialogs.AlertAsync("The as-played reconcile failed: " + e.Message); }
        finally { ReconcileBusy = false; }
    }

    [RelayCommand]
    public async Task DidNotAirRow(EntryRow row) => await SetAir(row, "missed", null);

    /// <summary>"Aired at…": a time of day (the day is the entry's own, or the next/previous one when it is hours away).</summary>
    [RelayCommand]
    public async Task AiredAtRow(EntryRow row)
    {
        if (row.Entry.ScheduledTime is not { } sched) return;
        var initial = (row.Entry.PlayedAt ?? sched).ToString("HH:mm:ss");
        var text = await Dialogs.PromptAsync($"What time did \"{row.Title}\" air? (HH:mm or HH:mm:ss)", "Aired at", initial);
        if (text is null) return;
        if (!TimeOnly.TryParseExact(text.Trim(), new[] { "H:mm:ss", "H:mm", "HHmmss", "HHmm" }, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var tod))
        { await Dialogs.AlertAsync("Enter the time as HH:mm or HH:mm:ss, for example 07:48:47."); return; }
        var at = sched.Date + tod.ToTimeSpan();
        if (at < sched.AddHours(-12)) at = at.AddDays(1); else if (at > sched.AddHours(12)) at = at.AddDays(-1);   // around midnight
        await SetAir(row, "played", at);
    }

    [RelayCommand]
    public async Task ResetAirRow(EntryRow row)
    {
        if (Log is null) return;
        var t = _main.Tenant;
        try { await Task.Run(() => _main.State.AsPlayed.ClearAir(t, row.Id)); await ReloadLog(); }
        catch (Exception e) { Error = e.Message; }
    }

    private async Task SetAir(EntryRow row, string status, DateTime? at)
    {
        if (Log is null) return;
        var t = _main.Tenant;
        try { await Task.Run(() => _main.State.AsPlayed.SetAir(t, row.Id, status, at)); await ReloadLog(); }
        catch (Exception e) { Error = e.Message; }
    }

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
        RefreshAudit();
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
        BubbleContext.Clear(); _ctxPrev = _ctxNext = _ctxCand = null; OnPropertyChanged(nameof(HasBubbleContext));
        BubbleArtist = row.Artist; BubbleNote = "";
        return LoadBubble(row.Entry.Song!);
    }

    private async Task LoadBubble(Song song)
    {
        BubbleTitle = song.Title; ShowBubble = true; BubblePlays = null; BubbleArtistPlays = null; BubbleProjected = null;
        var (plays, artist, projected) = await LoadMaps(song);
        if (BubbleTitle != song.Title) return;   // the pointer moved on
        BubblePlays = plays; BubbleArtistPlays = artist; BubbleProjected = projected;
    }

    /// <summary>Hovering (pinned false) or clicking (pinned true) a candidate shows its map over the log.</summary>
    public async Task ShowCandidateMap(CandidateRow c, bool pinned)
    {
        if (!pinned && _bubblePinned) return;    // a pinned map stays until closed
        _bubblePinned = pinned;
        BubbleTitle = c.Title; BubbleArtist = c.Artist; BubbleNote = c.FailsHard ? "Fails hard rules: " + c.ViolationText : c.ViolationText.Length > 0 ? "Soft: " + c.ViolationText : "";
        BuildContext(c);
        ShowBubble = true;
        await LoadCandidateMap(c);
        if (BubbleTitle == c.Title) { BubblePlays = c.MapPlays; BubbleArtistPlays = c.MapArtistPlays; BubbleProjected = c.MapProjected; }
    }

    private static string Mm(int ms) => ms <= 0 ? "—" : $"{ms / 60000}:{ms / 1000 % 60:00}";
    private static string Info(Song s) => string.Join(" · ", new[] { s.Bpm > 0 ? s.Bpm + " BPM" : "", s.Key ?? "", s.Energy > 0 ? "E" + s.Energy : "", s.Tempo ?? "" }.Where(x => x.Length > 0));

    /// <summary>How one song leads into the next, in the numbers a music director reads at a join.</summary>
    private static string Join(Song a, Song b)
    {
        var parts = new List<string>();
        if (a.Bpm > 0 && b.Bpm > 0) parts.Add($"BPM {a.Bpm} → {b.Bpm} ({b.Bpm - a.Bpm:+0;-0;0})");
        if (!string.IsNullOrEmpty(a.Key) && !string.IsNullOrEmpty(b.Key)) parts.Add($"key {a.Key} → {b.Key}");
        if (a.Energy > 0 && b.Energy > 0 && a.Energy != b.Energy) parts.Add($"energy {a.Energy} → {b.Energy}");
        if (!string.IsNullOrEmpty(a.Tempo) && !string.IsNullOrEmpty(b.Tempo) && a.Tempo != b.Tempo) parts.Add($"tempo {a.Tempo} → {b.Tempo}");
        return string.Join("  ·  ", parts);
    }

    /// <summary>Fill the card's strip for this candidate: the two songs before the selected slot and the two after (more when a break sits between),
    /// so every join into and out of the candidate can be read, and heard with the preview buttons.</summary>
    private void BuildContext(CandidateRow c)
    {
        BubbleContext.Clear(); _ctxPrev = _ctxNext = null; _ctxCand = c.Song;
        if (SelectedEntry is null) { OnPropertyChanged(nameof(HasBubbleContext)); return; }
        var list = Entries.ToList(); var i = list.IndexOf(SelectedEntry);
        if (i < 0) { OnPropertyChanged(nameof(HasBubbleContext)); return; }
        // walk outwards, keeping songs (and the spot breaks between them) until two songs are found on each side
        var before = new List<EntryRow>(); int songs = 0;
        for (int j = i - 1; j >= 0 && songs < 2; j--)
        {
            if (list[j].HasSong) { before.Insert(0, list[j]); songs++; }
            else if (list[j].IsSpotBreak || list[j].IsUnscheduled) before.Insert(0, list[j]);
        }
        var after = new List<EntryRow>(); songs = 0;
        for (int j = i + 1; j < list.Count && songs < 2; j++)
        {
            if (list[j].HasSong) { after.Add(list[j]); songs++; }
            else if (list[j].IsSpotBreak || list[j].IsUnscheduled) after.Add(list[j]);
        }
        Song? last = null; bool afterBreak = false;
        void AddRow(EntryRow r)
        {
            if (r.IsSpotBreak || r.IsUnscheduled) { BubbleContext.Add(new CtxRow(r.DisplayTime, "— " + (r.IsUnscheduled ? "empty slot" : r.View.EventTitle.Length > 0 ? r.View.EventTitle : "spot break") + " —", "", "", "", false, true, "")); afterBreak = true; return; }
            var sg = r.Entry.Song!;
            BubbleContext.Add(new CtxRow(r.DisplayTime, sg.Title, sg.Artist?.Name ?? "", Mm(sg.DurationMs), Info(sg), false, false, last is not null && !afterBreak ? Join(last, sg) : ""));
            last = sg; afterBreak = false;
        }
        foreach (var r in before) AddRow(r);
        var cs = c.Song;
        BubbleContext.Add(new CtxRow(SelectedEntry.DisplayTime, cs.Title, cs.Artist?.Name ?? "", Mm(cs.DurationMs), Info(cs), true, false, last is not null && !afterBreak ? Join(last, cs) : ""));
        _ctxPrev = last is not null && !afterBreak ? last : null; _ctxPrevId = "cand-in";
        last = cs; afterBreak = false;
        bool firstAfter = true;
        foreach (var r in after)
        {
            if (firstAfter && r.HasSong) { _ctxNext = r.Entry.Song; _ctxNextId = "cand-out"; }
            if (r.IsSpotBreak || r.IsUnscheduled) firstAfter = false;
            AddRow(r); if (r.HasSong) firstAfter = false;
        }
        OnPropertyChanged(nameof(HasBubbleContext)); OnPropertyChanged(nameof(CanPreviewIn)); OnPropertyChanged(nameof(CanPreviewOut));
    }

    public bool CanPreviewIn => _ctxPrev is not null && _ctxCand is not null;
    public bool CanPreviewOut => _ctxNext is not null && _ctxCand is not null;

    /// <summary>Hear the join from the song before into the candidate (or from the candidate into the song after).</summary>
    private void PreviewJoin(Song a, Song b, string id)
    {
        var tp = TransitionPlayer.Instance;
        if (tp.IsPlaying) { tp.Stop(); return; }
        var folder = _main.State.Settings.MusicFolder;
        var pa = AudioPaths.ResolveAudioFile(a.FilePath, folder); var pb = AudioPaths.ResolveAudioFile(b.FilePath, folder);
        if (pa is null || pb is null) { Error = "Audio file not found for the transition preview."; return; }
        if (!tp.Start(id, pa, pb, a.DurationMs, a.SeguePointMs)) Error = tp.Error; else Flash(tp.Status, 6000);
    }

    [RelayCommand] private void PreviewCandidateIn() { if (_ctxPrev is not null && _ctxCand is not null) PreviewJoin(_ctxPrev, _ctxCand, _ctxPrevId); }
    [RelayCommand] private void PreviewCandidateOut() { if (_ctxCand is not null && _ctxNext is not null) PreviewJoin(_ctxCand, _ctxNext, _ctxNextId); }

    /// <summary>The pointer left the candidate list: an unpinned map goes away.</summary>
    public void CandidatesLeft() { if (!_bubblePinned) ShowBubble = false; }

    /// <summary>(this song's plays, the artist's other plays) as map points; empty lists on error.</summary>
    private Task<(IReadOnlyList<BubblePlay> Song, IReadOnlyList<BubblePlay> Artist, IReadOnlyList<BubbleProjection> Projected)> LoadMaps(Song song) => SongMaps.LoadAsync(_main, song);

    /// <summary>Hovering a candidate: load its map once so the tooltip can show it.</summary>
    public async Task LoadCandidateMap(CandidateRow c)
    {
        if (c.MapRequested) return;
        c.MapRequested = true;
        var (plays, artist, projected) = await LoadMaps(c.Song);
        c.MapPlays = plays; c.MapArtistPlays = artist; c.MapProjected = projected;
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
