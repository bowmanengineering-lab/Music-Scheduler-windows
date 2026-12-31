using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Controls;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.App.ViewModels;

public sealed partial class GridTab : ObservableObject
{
    public WeekGrid Grid { get; }
    [ObservableProperty] private bool _isActive;
    public GridTab(WeekGrid g) => Grid = g;
    /// <summary>A heading line of the Grid dropdown ("Holiday grids"): not a grid, never selected.</summary>
    public static GridTab Heading(string text) => new(new WeekGrid { Name = text }) { IsHeading = true };
    public bool IsHeading { get; private init; }
    public string Label => IsHeading ? Grid.Name : Grid.Name + (Grid.IsDefault ? " (default)" : "") + (Grid.IsHoliday ? "  ·  Holiday" : "");
    public string Name => Grid.Name;
    public bool IsDefault => Grid.IsDefault;
    public bool IsHoliday => Grid.IsHoliday;
}

public sealed partial class BrushChoice : ObservableObject
{
    public ClockSwatch? Clock { get; }
    [ObservableProperty] private bool _isSelected;
    /// <summary>The Select tool: clicking or dragging selects hours (nothing is painted); Delete then clears the selected hours.</summary>
    public bool IsSelectTool { get; }
    /// <summary>The first item of the Tool / clock dropdown: not a tool, it opens the New Clock dialog.</summary>
    public bool IsAddClock { get; }
    public BrushChoice(ClockSwatch? c, bool selectTool = false, bool addClock = false) { Clock = c; IsSelectTool = selectTool; IsAddClock = addClock; }
    public string Name => IsAddClock ? "Add Clock…" : IsSelectTool ? "Select" : Clock?.Name ?? "Erase";
    public string Color => IsAddClock ? "#27ae60" : IsSelectTool ? "#2c7be5" : Clock?.Color ?? "#3a3f4a";
    public bool IsErase => Clock is null && !IsSelectTool && !IsAddClock;
}

/// <summary>One line of the Dates lists: a grid assigned to a date range.</summary>
public sealed class AssignmentRow
{
    public GridAssignment Assignment { get; }
    public string GridName { get; }
    public string Warning { get; }
    public AssignmentRow(GridAssignment a, string gridName, string warning) { Assignment = a; GridName = gridName; Warning = warning; }
    public string Dates => GridAssignments.Label(Assignment);
    public string Start => Assignment.StartDate.ToString("yyyy-MM-dd");
    public string End => Assignment.EndDate.ToString("yyyy-MM-dd");
    public string Every => Assignment.RepeatYearly ? "every year" : "";
    public string Note => Assignment.Note;
    public bool HasWarning => Warning.Length > 0;
    /// <summary>A one-time range that is over: kept as history (an imported one says so).</summary>
    public string Tag => (Assignment.Origin == GridAssignment.NaturalMusicOrigin ? "imported" : "") + (!Assignment.RepeatYearly && Assignment.EndDate < DateOnly.FromDateTime(DateTime.Today) ? (Assignment.Origin == GridAssignment.NaturalMusicOrigin ? ", " : "") + "over" : "");
}

public sealed partial class WeekGridViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public static readonly string[] Palette = { "#4f8ef7", "#e05c5c", "#3dbf7d", "#e0a43c", "#9b59b6", "#1abc9c", "#e67e22", "#e74c3c", "#2980b9", "#8e44ad", "#27ae60", "#f39c12", "#16a085", "#c0392b", "#7f8c8d" };

    public ObservableCollection<GridTab> Grids { get; } = new();
    /// <summary>The Tool / clock dropdown: Add Clock…, Select, Erase, then the clocks by name.</summary>
    public ObservableCollection<BrushChoice> Brushes { get; } = new();
    /// <summary>The same choices without Add Clock…: the swatch palette.</summary>
    public ObservableCollection<BrushChoice> Swatches { get; } = new();
    /// <summary>The Grid dropdown: default first, regular grids, then a "Holiday grids" heading and the holiday ones.</summary>
    public ObservableCollection<GridTab> GridItems { get; } = new();
    [ObservableProperty] private GridTab? _selectedGridTab;
    private bool _syncingTab;
    private string? _pendingBrushClockId;
    public List<ClockSwatch> Clocks { get; private set; } = new();

    [ObservableProperty] private WeekGrid? _active;
    /// <summary>The Tool / clock dropdown's choice: always the same one as the selected swatch (Select, Erase or a clock).</summary>
    [ObservableProperty] private BrushChoice? _selectedBrush;
    [ObservableProperty] private List<string?> _slots = Enumerable.Repeat<string?>(null, 168).ToList();
    [ObservableProperty] private bool _dirty;
    [ObservableProperty] private string? _brushClockId;
    [ObservableProperty] private bool _showForm;
    [ObservableProperty] private bool _formIsNew;
    [ObservableProperty] private string _formName = "";
    [ObservableProperty] private string _formDescription = "";
    [ObservableProperty] private bool _formHoliday;
    [ObservableProperty] private bool _formDefault;
    [ObservableProperty] private string? _formError;
    [ObservableProperty] private int _slotsVersion;

    // ── dates: grids assigned to days (each row is saved at once, apart from the grid's own Save) ──
    public ObservableCollection<AssignmentRow> Assignments { get; } = new();
    public ObservableCollection<AssignmentRow> AllAssignments { get; } = new();
    [ObservableProperty] private DateTime? _newStart;
    [ObservableProperty] private DateTime? _newEnd;
    [ObservableProperty] private bool _newYearly;
    [ObservableProperty] private string _newNote = "";
    /// <summary>"Copied X to N hours (Discard undoes)": shown under the hint after a clock was dragged over other hours.</summary>
    [ObservableProperty] private string _copyNotice = "";
    [ObservableProperty] private string? _assignError;
    [ObservableProperty] private string? _assignOk;
    [ObservableProperty] private DateTime? _checkDate = DateTime.Today;
    [ObservableProperty] private string _checkResult = "";
    public bool HasAssignments => Assignments.Count > 0;
    public bool HasAllAssignments => AllAssignments.Count > 0;
    partial void OnCheckDateChanged(DateTime? value) => RunCheck();

    public bool HasGrids => Grids.Count > 0;
    public bool HasActive => Active is not null;
    public string ActiveName => Active?.Name ?? "";
    public bool ActiveIsDefault => Active?.IsDefault ?? false;
    public bool ActiveIsHoliday => Active?.IsHoliday ?? false;
    public bool ActiveNotDefault => Active is not null && !Active.IsDefault;
    public string FormTitle => FormIsNew ? "New Grid" : "Edit Grid";
    public string FormSaveLabel => FormIsNew ? "Create" : "Save";
    public event Action? SlotsReplaced;

    public WeekGridViewModel(MainViewModel main) => _main = main;

    partial void OnActiveChanged(WeekGrid? value) { AssignError = AssignOk = null; LoadAssignments(); foreach (var p in new[] { nameof(HasActive), nameof(ActiveNotDefault), nameof(ActiveName), nameof(ActiveIsDefault), nameof(ActiveIsHoliday) }) OnPropertyChanged(p); }
    partial void OnSelectedBrushChanged(BrushChoice? value)
    {
        if (value is null) return;
        if (value.IsAddClock)
        {
            // not a tool: the dropdown goes back to what was selected, and the New Clock dialog opens
            SelectedBrush = Brushes.FirstOrDefault(b => b.IsSelected);
            _ = AddClockFlow();
            return;
        }
        if (!value.IsSelected) SelectBrush(value);
    }

    partial void OnSelectedGridTabChanged(GridTab? value)
    {
        if (_syncingTab) return;
        if (value is null || value.IsHeading || value.Grid.Id == Active?.Id) { SyncSelectedTab(); return; }
        _ = SwitchGrid(value);
    }

    private void SyncSelectedTab()
    {
        _syncingTab = true;
        try { SelectedGridTab = GridItems.FirstOrDefault(t => !t.IsHeading && t.Grid.Id == Active?.Id); }
        finally { _syncingTab = false; }
    }

    private async Task SwitchGrid(GridTab tab)
    {
        if (!await ConfirmDiscard()) { SyncSelectedTab(); return; }   // cancelled: the dropdown snaps back to the active grid
        Error = null;
        Activate(tab.Grid);
    }

    /// <summary>The New Clock dialog (name, optional copy of an existing clock); the new clock becomes the paint tool.</summary>
    private async Task AddClockFlow()
    {
        var existing = Clocks.Select(c => (c.Id, c.Name)).ToList();
        var r = await Dialogs.NewClockAsync(existing);
        if (r is null) return;
        try
        {
            var t = _main.Tenant;
            var clock = await Task.Run(() => _main.State.Clocks.AddClock(t, r.Value.Name, r.Value.CopyFromId));
            _pendingBrushClockId = clock.Id;
            Load(selectDefault: false);
        }
        catch (Exception e) { await Dialogs.AlertAsync(e.Message, "New clock"); }
    }
    partial void OnFormIsNewChanged(bool value) { OnPropertyChanged(nameof(FormTitle)); OnPropertyChanged(nameof(FormSaveLabel)); }

    public override Task OnActivatedAsync() => RunAsync(() => Load(selectDefault: Active is null));

    private void Load(bool selectDefault)
    {
        var t = _main.Tenant;
        var grids = _main.State.Clocks.ListGrids(t);
        var clocks = _main.State.Clocks.ListClocks(t);
        var hiddenClocks = clocks.Where(c => c.IsHidden).Select(c => c.Id).ToHashSet();   // left out of the palette; cells that already use one still show it
        OnUi(() =>
        {
            Clocks = clocks.Select((c, i) => new ClockSwatch(c.Id, c.Name, Palette[i % Palette.Length])).ToList();
            if (_pendingBrushClockId is not null && Clocks.Any(c => c.Id == _pendingBrushClockId)) { SelectMode = false; BrushClockId = _pendingBrushClockId; }
            _pendingBrushClockId = null;
            Brushes.Clear(); Swatches.Clear();
            var tools = new List<BrushChoice>
            {
                new BrushChoice(null, selectTool: true) { IsSelected = SelectMode },
                new BrushChoice(null) { IsSelected = !SelectMode && BrushClockId is null },
            };
            foreach (var c in WeekGridEdit.OrderClocks(Clocks.Where(x => !hiddenClocks.Contains(x.Id) || x.Id == BrushClockId).ToList(), x => x.Name)) tools.Add(new BrushChoice(c) { IsSelected = !SelectMode && c.Id == BrushClockId });
            if (!SelectMode && BrushClockId is not null && Clocks.All(c => c.Id != BrushClockId)) { BrushClockId = null; SelectMode = true; tools[0].IsSelected = true; }
            Brushes.Add(new BrushChoice(null, addClock: true));
            foreach (var b in tools) { Brushes.Add(b); Swatches.Add(b); }
            SelectedBrush = Brushes.FirstOrDefault(b => b.IsSelected);
            Grids.Clear(); GridItems.Clear();
            foreach (var g in WeekGridEdit.OrderGrids(grids, x => x.Name, x => x.IsDefault, x => x.IsHoliday)) Grids.Add(new GridTab(g) { IsActive = g.Id == Active?.Id });
            bool headed = false;
            foreach (var tab in Grids)
            {
                if (tab.IsHoliday && !headed) { GridItems.Add(GridTab.Heading("— Holiday grids —")); headed = true; }
                GridItems.Add(tab);
            }
            OnPropertyChanged(nameof(HasGrids));
            if (Active is not null)
            {
                var fresh = grids.FirstOrDefault(g => g.Id == Active.Id);
                if (fresh is null) { Active = null; }
                else { Active = fresh; }
            }
            if (selectDefault && Active is null)
            {
                var def = grids.FirstOrDefault(g => g.IsDefault && !g.IsHoliday) ?? (grids.Count == 1 ? grids[0] : null);   // a station with only one grid opens on it
                if (def is not null) Activate(def);
            }
            SlotsReplaced?.Invoke();
            LoadAssignments();
            SyncSelectedTab();
        });
    }

    /// <summary>Reads the station's assignments again: the active grid's own list, the list of all of them (soonest first, with overlap warnings), and the checked date's result.</summary>
    private void LoadAssignments()
    {
        try
        {
            var t = _main.Tenant;
            var all = _main.State.Clocks.ListAssignments(t);
            var warnings = _main.State.Clocks.AssignmentWarnings(t, DateOnly.FromDateTime(DateTime.Today));
            var names = Grids.ToDictionary(g => g.Grid.Id, g => g.Grid.Name);
            AssignmentRow Row(GridAssignment a) => new(a, names.GetValueOrDefault(a.GridId, "?"), warnings.TryGetValue(a.Id, out var w) ? string.Join("; ", w) : "");
            var today = DateOnly.FromDateTime(DateTime.Today);
            Assignments.Clear();
            foreach (var a in all.Where(a => a.GridId == Active?.Id)) Assignments.Add(Row(a));
            AllAssignments.Clear();
            foreach (var a in all.OrderBy(a => GridAssignments.NextOccurrence(a, today) ?? DateOnly.MaxValue).ThenBy(a => a.StartDate)) AllAssignments.Add(Row(a));
            OnPropertyChanged(nameof(HasAssignments)); OnPropertyChanged(nameof(HasAllAssignments));
            RunCheck();
        }
        catch (Exception e) { AssignError = e.Message; }
    }

    private void RunCheck()
    {
        if (CheckDate is not { } d) { CheckResult = ""; return; }
        try
        {
            var day = DateOnly.FromDateTime(d);
            var ch = _main.State.Clocks.GridFor(_main.Tenant, day);
            var shown = day.ToString("ddd MMM d, yyyy");
            CheckResult = ch.Grid is null ? $"{shown}: no grid (the station has no default grid; the first clock is used)."
                : ch.Assignment is not null ? $"{shown}: grid '{ch.Grid.Name}' (assigned {GridAssignments.Label(ch.Assignment)})."
                : ch.FellBackFrom is not null ? $"{shown}: {ch.Note}"
                : $"{shown}: the default grid '{ch.Grid.Name}' (no grid is assigned to this date).";
        }
        catch (Exception e) { CheckResult = e.Message; }
    }

    [RelayCommand]
    private void AddAssignment()
    {
        AssignError = AssignOk = null;
        if (Active is null) return;
        if (NewStart is not { } s) { AssignError = "Pick the first date."; return; }
        var e = NewEnd ?? s;
        try
        {
            _main.State.Clocks.AddAssignment(_main.Tenant, Active.Id, DateOnly.FromDateTime(s), DateOnly.FromDateTime(e), NewYearly, NewNote);
            AssignOk = $"Added: '{Active.Name}' on {GridAssignments.Label(new GridAssignment { StartDate = DateOnly.FromDateTime(s), EndDate = DateOnly.FromDateTime(e), RepeatYearly = NewYearly })}.";
            NewNote = "";
            LoadAssignments();
        }
        catch (Exception ex) { AssignError = ex.Message; }
    }

    [RelayCommand]
    private async Task RemoveAssignment(AssignmentRow row)
    {
        AssignError = AssignOk = null;
        if (!await Dialogs.ConfirmAsync($"Remove '{row.GridName}' from {row.Dates}?\n\nThose days will use the default grid (or another assigned grid) again.", "Remove dates", "Remove")) return;
        try { _main.State.Clocks.RemoveAssignment(_main.Tenant, row.Assignment.Id); AssignOk = "Removed."; LoadAssignments(); }
        catch (Exception ex) { AssignError = ex.Message; }
    }

    private void Activate(WeekGrid g)
    {
        Active = g; CopyNotice = "";
        Slots = g.Slots.Count == 168 ? g.Slots.ToList() : Enumerable.Repeat<string?>(null, 168).ToList();
        Dirty = false;
        foreach (var tab in Grids) tab.IsActive = tab.Grid.Id == g.Id;
        SyncSelectedTab();
        SlotsReplaced?.Invoke();
    }

    private async Task<bool> ConfirmDiscard()
    {
        if (!Dirty) return true;
        return await Dialogs.ConfirmAsync("You have unsaved changes. Discard?", "Unsaved changes", "Discard");
    }

    public override bool HoldsWork => Dirty;
    public override bool CanDeactivate()
    {
        if (!Dirty) return true;
        Error = "You have unsaved grid changes. Save them, or click Discard to leave them.";
        return false;
    }

    [RelayCommand]
    private void Discard()
    {
        if (Active is not null) Activate(Active);
        Error = null; CopyNotice = "";
    }

    [RelayCommand]
    private async Task SelectGrid(GridTab tab)
    {
        if (tab.Grid.Id == Active?.Id) return;
        if (!await ConfirmDiscard()) return;
        Error = null;
        Activate(tab.Grid);
    }

    [RelayCommand]
    private void SelectBrush(BrushChoice b)
    {
        if (b.IsAddClock) return;
        foreach (var x in Brushes) x.IsSelected = ReferenceEquals(x, b);
        SelectMode = b.IsSelectTool;
        BrushClockId = b.Clock?.Id;
        SelectedBrush = b;   // the dropdown follows a click on a swatch
    }

    /// <summary>True while the Select tool is active: clicks select hours and paint nothing (the default, so a stray click never changes the grid).</summary>
    [ObservableProperty] private bool _selectMode = true;

    /// <summary>Clear the clock from the selected hours only (the Delete key); other hours and the grid itself are untouched.</summary>
    public void EraseRange(int d0, int d1, int h0, int h1)
    {
        if (Active is null) return;
        for (int d = d0; d <= d1; d++) for (int h = h0; h <= h1; h++) Slots[d * 24 + h] = null;
        Dirty = true; SlotsVersion++;
    }

    /// <summary>Set a clock (null clears) on the whole range as one change: the right-click menu and a clock dragged over other hours.</summary>
    public void ApplyClockToRange(int d0, int d1, int h0, int h1, string? clockId)
    {
        if (Active is null) return;
        if (WeekGridEdit.Apply(Slots, (d0, d1, h0, h1), clockId) > 0) { Dirty = true; SlotsVersion++; }
    }

    public void CopyClockToRange(int d0, int d1, int h0, int h1, string clockId)
    {
        int before = Slots.Count(x => x == clockId);
        ApplyClockToRange(d0, d1, h0, h1, clockId);
        int n = Slots.Count(x => x == clockId) - before;
        var name = Clocks.FirstOrDefault(c => c.Id == clockId)?.Name ?? clockId;
        CopyNotice = n > 0 ? $"Copied {name} to {n} hours (Discard undoes)." : $"{name} was already on those hours; nothing changed.";
    }

    public void PaintRange(int d0, int d1, int h0, int h1)
    {
        if (Active is null) return;
        for (int d = d0; d <= d1; d++) for (int h = h0; h <= h1; h++) Slots[d * 24 + h] = BrushClockId;
        Dirty = true; SlotsVersion++;
    }

    public void FillDay(int day) => PaintRange(day, day, 0, 23);
    public void FillHour(int hour) => PaintRange(0, 6, hour, hour);

    [RelayCommand]
    private async Task NewGrid()
    {
        if (!await ConfirmDiscard()) return;
        FormIsNew = true; FormName = ""; FormDescription = ""; FormHoliday = false; FormDefault = false; FormError = null; ShowForm = true;
    }

    [RelayCommand]
    private void EditInfo()
    {
        if (Active is null) return;
        FormIsNew = false; FormName = Active.Name; FormDescription = Active.Description; FormHoliday = Active.IsHoliday; FormDefault = Active.IsDefault; FormError = null; ShowForm = true;
    }

    [RelayCommand] private void CancelForm() { ShowForm = false; FormError = null; }

    [RelayCommand]
    private async Task SaveForm()
    {
        if (string.IsNullOrWhiteSpace(FormName)) { FormError = "Name is required."; return; }
        FormError = null;
        try
        {
            var t = _main.Tenant;
            if (FormIsNew)
            {
                var g = new WeekGrid { Name = FormName.Trim(), Description = FormDescription, IsHoliday = FormHoliday, IsDefault = FormDefault };
                await Task.Run(() => _main.State.Clocks.CreateGrid(t, g));
                ShowForm = false;
                Activate(g);
                Load(selectDefault: false);
            }
            else if (Active is not null)
            {
                var g = Active;
                g.Name = FormName.Trim(); g.Description = FormDescription; g.IsHoliday = FormHoliday; g.IsDefault = FormDefault;
                await Task.Run(() => _main.State.Clocks.UpdateGrid(t, g));
                ShowForm = false;
                Load(selectDefault: false);
            }
        }
        catch (Exception e) { FormError = e.Message.Length > 0 ? e.Message : "Save failed."; }
    }

    [RelayCommand]
    private Task SetDefault() => RunAsync(() =>
    {
        if (Active is null) return;
        _main.State.Clocks.SetDefaultGrid(_main.Tenant, Active.Id);
        Load(selectDefault: false);
    });

    [RelayCommand]
    private Task Save() => RunAsync(() =>
    {
        if (Active is null) return;
        var g = Active; var version = SlotsVersion;
        g.Slots = Slots.ToList();
        _main.State.Clocks.UpdateGrid(_main.Tenant, g);
        OnUi(() => { if (SlotsVersion == version) Dirty = false; });
        Load(selectDefault: false);
    });

    [RelayCommand]
    private async Task Delete()
    {
        if (Active is null) return;
        int dates = 0;
        try { dates = _main.State.Clocks.ListAssignments(_main.Tenant, Active.Id).Count; } catch { /* the count is for the warning only */ }
        var warn = $"Delete the whole grid \"{Active.Name}\"?\n\nThis removes the grid and all its hour assignments for the week"
                   + (dates > 0 ? $", and its {dates} date assignment{(dates == 1 ? "" : "s")} (days assigned to it go back to the default grid)" : "") + ". It cannot be undone."
                   + (Active.IsDefault ? "\n\nThis is the DEFAULT grid: days without a special grid have no clock assignments until another grid is made the default." : "")
                   + "\n\nTo take one clock out of the week, use the Erase swatch and click the hours instead.";
        if (!await Dialogs.ConfirmAsync(warn, "Delete grid", "Delete the whole grid")) return;
        var id = Active.Id;
        await RunAsync(() =>
        {
            _main.State.Clocks.DeleteGrid(_main.Tenant, id);
            OnUi(() => { Active = null; Slots = Enumerable.Repeat<string?>(null, 168).ToList(); Dirty = false; });
            Load(selectDefault: false);
        });
    }
}
