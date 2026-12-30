using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicDirector.App.Controls;
using MusicDirector.Core.Models;

namespace MusicDirector.App.ViewModels;

public sealed partial class GridTab : ObservableObject
{
    public WeekGrid Grid { get; }
    [ObservableProperty] private bool _isActive;
    public GridTab(WeekGrid g) => Grid = g;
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
    public BrushChoice(ClockSwatch? c, bool selectTool = false) { Clock = c; IsSelectTool = selectTool; }
    public string Name => IsSelectTool ? "Select" : Clock?.Name ?? "Erase";
    public string Color => IsSelectTool ? "#2c7be5" : Clock?.Color ?? "#3a3f4a";
    public bool IsErase => Clock is null && !IsSelectTool;
}

public sealed partial class WeekGridViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    public static readonly string[] Palette = { "#4f8ef7", "#e05c5c", "#3dbf7d", "#e0a43c", "#9b59b6", "#1abc9c", "#e67e22", "#e74c3c", "#2980b9", "#8e44ad", "#27ae60", "#f39c12", "#16a085", "#c0392b", "#7f8c8d" };

    public ObservableCollection<GridTab> Grids { get; } = new();
    public ObservableCollection<BrushChoice> Brushes { get; } = new();
    public List<ClockSwatch> Clocks { get; private set; } = new();

    [ObservableProperty] private WeekGrid? _active;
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

    partial void OnActiveChanged(WeekGrid? value) { foreach (var p in new[] { nameof(HasActive), nameof(ActiveNotDefault), nameof(ActiveName), nameof(ActiveIsDefault), nameof(ActiveIsHoliday) }) OnPropertyChanged(p); }
    partial void OnFormIsNewChanged(bool value) { OnPropertyChanged(nameof(FormTitle)); OnPropertyChanged(nameof(FormSaveLabel)); }

    public override Task OnActivatedAsync() => RunAsync(() => Load(selectDefault: Active is null));

    private void Load(bool selectDefault)
    {
        var t = _main.Tenant;
        var grids = _main.State.Clocks.ListGrids(t);
        var clocks = _main.State.Clocks.ListClocks(t);
        OnUi(() =>
        {
            Clocks = clocks.Select((c, i) => new ClockSwatch(c.Id, c.Name, Palette[i % Palette.Length])).ToList();
            Brushes.Clear();
            Brushes.Add(new BrushChoice(null, selectTool: true) { IsSelected = SelectMode });
            Brushes.Add(new BrushChoice(null) { IsSelected = !SelectMode && BrushClockId is null });
            foreach (var c in Clocks) Brushes.Add(new BrushChoice(c) { IsSelected = !SelectMode && c.Id == BrushClockId });
            if (!SelectMode && BrushClockId is not null && Clocks.All(c => c.Id != BrushClockId)) { BrushClockId = null; SelectMode = true; Brushes[0].IsSelected = true; }
            Grids.Clear();
            foreach (var g in grids) Grids.Add(new GridTab(g) { IsActive = g.Id == Active?.Id });
            OnPropertyChanged(nameof(HasGrids));
            if (Active is not null)
            {
                var fresh = grids.FirstOrDefault(g => g.Id == Active.Id);
                if (fresh is null) { Active = null; }
                else { Active = fresh; }
            }
            if (selectDefault && Active is null)
            {
                var def = grids.FirstOrDefault(g => g.IsDefault && !g.IsHoliday);
                if (def is not null) Activate(def);
            }
            SlotsReplaced?.Invoke();
        });
    }

    private void Activate(WeekGrid g)
    {
        Active = g;
        Slots = g.Slots.Count == 168 ? g.Slots.ToList() : Enumerable.Repeat<string?>(null, 168).ToList();
        Dirty = false;
        foreach (var tab in Grids) tab.IsActive = tab.Grid.Id == g.Id;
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
        Error = null;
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
        foreach (var x in Brushes) x.IsSelected = ReferenceEquals(x, b);
        SelectMode = b.IsSelectTool;
        BrushClockId = b.Clock?.Id;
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
        var warn = $"Delete the whole grid \"{Active.Name}\"?\n\nThis removes the grid and all its hour assignments for the week. It cannot be undone."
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
