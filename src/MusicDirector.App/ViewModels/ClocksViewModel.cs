using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Controls;
using MusicDirector.App.Views;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class ClockItem : ObservableObject
{
    public Clock Clock { get; }
    [ObservableProperty] private bool _isSelected;
    /// <summary>No week grid puts this clock on the air: shown greyed in the list (still clickable).</summary>
    public bool IsUnused { get; }
    public double ListOpacity => IsUnused ? 0.45 : 1;
    public ClockItem(Clock c, bool unused = false) { Clock = c; IsUnused = unused; }
    public string Name => Clock.Name;
    public bool IsHidden => Clock.IsHidden;
    public string PositionsLabel => $"{Clock.Positions.Count} positions" + (Clock.IsHidden ? " · hidden" : "");
}

public sealed partial class CatCheck : ObservableObject
{
    public Category Category { get; }
    [ObservableProperty] private bool _isChecked;
    public CatCheck(Category c, bool on) { Category = c; _isChecked = on; }
}

public sealed partial class RuleCategoryChoice : ObservableObject
{
    public Category Category { get; }
    [ObservableProperty] private bool _hasRules;
    public RuleCategoryChoice(Category c, bool has) { Category = c; _hasRules = has; }
    public string Label => $"{Category.ShortCode} — {Category.Name}{(HasRules ? " ✓" : "")}";
    partial void OnHasRulesChanged(bool value) => OnPropertyChanged(nameof(Label));
}

/// <summary>One row of the positions table.</summary>
public sealed partial class PositionVm : ObservableObject
{
    public static readonly string[] Types = { "music", "spot_break", "liner", "jingle", "sweeper", "faai", "news", "promo", "note", "timesync" };
    private readonly ClocksViewModel _owner;
    public string? Id { get; }
    public List<string> AlternateCategoryIds { get; }
    /// <summary>Hard start inside the hour (seconds), stored in offset_seconds; 0 = follow the event's start time.</summary>
    [ObservableProperty] private int _offsetSeconds;
    public bool IsBreak { get; }
    /// <summary>Break length set on the position (0 = use the event's own length).</summary>
    [ObservableProperty] private int _breakDurationMs;
    public bool IsTimesync => Type == "timesync";
    /// <summary>The effective hard start in seconds: the position's own, else the event's, else null (floating).</summary>
    public int? EffectiveStartSeconds => OffsetSeconds > 0 ? OffsetSeconds : ResolvedEvent?.StartsAtSeconds;
    /// <summary>Start time as m:ss; blank means floating (placed after what comes before it).</summary>
    public string StartsAtText
    {
        get => EffectiveStartSeconds is int s ? $"{s / 60}:{s % 60:00}" : "";
        set
        {
            int sec;
            try { sec = (Converters.Fmt.ParseTimeMs(value) ?? 0) / 1000; } catch (FormatException) { OnPropertyChanged(); return; }
            if (sec >= 3600) { OnPropertyChanged(); return; }
            if (ResolvedEvent?.StartsAtSeconds is int es && sec == es) sec = 0;   // same as the event: keep following it
            OffsetSeconds = sec;
        }
    }
    /// <summary>A Timesync's target time as MM:SS. Always a real value (00:00 when none was entered), never a grey hint.</summary>
    public string SyncTargetText
    {
        get => $"{OffsetSeconds / 60:00}:{OffsetSeconds % 60:00}";
        set
        {
            int sec;
            if (!(value ?? "").Contains(':')) { OnPropertyChanged(); return; }   // MM:SS only: a bare number would be read as seconds
            try { sec = (Converters.Fmt.ParseTimeMs(value) ?? 0) / 1000; } catch (FormatException) { OnPropertyChanged(); return; }
            if (sec < 0 || sec >= 3600) { OnPropertyChanged(); return; }   // it has to stay inside the hour
            OffsetSeconds = sec;
            OnPropertyChanged();   // show it in the MM:SS form whatever was typed (5:3 -> 05:03)
        }
    }
    partial void OnOffsetSecondsChanged(int value) { OnPropertyChanged(nameof(SyncTargetText)); OnPropertyChanged(nameof(StartsAtText)); OnPropertyChanged(nameof(EffectiveStartSeconds)); _owner.PositionsChanged(); }
    /// <summary>The break duration as m:ss; blank shows the event's own length as the effective value.</summary>
    public string BreakDurationText
    {
        get => BreakDurationMs > 0 ? Converters.Fmt.Ms(BreakDurationMs) : (ResolvedEvent is { DurationMs: > 0 } ev ? Converters.Fmt.Ms(ev.DurationMs) : "");
        set
        {
            int ms = 0;
            try { ms = Converters.Fmt.ParseTimeMs(value) ?? 0; } catch (FormatException) { OnPropertyChanged(); return; }
            if (ResolvedEvent is { DurationMs: > 0 } ev && ms == ev.DurationMs) ms = 0;   // same as the event: keep following it
            BreakDurationMs = ms;
        }
    }
    partial void OnBreakDurationMsChanged(int value) { OnPropertyChanged(nameof(BreakDurationText)); _owner.PositionsChanged(); }

    [ObservableProperty] private string _type;
    [ObservableProperty] private string? _categoryId;
    [ObservableProperty] private string _eventId;
    [ObservableProperty] private string _notes;
    [ObservableProperty] private string _running = "—";
    [ObservableProperty] private Event? _resolvedEvent;
    [ObservableProperty] private bool _eventLookedUp;
    [ObservableProperty] private int _index;
    [ObservableProperty] private string _length = "";   // the line's approximate length, shown in the clock
    [ObservableProperty] private bool _hardSync;   // Timesync: exported as a Hard instead of a Soft Fixed Time Marker
    partial void OnHardSyncChanged(bool value) => _owner.PositionsChanged();

    public PositionVm(ClocksViewModel owner, ClockPosition p)
    {
        _owner = owner; Id = p.Id; AlternateCategoryIds = p.AlternateCategoryIds.ToList(); _offsetSeconds = p.OffsetSeconds; IsBreak = p.IsBreak; _breakDurationMs = p.BreakDurationMs; _hardSync = p.HardSync;
        _type = p.PositionType; _categoryId = p.CategoryId; _eventId = p.EventId ?? ""; _notes = p.Notes;
        SyncChoices();
    }

    public PositionVm(ClocksViewModel owner, string type, string? categoryId)
    {
        _owner = owner; Id = null; AlternateCategoryIds = new(); _type = type; _categoryId = categoryId; _eventId = ""; _notes = "";
        SyncChoices();
    }

    private static readonly string[] TypesWithoutFaai = Types.Where(x => x != "faai").ToArray();
    /// <summary>FAAI is offered as a position type only when this station has its FAAI address and key set (a position already of that type keeps it).</summary>
    public string[] TypeChoices => _owner.FaaiConfigured || Type == "faai" ? Types : TypesWithoutFaai;

    /// <summary>The category as a list item. The list always contains the current value, so a
    /// category missing from the type's list (or "??") is kept rather than wiped by the ComboBox.</summary>
    public CategoryChoice? CategoryChoice
    {
        get => CategoryChoices.FirstOrDefault(c => c.Id == (string.IsNullOrEmpty(CategoryId) ? null : CategoryId));
        set { if (value is null) return; if (CategoryId != value.Id) { CategoryId = value.Id; } }
    }
    public EventChoice? SpotBreakChoice
    {
        get => SpotBreakChoices.FirstOrDefault(c => c.EventId == EventId);
        set { if (value is null) return; if (EventId != value.EventId) EventId = value.EventId; }
    }
    public const string RefreshChoiceId = "\u0001refresh";
    public EventChoice? FaaiChoice
    {
        get => FaaiChoices.FirstOrDefault(c => c.EventId == EventId);
        set
        {
            if (value is null) return;
            if (value.EventId == RefreshChoiceId)
            {
                // the first entry of the list is an action, not a breaknote: pull the latest from FAAI and show the line's own choice again
                _owner.RefreshFaaiCommand.Execute(null);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(FaaiChoice)));
                return;
            }
            if (EventId != value.EventId) EventId = value.EventId;
        }
    }
    public bool IsNote => Type == "note";
    public bool IsFaai => Type == "faai";
    public bool IsSpotBreak => Type == "spot_break";
    /// <summary>News has no start/event box, but its length is edited in the same "dur" box as a break's.</summary>
    public bool IsNews => Type == "news";
    public bool IsCategoryType => Type is "music" or "liner" or "jingle" or "sweeper" or "news" or "promo";
    public bool HasEventInput => Type is "liner" or "jingle" or "sweeper" or "news" or "promo";   // FAAI has its own dropdown of breaknote names

    // The dropdown lists are stable collections updated in place. Handing a ComboBox a new list
    // while the user picks from it resets its selection to the first entry ("— select —"), which
    // was writing an empty event back into the position.
    public ObservableCollection<CategoryChoice> CategoryChoices { get; } = new();
    public ObservableCollection<EventChoice> SpotBreakChoices { get; } = new();
    public ObservableCollection<EventChoice> FaaiChoices { get; } = new();

    /// <summary>Refill the lists from the owner's current categories and spot-break events, keeping
    /// an entry for the row's own value if it is not in them.</summary>
    public void SyncChoices()
    {
        var cats = (Type == "music" ? _owner.MusicChoices : _owner.NonMusicChoices).ToList();
        if (!string.IsNullOrEmpty(CategoryId) && cats.All(c => c.Id != CategoryId))
        {
            var cat = _owner.CategoryById(CategoryId);
            cats.Add(new CategoryChoice(CategoryId, cat is null ? "(unknown category)" : $"{cat.ShortCode} — {cat.Name}"));
        }
        ReplaceAll(CategoryChoices, cats);
        var evs = _owner.SpotBreakChoices.ToList();
        if (EventId.Length > 0 && evs.All(c => c.EventId != EventId)) evs.Add(new EventChoice(EventId, EventId));
        ReplaceAll(SpotBreakChoices, evs);
        var fa = _owner.FaaiChoices.ToList();
        if (EventId.Length > 0 && Type == "faai" && fa.All(c => c.EventId != EventId)) fa.Add(new EventChoice(EventId, _owner.EventTitleOf(EventId) ?? EventId));
        ReplaceAll(FaaiChoices, fa);
        OnPropertyChanged(nameof(CategoryChoice)); OnPropertyChanged(nameof(SpotBreakChoice)); OnPropertyChanged(nameof(FaaiChoice));
    }

    private static void ReplaceAll<T>(ObservableCollection<T> target, List<T> items)
    {
        if (target.SequenceEqual(items)) return;
        target.Clear();
        foreach (var i in items) target.Add(i);
    }
    public Category? Category => CategoryId is null ? null : _owner.CategoryById(CategoryId);
    public string TintColor => IsSpotBreak ? Converters.Ink.Warn : IsTimesync ? Converters.Ink.Muted : Category?.Color ?? (IsNote ? Converters.Ink.Warn : "#000000");
    public double TintOpacity => IsSpotBreak ? 0.25 : IsTimesync ? 0.18 : Category is not null ? 0.27 : IsNote ? 0.08 : 0;
    public string EventBorder => EventId.Length == 0 ? Converters.Ink.Rule : ResolvedEvent is not null ? Converters.Ink.Ok : EventLookedUp ? Converters.Ink.Danger : Converters.Ink.Rule;
    public string EventTitle => ResolvedEvent?.Title ?? "";
    public string SpotBreakInfo => ResolvedEvent is null ? "" : (ResolvedEvent.StartsAtSeconds is int s ? $"@ {s / 60}:{s % 60:00}  " : "") + Converters.Fmt.Ms(ResolvedEvent.DurationMs);

    partial void OnTypeChanged(string? oldValue, string newValue)
    {
        if (newValue is null) { Type = oldValue ?? "music"; return; }
        if (oldValue is not null && oldValue != newValue)
        {
            // the second column belongs to the type: a music category does not fit a liner (nor the reverse), and an event is of its own type
            bool wasMusic = oldValue == "music", isMusic = newValue == "music";
            if (wasMusic != isMusic || newValue is not ("music" or "liner" or "jingle" or "sweeper" or "news" or "promo")) CategoryId = null;
            if (!string.IsNullOrEmpty(EventId)) EventId = "";
        }
        SyncChoicesLater();
        foreach (var p in new[] { nameof(IsNote), nameof(IsFaai), nameof(IsSpotBreak), nameof(IsNews), nameof(IsTimesync), nameof(IsCategoryType), nameof(HasEventInput), nameof(TintColor), nameof(TintOpacity) }) OnPropertyChanged(p);
        _owner.PositionsChanged();
    }
    /// <summary>The dropdown lists are refilled after the selection that caused the change has finished: clearing a list while its own ComboBox is still handling a selection crashed the program.</summary>
    private void SyncChoicesLater() => Avalonia.Threading.Dispatcher.UIThread.Post(SyncChoices);
    partial void OnCategoryIdChanged(string? value) { SyncChoicesLater(); OnPropertyChanged(nameof(Category)); OnPropertyChanged(nameof(TintColor)); OnPropertyChanged(nameof(TintOpacity)); _owner.PositionsChanged(); }
    partial void OnEventIdChanged(string? oldValue, string newValue)
    {
        if (newValue is null) { EventId = oldValue ?? ""; return; }
        SyncChoicesLater(); _owner.ResolveEvent(this); _owner.PositionsChanged();
    }
    partial void OnNotesChanged(string value) => _owner.PositionsChanged();
    partial void OnResolvedEventChanged(Event? value) { OnPropertyChanged(nameof(EventBorder)); OnPropertyChanged(nameof(EventTitle)); OnPropertyChanged(nameof(SpotBreakInfo)); OnPropertyChanged(nameof(StartsAtText)); OnPropertyChanged(nameof(EffectiveStartSeconds)); OnPropertyChanged(nameof(BreakDurationText)); }
    partial void OnEventLookedUpChanged(bool value) => OnPropertyChanged(nameof(EventBorder));

    public ClockPosition ToPosition(int index) => new()
    {
        Id = Id ?? "", OrderIndex = index, PositionType = Type, CategoryId = string.IsNullOrEmpty(CategoryId) ? null : CategoryId, AlternateCategoryIds = AlternateCategoryIds,
        EventId = EventId.Trim().Length > 0 ? EventId.Trim() : null, OffsetSeconds = OffsetSeconds, IsBreak = IsBreak, BreakDurationMs = BreakDurationMs, Notes = Notes, HardSync = HardSync,
    };
}

public sealed record EventChoice(string EventId, string Label);

public sealed partial class ClocksViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    /// <summary>This station has its FAAI address and key: only then is FAAI offered in the clock editor.</summary>
    [ObservableProperty] private bool _faaiConfigured;
    /// <summary>Another page asking for a clock to be opened: which clock, which position to show, and where the back arrow returns to.</summary>
    public sealed record OpenRequest(string ClockId, string? PositionId = null, LogEditViewModel.OpenRequest? BackToLog = null, string BackLabel = "");
    private OpenRequest? _openRequest;
    [ObservableProperty] private string _backLabel = "";
    public bool HasBack => _back is not null;
    private LogEditViewModel.OpenRequest? _back;
    /// <summary>Raised when a position was asked for, so the view can scroll to it and mark it.</summary>
    public event Action<PositionVm>? PositionTargeted;

    [RelayCommand]
    private async Task BackToLog() { if (_back is not null) await _main.Navigate("log", _back); }

    public ClocksViewModel(MainViewModel main, OpenRequest? open = null)
    {
        _main = main;
        _openRequest = open; _back = open?.BackToLog; BackLabel = open?.BackLabel ?? "";
        RuleEditor = new RuleListViewModel(showColor: false, offerAutomationCategory: false);
        RuleEditor.EstimateProvider = RuleEstimateFor;
        // the library's values for the per-value rules' pickers: read in the background the first time one is asked for, and the pickers refresh when they arrive
        List<MusicDirector.Core.Models.Song>? valueSongs = null; bool valueLoading = false;
        var valueChoices = new Dictionary<string, IReadOnlyList<string>>();
        RuleEditor.ValueProvider = attr =>
        {
            if (valueSongs is not null) return valueChoices.TryGetValue(attr, out var l) ? l : valueChoices[attr] = RuleValueChoices.For(valueSongs, attr);
            if (!valueLoading)
            {
                valueLoading = true;
                var tenant = _main.State.Tenant;
                _ = Task.Run(() =>
                {
                    List<MusicDirector.Core.Models.Song> songs;
                    try { songs = tenant is null ? new() : _main.State.Library.ListSongs(tenant); } catch { songs = new(); }
                    OnUi(() => { valueSongs = songs; valueChoices.Clear(); RuleEditor.RefreshValueChoices(); });
                });
            }
            return Array.Empty<string>();
        };
        RuleEditor.Changed += () => { if (RuleCategory is not null) { _pendingRules[RuleCategory.Category.Id] = RuleEditor.ToRules(); RulesDirty = true; RuleCategory.HasRules = RuleEditor.Rules.Count > 0; } };
    }

    public ObservableCollection<ClockItem> Clocks { get; } = new();
    public ObservableCollection<PositionVm> Positions { get; } = new();
    public ObservableCollection<CategoryChoice> MusicChoices { get; } = new();
    public ObservableCollection<CategoryChoice> NonMusicChoices { get; } = new();
    public ObservableCollection<EventChoice> SpotBreakChoices { get; } = new();
    public ObservableCollection<EventChoice> FaaiChoices { get; } = new();
    public string? EventTitleOf(string eventId) => _eventCache.TryGetValue(eventId, out var e) ? e?.Title : null;
    public ObservableCollection<Category> Chips { get; } = new();
    public ObservableCollection<CatCheck> AllowedMusic { get; } = new();
    public ObservableCollection<CatCheck> AllowedNonMusic { get; } = new();
    public ObservableCollection<RuleCategoryChoice> RuleCategories { get; } = new();
    public RuleListViewModel RuleEditor { get; }

    private List<Category> _categories = new();
    private Dictionary<string, int> _stats = new();
    private readonly Dictionary<string, Event?> _eventCache = new();
    private readonly Dictionary<string, List<Rule>> _pendingRules = new();
    private bool _applying;

    [ObservableProperty] private Clock? _selected;
    [ObservableProperty] private int _tab;
    [ObservableProperty] private bool _showNew;
    [ObservableProperty] private string _newName = "";
    [ObservableProperty] private string _newDescription = "";
    [ObservableProperty] private string _clockName = "";
    [ObservableProperty] private bool _positionsDirty;
    [ObservableProperty] private string _totalNote = "";
    [ObservableProperty] private bool _rulesDirty;
    [ObservableProperty] private bool _saving;
    [ObservableProperty] private string? _saveError;
    [ObservableProperty] private bool _includeBreaks;
    [ObservableProperty] private string _totalText = "0:00";
    [ObservableProperty] private List<DialSlice> _slices = new();
    [ObservableProperty] private bool _allowedAll = true;
    [ObservableProperty] private bool _allowedSaved;
    [ObservableProperty] private RuleCategoryChoice? _ruleCategory;

    public bool HasSelected => Selected is not null;
    public bool ShowPlaceholder => Selected is null && !ShowNew;
    public bool HasPositions => Positions.Count > 0;
    public bool IsDirty => PositionsDirty || RulesDirty;
    public bool TabPositions => Tab == 0; public bool TabCategories => Tab == 1; public bool TabRules => Tab == 2;
    public string SaveLabel => Saving ? "Saving…" : "Save Changes";
    public bool HasRuleCategory => RuleCategory is not null;
    public bool ShowNoRulesHint => RuleCategory is not null && RuleEditor.Rules.Count == 0 && !RuleEditor.ShowAddForm;

    partial void OnSelectedChanged(Clock? value)
    {
        OnPropertyChanged(nameof(HasSelected)); OnPropertyChanged(nameof(ShowPlaceholder));
    }

    // ---- hide a clock: ticking the box saves at once (it is not part of the clock's unsaved edits); the filter chooses what the list shows
    public string[] ClockFilterChoices { get; } = { "Not hidden", "All" };
    [ObservableProperty] private string _clockFilter = "Not hidden";
    private List<Clock> _allClocks = new();
    private HashSet<string> _usedClockIds = new();

    partial void OnClockFilterChanged(string value) => ApplyClockFilter();

    private void ApplyClockFilter()
    {
        var selId = Selected?.Id;
        var show = ClockFilter == "All" ? _allClocks : _allClocks.Where(c => !c.IsHidden || c.Id == selId).ToList();   // the clock being edited never drops out of the list under you
        Clocks.Clear();
        foreach (var c in show) Clocks.Add(new ClockItem(c, !_usedClockIds.Contains(c.Id)) { IsSelected = c.Id == selId });
    }

    /// <summary>Right-click → Hide / Unhide.</summary>
    public async Task SetClockHiddenAsync(ClockItem item, bool hidden)
    {
        var id = item.Clock.Id;
        try { await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, id, new ClockService.ClockUpdate { IsHidden = hidden })); await LoadAsync(keepSelection: true); }
        catch (Exception e) { Error = e.Message; }
    }
    partial void OnShowNewChanged(bool value) => OnPropertyChanged(nameof(ShowPlaceholder));
    partial void OnTabChanged(int value) { OnPropertyChanged(nameof(TabPositions)); OnPropertyChanged(nameof(TabCategories)); OnPropertyChanged(nameof(TabRules)); }
    partial void OnPositionsDirtyChanged(bool value) => OnPropertyChanged(nameof(IsDirty));
    partial void OnRulesDirtyChanged(bool value) => OnPropertyChanged(nameof(IsDirty));
    partial void OnSavingChanged(bool value) => OnPropertyChanged(nameof(SaveLabel));
    partial void OnIncludeBreaksChanged(bool value) => Recompute();
    partial void OnRuleCategoryChanged(RuleCategoryChoice? value)
    {
        OnPropertyChanged(nameof(HasRuleCategory));
        if (_applying) return;
        LoadRuleEditor();
    }

    public Category? CategoryById(string id) => _categories.FirstOrDefault(c => c.Id == id);

    public override Task OnActivatedAsync() => RunAsync(async () =>
    {
        await LoadAsync(keepSelection: true);
        var req = _openRequest; _openRequest = null;   // only the first time: coming back later keeps whatever the user chose
        if (req is not null && Clocks.FirstOrDefault(c => c.Clock.Id == req.ClockId) is { } item)
        {
            await SelectClock(item);
            if (req.PositionId is not null && Positions.FirstOrDefault(p => p.Id == req.PositionId) is { } pos) { Tab = 0; PositionTargeted?.Invoke(pos); }
        }
    });

    /// <summary>Fetch off the UI thread, then apply on it. Callers await this, so the lists are
    /// up to date on the next line (a posted OnUi update would not be).</summary>
    private async Task LoadAsync(bool keepSelection)
    {
        var t = _main.Tenant;
        var used = await Task.Run(() => _main.State.Clocks.ListGrids(t).SelectMany(g => g.Slots).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToHashSet());
        var (clocks, cats, stats, breaks, faai) = await Task.Run(() => (
            _main.State.Clocks.ListClocks(t), _main.State.Library.ListCategories(t), _main.State.Library.CategoryStats(t),
            _main.State.Library.ListEvents(t, "spot_break", activeOnly: true), _main.State.Library.ListEvents(t, "faai", activeOnly: true)));
        {
            _categories = cats; _stats = stats;
            try { var fc = _main.State.Faai.GetConfig(t.StationId); FaaiConfigured = fc.Url.Length > 0 && fc.HasKey; } catch { FaaiConfigured = false; }
            foreach (var e in breaks) _eventCache[e.EventId] = e;
            foreach (var e in faai) _eventCache[e.EventId] = e;
            FaaiChoices.Clear(); FaaiChoices.Add(new EventChoice(PositionVm.RefreshChoiceId, "⟳  Refresh breaknotes from FAAI")); FaaiChoices.Add(new EventChoice("", "— select breaknote —"));
            foreach (var e in faai.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase)) FaaiChoices.Add(new EventChoice(e.EventId, e.Title));
            MusicChoices.Clear(); MusicChoices.Add(new CategoryChoice(null, "— none —"));
            foreach (var c in cats.Where(c => c.IsMusic && !c.IsUncategorized)) MusicChoices.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"));
            NonMusicChoices.Clear(); NonMusicChoices.Add(new CategoryChoice(null, "— none —"));
            foreach (var c in cats.Where(c => !c.IsMusic)) NonMusicChoices.Add(new CategoryChoice(c.Id, $"{c.ShortCode} — {c.Name}"));
            SpotBreakChoices.Clear(); SpotBreakChoices.Add(new EventChoice("", "— select —"));
            foreach (var e in breaks) SpotBreakChoices.Add(new EventChoice(e.EventId, e.Title));
            foreach (var p in Positions) p.SyncChoices();   // rows already on screen see the new categories/events
            var selId = Selected?.Id;
            _allClocks = clocks.ToList();
            _usedClockIds = used;
            ApplyClockFilter();
            if (keepSelection && selId is not null)
            {
                var fresh = clocks.FirstOrDefault(c => c.Id == selId);
                if (fresh is null) Selected = null;
                else if (!IsDirty) Apply(fresh);
                else Selected = fresh;
            }
        }
    }

    private void Apply(Clock c)
    {
        _applying = true;
        Selected = c; ClockName = c.Name; SaveError = null;
        Positions.Clear();
        foreach (var p in c.Positions.OrderBy(p => p.OrderIndex)) Positions.Add(new PositionVm(this, p));
        foreach (var p in Positions) ResolveEvent(p);
        PositionsDirty = false;
        // allowed categories
        var allowed = c.AllowedCategoryIds is { Count: > 0 } ? c.AllowedCategoryIds.ToHashSet() : null;
        AllowedAll = allowed is null;
        AllowedMusic.Clear(); AllowedNonMusic.Clear();
        foreach (var cat in _categories.Where(x => x.IsMusic && !x.IsUncategorized)) AllowedMusic.Add(Hook(new CatCheck(cat, allowed is null || allowed.Contains(cat.Id))));
        foreach (var cat in _categories.Where(x => !x.IsMusic)) AllowedNonMusic.Add(Hook(new CatCheck(cat, allowed is null || allowed.Contains(cat.Id))));
        // rules
        _poolCache.Clear();
        _pendingRules.Clear();
        if (c.CategoryRules is JsonObject cr)
            foreach (var (k, v) in cr) if (v is JsonArray arr && arr.Count > 0) _pendingRules[k] = Rule.ListFromJson(arr);
        RulesDirty = false;
        RefreshRuleCategories(selectFirst: true);
        foreach (var it in Clocks) it.IsSelected = it.Clock.Id == c.Id;
        _applying = false;
        LoadRuleEditor();
        Recompute();
    }

    private CatCheck Hook(CatCheck cc) { cc.PropertyChanged += (_, _) => { if (!_applying) { AllowedAll = false; RebuildChips(); } }; return cc; }

    private void RefreshRuleCategories(bool selectFirst)
    {
        var used = Positions.Where(p => p.IsCategoryType && p.CategoryId is not null).Select(p => p.CategoryId!).Distinct().ToList();
        var keep = RuleCategory?.Category.Id;
        RuleCategories.Clear();
        foreach (var id in used) { var cat = CategoryById(id); if (cat is not null) RuleCategories.Add(new RuleCategoryChoice(cat, _pendingRules.ContainsKey(id) && _pendingRules[id].Count > 0)); }
        var pick = RuleCategories.FirstOrDefault(r => r.Category.Id == keep) ?? (selectFirst ? RuleCategories.FirstOrDefault() : null);
        var was = _applying; _applying = true; RuleCategory = pick; _applying = was;
    }

    private readonly Dictionary<string, (int Songs, int Artists)> _poolCache = new();

    /// <summary>How often this clock's rotation brings a title or an artist round, against what the rule asks for.</summary>
    private RuleEstimate? RuleEstimateFor(RuleCard card)
    {
        if (RuleCategory?.Category is not { } cat || card.Type is not ("title_sep" or "artist_sep")) return null;
        if (!_poolCache.TryGetValue(cat.Id, out var pool)) { try { _poolCache[cat.Id] = pool = _main.State.PlayMap.Pool(_main.Tenant, cat.Id); } catch { return null; } }
        var perHour = Positions.Count(p => p.Type == "music" && p.CategoryId == cat.Id);   // if this clock ran every hour
        return RuleEstimate.For(card, $"With this clock every hour ({cat.ShortCode})", card.Type == "title_sep" ? pool.Songs : pool.Artists, perHour);
    }

    private void LoadRuleEditor()
    {
        var id = RuleCategory?.Category.Id;
        RuleEditor.Load(id is not null && _pendingRules.TryGetValue(id, out var list) ? list.Select(r => r.Clone()) : Array.Empty<Rule>());
        OnPropertyChanged(nameof(ShowNoRulesHint));
    }

    public void ResolveEvent(PositionVm p)
    {
        var id = p.EventId.Trim();
        if (id.Length == 0) { p.ResolvedEvent = null; p.EventLookedUp = false; return; }
        if (_eventCache.TryGetValue(id, out var cached)) { p.ResolvedEvent = cached; p.EventLookedUp = true; return; }
        _ = Task.Run(() =>
        {
            Event? ev = null;
            try { ev = _main.State.Library.LookupEvent(_main.Tenant, id); } catch { }
            OnUi(() => { _eventCache[id] = ev; if (p.EventId.Trim() == id) { p.ResolvedEvent = ev; p.EventLookedUp = true; Recompute(); } });
        });
    }

    public void PositionsChanged()
    {
        if (_applying) return;
        PositionsDirty = true;
        RefreshRuleCategories(selectFirst: false);
        Recompute();
        RuleEditor.RefreshEstimates();   // the plays an hour of the category changed
    }

    // ── Duration model and dial ───────────────────────────────────────────────

    /// <summary>Estimated length of a position: the event's length for breaks, else the average
    /// length of the songs in the category. A category with no songs has no length (0): the row
    /// shows "—" and the position gets no slice on the dial. No guessing from other categories.</summary>
    private double PosAvgMs(PositionVm p)
    {
        if (p.Type is "note" or "timesync") return 0;
        if (p.IsSpotBreak || p.IsBreak) return BreakMs(p);
        if (p.ResolvedEvent is { DurationMs: > 0 } ev && (ev.EventType == "spot_break" || p.Type == "faai" || p.IsBreak)) return ev.DurationMs;   // a FAAI breaknote runs as long as FAAI says
        if (p.CategoryId is not null && _stats.TryGetValue(p.CategoryId, out var avg) && avg > 0) return avg;
        return 0;
    }

    private static string FmtMs(double ms) { var s = (int)Math.Round(ms / 1000); return $"{s / 60}:{s % 60:00}"; }

    /// <summary>A break's length: the position's own value, else the event's, else 3:00.</summary>
    private static double BreakMs(PositionVm p) => p.BreakDurationMs > 0 ? p.BreakDurationMs : p.ResolvedEvent is { DurationMs: > 0 } ev ? ev.DurationMs : 180000.0;

    private void Recompute()
    {
        for (int i = 0; i < Positions.Count; i++) Positions[i].Index = i;
        double total = 0;
        foreach (var p in Positions)
        {
            if (p.Type == "note") continue;
            if (p.IsSpotBreak && !IncludeBreaks) continue;
            total += PosAvgMs(p);
        }
        TotalText = FmtMs(total);
        // each line's own approximate length: these are what the estimated total adds up
        foreach (var p in Positions)
            p.Length = p.Type is "note" or "timesync" ? "" : PosAvgMs(p) is var lm && lm > 0 ? (p.IsSpotBreak && !IncludeBreaks ? $"({FmtMs(lm)})" : FmtMs(lm)) : "—";   // a break left out of the total is shown in brackets
        bool cutsLines = false;
        double real = 0;   // the real running time: each line starts when the one before it ends (an anchored break starts at its own time). The dial below is squeezed to fit the hour; these numbers are not.
        var slices = new List<DialSlice>();
        var queue = new List<(PositionVm p, double ms)>();
        double windowStart = 0;
        const double Hour = 3_600_000;
        void PlaceWindow(double end)
        {
            var avail = Math.Max(0, end - windowStart);
            var sum = queue.Sum(q => q.ms);
            var scale = sum > avail && sum > 0 ? avail / sum : 1;
            var cur = windowStart;
            foreach (var (p, ms) in queue)
            {
                var d = ms * scale;
                slices.Add(new DialSlice(cur, d, SliceColor(p), SliceLabel(p), false));
                cur += d;
            }
            if (end - cur > 500) slices.Add(new DialSlice(cur, end - cur, "", "", true));
            queue.Clear();
        }
        foreach (var p in Positions)
        {
            if (p.Type == "note") { p.Running = "—"; continue; }
            if (p.IsTimesync)
            {
                // a marker, not a duration: everything queued so far is placed, the sync sits at its end
                var at = windowStart + queue.Sum(q => q.ms);
                PlaceWindow(Math.Min(Hour, at));
                windowStart = Math.Min(Hour, at);
                slices.Add(new DialSlice(windowStart, 1500, "#ffffff", "", false));
                p.Running = FmtMs(real);
                continue;
            }
            if (p.IsSpotBreak)
            {
                var dur = BreakMs(p);
                if (p.EffectiveStartSeconds is int s)
                {
                    var anchor = s * 1000.0;
                    PlaceWindow(anchor);
                    slices.Add(new DialSlice(anchor, dur, Converters.Ink.Warn, "SB", false));
                    if (real > anchor + 1000) cutsLines = true;   // the lines before it run past its start time
                    p.Running = FmtMs(anchor);   // the break starts at its own start time; the line after it starts when the break ends
                    real = anchor + dur;
                    windowStart = anchor + dur;
                    continue;
                }
                p.Running = FmtMs(real); real += dur;
                queue.Add((p, dur));
                continue;
            }
            var ms = PosAvgMs(p);
            if (ms > 0) { p.Running = FmtMs(real); real += ms; queue.Add((p, ms)); } else p.Running = "—";
        }
        PlaceWindow(Hour);
        var over = real - Hour;
        TotalNote = over > 1000
            ? $"The lines run to {FmtMs(real)}, {FmtMs(over)} past the hour. Start times are the real running times (each line starts when the one before it ends); only the dial is squeezed to fit the hour." + (cutsLines ? " Some lines also run past the start of the break after them and would be cut." : "")
            : cutsLines ? "Some lines run past the start of the break that follows them and would be cut." : "";
        Slices = slices;
        OnPropertyChanged(nameof(HasPositions));
    }

    private static string SliceColor(PositionVm p) => p.Type switch
    {
        "music" => p.Category?.Color ?? "#5b9bd5", "spot_break" => Converters.Ink.Warn, "liner" => Converters.Ink.Muted, "jingle" => "#d35400", "sweeper" => "#16a085", "faai" => "#2c7be5", "news" => "#8A2D1E", "promo" => "#8e44ad", "timesync" => "#ffffff", _ => "#aaaaaa",
    };

    private static string SliceLabel(PositionVm p) => p.Type switch
    {
        "music" => p.Category?.ShortCode ?? "MUS", "spot_break" => "SB", "liner" => "LIN", "jingle" => "JNG", "sweeper" => "SWP", "faai" => "FAAI", "news" => "NWS", "promo" => "PRO", "timesync" => "SYNC", _ => p.Type.Length >= 3 ? p.Type[..3].ToUpperInvariant() : p.Type.ToUpperInvariant(),
    };

    private void RebuildChips()
    {
        Chips.Clear();
        var allowed = AllowedAll ? null : AllowedMusic.Concat(AllowedNonMusic).Where(c => c.IsChecked).Select(c => c.Category.Id).ToHashSet();
        foreach (var c in _categories.Where(c => c.IsMusic && !c.IsUncategorized).Concat(_categories.Where(c => !c.IsMusic)))
            if (allowed is null || allowed.Contains(c.Id)) Chips.Add(c);
    }

    partial void OnAllowedAllChanged(bool value) => RebuildChips();

    // ── Selection, new, rename, delete ────────────────────────────────────────

    public override bool HoldsWork => IsDirty;
    public override bool CanDeactivate()
    {
        if (!IsDirty) return true;
        Error = "This clock has unsaved changes. Save them, or click Discard to leave them.";
        return false;
    }

    [RelayCommand]
    private void Discard() { if (Selected is not null) Apply(Selected); Error = null; }

    private async Task<bool> ConfirmDiscard() => !IsDirty || await Dialogs.ConfirmAsync("This clock has unsaved changes. Discard them?", "Unsaved changes", "Discard");

    [RelayCommand]
    private async Task SelectClock(ClockItem item)
    {
        if (item.Clock.Id == Selected?.Id) return;
        if (!await ConfirmDiscard()) return;
        Error = null; ShowNew = false; Tab = 0;
        Apply(item.Clock);
    }

    [RelayCommand]
    private async Task NewClock()
    {
        if (!await ConfirmDiscard()) return;
        Selected = null; NewName = ""; NewDescription = ""; ShowNew = true; Error = null;
    }

    [RelayCommand] private void CancelNew() => ShowNew = false;

    [RelayCommand]
    private async Task CreateClock()
    {
        try
        {
            var clock = await Task.Run(() => _main.State.Clocks.CreateClock(_main.Tenant, NewName.Trim(), NewDescription));
            ShowNew = false;
            await LoadAsync(keepSelection: false);
            var created = Clocks.FirstOrDefault(c => c.Clock.Id == clock.Id)?.Clock ?? clock;
            Apply(created);
        }
        catch (Exception e) { await Dialogs.AlertAsync("Could not create clock: " + e.Message); }
    }

    [RelayCommand]
    private async Task Rename()
    {
        if (Selected is null || ClockName.Trim() == Selected.Name) return;
        try
        {
            var id = Selected.Id; var name = ClockName.Trim();
            await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, id, new ClockService.ClockUpdate { Name = name }));
            Selected.Name = name;
            await LoadAsync(keepSelection: true);
        }
        catch (Exception e) { await Dialogs.AlertAsync("Could not rename clock: " + e.Message); }
    }

    [RelayCommand]
    private async Task DeleteClock()
    {
        if (Selected is null) return;
        if (!await Dialogs.ConfirmAsync("Delete this clock?", "Delete clock", "Delete")) return;
        try
        {
            var id = Selected.Id;
            await Task.Run(() => _main.State.Clocks.DeleteClock(_main.Tenant, id));
            Selected = null; Positions.Clear(); PositionsDirty = false; RulesDirty = false;
            await LoadAsync(keepSelection: false);
        }
        catch (Exception e) { await Dialogs.AlertAsync("Delete failed: " + e.Message); }
    }

    // ── Right-click on a clock in the list: Rename, Copy, Delete ──

    public async Task RenameClockItemAsync(ClockItem item)
    {
        var name = await Dialogs.PromptAsync("New name for the clock:", "Rename clock", item.Name);
        if (name is null || name.Trim().Length == 0 || name.Trim() == item.Name) return;
        try
        {
            var id = item.Clock.Id; var newName = name.Trim();
            await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, id, new ClockService.ClockUpdate { Name = newName }));
            if (Selected?.Id == id) { var typed = ClockName != Selected.Name; Selected.Name = newName; if (!typed) ClockName = newName; }   // a name being typed in the box is not overwritten
            await LoadAsync(keepSelection: true);
        }
        catch (Exception e) { await Dialogs.AlertAsync("Could not rename clock: " + e.Message); }
    }

    public async Task CopyClockItemAsync(ClockItem item)
    {
        var name = await Dialogs.PromptAsync("Name for the copy:", "Copy clock", "Copy of " + item.Name);
        if (name is null || name.Trim().Length == 0) return;
        try
        {
            var id = item.Clock.Id; var newName = name.Trim();
            var copy = await Task.Run(() => _main.State.Clocks.CopyClock(_main.Tenant, id, newName));
            await LoadAsync(keepSelection: true);
            var created = Clocks.FirstOrDefault(c => c.Clock.Id == copy.Id);
            if (created is not null) await SelectClock(created);   // asks first when the clock now open has unsaved changes
        }
        catch (Exception e) { await Dialogs.AlertAsync("Could not copy clock: " + e.Message); }
    }

    public async Task DeleteClockItemAsync(ClockItem item)
    {
        if (!await Dialogs.ConfirmAsync($"Delete the clock \"{item.Name}\"?", "Delete clock", "Delete")) return;
        try
        {
            var id = item.Clock.Id;
            await Task.Run(() => _main.State.Clocks.DeleteClock(_main.Tenant, id));
            if (Selected?.Id == id) { Selected = null; Positions.Clear(); PositionsDirty = false; RulesDirty = false; }
            await LoadAsync(keepSelection: Selected is not null);
        }
        catch (Exception e) { await Dialogs.AlertAsync("Delete failed: " + e.Message); }
    }

    [RelayCommand] private void ShowTab(string tab) => Tab = int.Parse(tab);

    // ── Positions ─────────────────────────────────────────────────────────────

    [RelayCommand]
    private void AddPosition(string type) { Positions.Add(new PositionVm(this, type, null)); PositionsChanged(); }

    [RelayCommand]
    private void AddChip(Category c)
    {
        var type = c.IsMusic ? "music" : (c.NonMusicType.Length > 0 ? c.NonMusicType : "liner");
        if (!PositionVm.Types.Contains(type)) type = "liner";
        Positions.Add(new PositionVm(this, type, c.Id)); PositionsChanged();
    }

    [RelayCommand] private void RemovePosition(PositionVm p) { Positions.Remove(p); PositionsChanged(); }

    private static ClockPosition? _clip;   // shared by every clock, so a line can be copied into another clock
    public bool CanPaste => _clip is not null && Selected is not null;

    /// <summary>Ctrl+C: remember this line (type, category, alternates, event, start, break length, note).</summary>
    public void CopyPosition(PositionVm p) { var d = p.ToPosition(0); d.Id = ""; d.AlternateCategoryIds = d.AlternateCategoryIds.ToList(); _clip = d; OnPropertyChanged(nameof(CanPaste)); }

    /// <summary>Ctrl+V: a new line like the copied one takes the place of the given line and pushes it down (at the end when there is none).</summary>
    public PositionVm? PastePosition(PositionVm? at)
    {
        if (_clip is not { } c || Selected is null) return null;
        var data = new ClockPosition
        {
            // a category that does not exist here (a clock copied from another group) is left out instead of saved dangling
            Id = "", PositionType = c.PositionType, CategoryId = c.CategoryId is { } cid && CategoryById(cid) is not null ? cid : null,
            AlternateCategoryIds = c.AlternateCategoryIds.Where(a => CategoryById(a) is not null).ToList(), EventId = c.EventId,
            OffsetSeconds = c.OffsetSeconds, IsBreak = c.IsBreak, BreakDurationMs = c.BreakDurationMs, Notes = c.Notes, HardSync = c.HardSync,
        };
        var copy = new PositionVm(this, data);
        var i = at is null ? -1 : Positions.IndexOf(at);
        if (i >= 0) Positions.Insert(i, copy); else Positions.Add(copy);
        ResolveEvent(copy); PositionsChanged();
        return copy;
    }

    /// <summary>Right-click → Duplicate: an exact copy of the line goes right below it.</summary>
    [RelayCommand]
    private void DuplicatePosition(PositionVm p)
    {
        var i = Positions.IndexOf(p); if (i < 0) return;
        var data = p.ToPosition(i); data.Id = "";   // a new line, not another claim on the same stored row
        var copy = new PositionVm(this, data);
        Positions.Insert(i + 1, copy); ResolveEvent(copy); PositionsChanged();
    }

    /// <summary>Right-click → Insert new line: an empty music line takes this line's place and pushes it (and everything below) down.</summary>
    [RelayCommand]
    private void InsertPositionAbove(PositionVm p)
    {
        var i = Positions.IndexOf(p); if (i < 0) return;
        Positions.Insert(i, new PositionVm(this, "music", null)); PositionsChanged();
    }
    /// <summary>Drag and drop: the position takes the target's place.</summary>
    public void MovePositionTo(PositionVm from, PositionVm to)
    {
        var i = Positions.IndexOf(from); var j = Positions.IndexOf(to);
        if (i < 0 || j < 0 || i == j) return;
        Positions.Move(i, j); PositionsChanged();
    }

    [RelayCommand] private void MovePositionUp(PositionVm p) { var i = Positions.IndexOf(p); if (i > 0) { Positions.Move(i, i - 1); PositionsChanged(); } }
    [RelayCommand] private void MovePositionDown(PositionVm p) { var i = Positions.IndexOf(p); if (i >= 0 && i < Positions.Count - 1) { Positions.Move(i, i + 1); PositionsChanged(); } }

    /// <summary>Pull the station's breaknotes from FAAI and refresh the FAAI dropdowns.</summary>
    [RelayCommand]
    private async Task RefreshFaai()
    {
        var tenant = _main.Tenant;
        try
        {
            if (tenant.StationId is not { } sid || !await Task.Run(() => _main.State.Faai.GetConfig(sid).Url.Length > 0)) { SaveError = "FAAI is not set up for this station yet (Events page, FAAI panel)."; return; }
            await Task.Run(() => _main.State.Faai.SyncAsync(tenant));
            SaveError = null;
        }
        catch (Exception e) { SaveError = "FAAI: " + e.Message; }
        _eventCache.Clear();
        await LoadAsync(keepSelection: true);
    }

    [RelayCommand]
    private async Task BrowseEvent(PositionVm p)
    {
        var owner = MainWindow; if (owner is null) return;
        if (p.Type == "faai")
        {
            // bring the list of breaknotes up to date from FAAI before choosing (when FAAI is set up for this station)
            var tenant = _main.Tenant;
            try { if (tenant.StationId is { } sid && await Task.Run(() => _main.State.Faai.GetConfig(sid).Url.Length > 0)) await Task.Run(() => _main.State.Faai.SyncAsync(tenant)); }
            catch (Exception e) { SaveError = "FAAI: " + e.Message + " Showing the breaknotes pulled earlier."; }
        }
        var events = await Task.Run(() => _main.State.Library.ListEvents(_main.Tenant, activeOnly: true));
        var win = new EventPickerWindow(events, p.Type == "music" ? "" : p.Type);
        var ev = await win.ShowDialog<Event?>(owner);
        if (ev is not null) { _eventCache[ev.EventId] = ev; p.EventId = ev.EventId; }
    }

    [RelayCommand]
    private async Task SavePositions()
    {
        if (Selected is null) return;
        Saving = true; SaveError = null;
        var id = Selected.Id;
        var list = Positions.Select((p, i) => p.ToPosition(i)).ToList();
        try
        {
            await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, id, new ClockService.ClockUpdate { Positions = list }));
            PositionsDirty = false;
            await LoadAsync(keepSelection: true);
            if (Selected is not null && !RulesDirty) Apply(Selected);
            else if (Selected is not null) { _applying = true; Positions.Clear(); foreach (var p in Selected.Positions.OrderBy(p => p.OrderIndex)) Positions.Add(new PositionVm(this, p)); foreach (var p in Positions) ResolveEvent(p); _applying = false; Recompute(); }
        }
        catch (Exception e) { SaveError = e.Message.Length > 0 ? e.Message : "Save failed."; }
        finally { Saving = false; }
    }

    // ── Allowed categories ────────────────────────────────────────────────────

    [RelayCommand] private void AllowAll() { _applying = true; foreach (var c in AllowedMusic.Concat(AllowedNonMusic)) c.IsChecked = true; _applying = false; AllowedAll = true; }
    [RelayCommand] private void AllowNone() { _applying = true; foreach (var c in AllowedMusic.Concat(AllowedNonMusic)) c.IsChecked = false; _applying = false; AllowedAll = false; RebuildChips(); }

    [RelayCommand]
    private async Task SaveAllowed()
    {
        if (Selected is null) return;
        var ids = AllowedAll ? new List<string>() : AllowedMusic.Concat(AllowedNonMusic).Where(c => c.IsChecked).Select(c => c.Category.Id).ToList();
        try
        {
            var id = Selected.Id;
            await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, id, new ClockService.ClockUpdate { AllowedCategoryIds = ids }));
            Selected.AllowedCategoryIds = ids;
            AllowedSaved = true; _ = Task.Delay(2000).ContinueWith(_ => OnUi(() => AllowedSaved = false));
        }
        catch (Exception e) { await Dialogs.AlertAsync("Save failed: " + e.Message); }
    }

    // ── Rules override ────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task SaveRules()
    {
        if (Selected is null) return;
        Saving = true; SaveError = null;
        var obj = new JsonObject();
        foreach (var (k, v) in _pendingRules)
        {
            if (v.Count == 0) continue;
            for (int i = 0; i < v.Count; i++) v[i].Priority = i + 1;
            obj[k] = new JsonArray(v.Select(r => (JsonNode)r.ToJson()).ToArray());
        }
        try
        {
            var id = Selected.Id;
            await Task.Run(() => _main.State.Clocks.UpdateClock(_main.Tenant, id, new ClockService.ClockUpdate { CategoryRules = obj }));
            RulesDirty = false;
            await LoadAsync(keepSelection: true);
            if (Selected is not null && !PositionsDirty) Apply(Selected);
        }
        catch (Exception e) { SaveError = e.Message.Length > 0 ? e.Message : "Save failed."; }
        finally { Saving = false; }
    }
}
