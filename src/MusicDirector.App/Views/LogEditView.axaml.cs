using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class LogEditView : UserControl
{
    private LogEditViewModel? _vm;

    public LogEditView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_vm is not null) { _vm.ScrollTo -= OnScrollTo; _vm.ScrollToTop -= OnScrollToTop; }
            _vm = DataContext as LogEditViewModel;
            if (_vm is not null) { _vm.ScrollTo += OnScrollTo; _vm.ScrollToTop += OnScrollToTop; }
        };
        Grid.DoubleTapped += OnGridDoubleTapped;
        Grid.AddHandler(KeyDownEvent, OnGridKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);   // the grid itself would take Alt+arrows
        Grid.AddHandler(PointerPressedEvent, OnRowPressedForDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        Grid.AddHandler(PointerMovedEvent, OnRowMovedForDrag, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(Grid, true);
        Grid.AddHandler(DragDrop.DragOverEvent, OnGridDragOver);
        Grid.AddHandler(DragDrop.DragLeaveEvent, (_, _) => ClearDropMark());
        Grid.AddHandler(DragDrop.DropEvent, OnGridDrop);
        Grid.AddHandler(PointerPressedEvent, OnGridRightClick, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Grid.LoadingRow += (_, e) =>
        {
            if (e.Row.DataContext is EntryRow row)
            {
                e.Row.Classes.Set("highlight", row.Highlighted);
                e.Row.Classes.Set("selectedentry", row.Selected);
                row.PropertyChanged += (_, pe) =>
                {
                    if (pe.PropertyName == nameof(EntryRow.Highlighted)) e.Row.Classes.Set("highlight", row.Highlighted);
                    if (pe.PropertyName == nameof(EntryRow.Selected)) e.Row.Classes.Set("selectedentry", row.Selected);
                };
            }
        };
    }

    private void OnScrollTo(EntryRow row) => Grid.ScrollIntoView(row, null);

    /// <summary>Put a row at the top of the grid: scroll to the very end first, then back up to the row, so it lands at the top edge.</summary>
    private void OnScrollToTop(EntryRow row)
    {
        if (_vm is null || _vm.Entries.Count == 0) return;
        Grid.ScrollIntoView(_vm.Entries[^1], null);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { Grid.ScrollIntoView(row, null); Grid.SelectedItem = row; }, Avalonia.Threading.DispatcherPriority.Background);
    }

    // ── drag a row's grip to move it within its hour ──
    private const string DragFormat = "md-entry-row";
    private DataGridRow? _dropMark;

    private Point _dragStart; private EntryRow? _dragRow; private bool _dragging;

    /// <summary>Press anywhere on a row (except its buttons) and move a few pixels to drag it.</summary>
    private void OnRowPressedForDrag(object? sender, PointerPressedEventArgs e)
    {
        _dragRow = null;
        if (!e.GetCurrentPoint(Grid).Properties.IsLeftButtonPressed || e.Source is not Control c) return;
        if (c.FindAncestorOfType<Button>(true) is not null || c.FindAncestorOfType<ScrollBar>(true) is not null
            || c.FindAncestorOfType<DataGridColumnHeader>(true) is not null) return;
        if (c.FindAncestorOfType<DataGridRow>(true)?.DataContext is EntryRow row) { _dragRow = row; _dragStart = e.GetPosition(Grid); }
    }

    private async void OnRowMovedForDrag(object? sender, PointerEventArgs e)
    {
        if (_dragRow is null || _dragging || !e.GetCurrentPoint(Grid).Properties.IsLeftButtonPressed) { if (!e.GetCurrentPoint(Grid).Properties.IsLeftButtonPressed) _dragRow = null; return; }
        var d = e.GetPosition(Grid) - _dragStart;
        if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;
        var row = _dragRow; _dragRow = null; _dragging = true;
        var data = new DataObject();
        data.Set(DragFormat, row);
        try
        {
#pragma warning disable CS0618
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
#pragma warning restore CS0618
        }
        catch (Exception ex) { if (_vm is not null) _vm.ReorderError = ex.Message; }
        finally { _dragging = false; ClearDropMark(); }
    }

    private void ClearDropMark() { _dropMark?.Classes.Set("droptarget", false); _dropMark?.Classes.Set("dropbelow", false); _dropMark = null; }

    /// <summary>Alt+Up / Alt+Down move the selected row within its hour (the keyboard way of dragging it).</summary>
    private async void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null || e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)) return;
        if (Grid.SelectedItem is not EntryRow row) return;
        e.Handled = true;
        try
        {
            await (e.Key == Key.Up ? _vm.MoveUpCommand : _vm.MoveDownCommand).ExecuteAsync(row);
            var moved = _vm.Entries.FirstOrDefault(x => x.Id == row.Id);
            if (moved is not null) { Grid.SelectedItem = moved; Grid.ScrollIntoView(moved, null); Grid.Focus(); }
        }
        catch (Exception ex) { _vm.ReorderError = ex.Message; }
    }

    private (EntryRow? Dragged, EntryRow? Target, DataGridRow? TargetRow) DropInfo(DragEventArgs e)
    {
        var dragged = e.Data.Get(DragFormat) as EntryRow;
        var row = (e.Source as Control)?.FindAncestorOfType<DataGridRow>(true);
        return (dragged, row?.DataContext as EntryRow, row);
    }

    private void OnGridDragOver(object? sender, DragEventArgs e)
    {
        var (dragged, target, targetRow) = DropInfo(e);
        ClearDropMark();
        if (dragged is null || target is null || target == dragged || !_vm!.CanDropOn(dragged, target)) { e.DragEffects = DragDropEffects.None; return; }
        e.DragEffects = DragDropEffects.Move;
        // the row lands where the marker is: above the target when dragging up, below it when dragging down
        var below = _vm.Entries.IndexOf(dragged) < _vm.Entries.IndexOf(target);
        targetRow!.Classes.Set(below ? "dropbelow" : "droptarget", true); _dropMark = targetRow;
        e.Handled = true;
    }

    private async void OnGridDrop(object? sender, DragEventArgs e)
    {
        var (dragged, target, _) = DropInfo(e);
        ClearDropMark();
        if (dragged is null || target is null || _vm is null || !_vm.CanDropOn(dragged, target)) return;
        e.Handled = true;
        try { await _vm.MoveTo(dragged, target); }
        catch (Exception ex) { _vm.ReorderError = ex.Message; }
    }

    /// <summary>Right-click on the clock name in the header: edit any clock the log was built from.</summary>
    private void OnClockBadgePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || sender is not Control badge || !e.GetCurrentPoint(badge).Properties.IsRightButtonPressed) return;
        e.Handled = true;
        var items = new List<Control>();
        foreach (var (id, name) in _vm.UsedClocks)
        {
            var item = new MenuItem { Header = $"Edit clock \"{name}\"…" };
            var clockId = id;
            item.Click += async (_, _) => await _vm.OpenClock(clockId);
            items.Add(item);
        }
        if (items.Count == 0) return;
        new ContextMenu { ItemsSource = items }.Open(badge);
    }

    /// <summary>Right-click on a row: Copy, Delete (clear the position), Replace (opens the candidates panel).</summary>
    private void OnGridRightClick(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || !e.GetCurrentPoint(Grid).Properties.IsRightButtonPressed || e.Source is not Control c) return;
        var dgRow = c.FindAncestorOfType<DataGridRow>(true);
        if (dgRow?.DataContext is not EntryRow row) return;
        e.Handled = true;
        var menu = new ContextMenu();
        var items = new List<Control>();
        if (row.HasSong)
        {
            var copy = new MenuItem { Header = "Copy" };
            copy.Click += async (_, _) =>
            {
                var top = TopLevel.GetTopLevel(this);
                if (top?.Clipboard is not null) await top.Clipboard.SetTextAsync($"{row.Entry.Song!.CutId}\t{row.Title}\t{row.Artist}\t{row.Dur}");
            };
            items.Add(copy);
        }
        if (row.HasSong)
        {
            var del = new MenuItem { Header = "Delete (clear this position)" };
            del.Click += (_, _) => _vm.UnscheduleCommand.Execute(row);
            items.Add(del);
        }
        {
            var up = new MenuItem { Header = "Move up", InputGesture = new KeyGesture(Key.Up, KeyModifiers.Alt), IsEnabled = row.CanMoveUp };
            up.Click += async (_, _) => await _vm.MoveUpCommand.ExecuteAsync(row);
            var down = new MenuItem { Header = "Move down", InputGesture = new KeyGesture(Key.Down, KeyModifiers.Alt), IsEnabled = row.CanMoveDown };
            down.Click += async (_, _) => await _vm.MoveDownCommand.ExecuteAsync(row);
            items.Add(up); items.Add(down);
        }
        if (row.HasSong)
        {
            items.Add(new Separator());
            var edit = new MenuItem { Header = "Edit song…" };
            edit.Click += async (_, _) => await _vm.EditSong(row);
            items.Add(edit);
            var map = new MenuItem { Header = "Schedule map" };
            map.Click += async (_, _) => await _vm.ShowEntryBubble(row);
            items.Add(map);
            if (row.IsMusic)
            {
                var why = new MenuItem { Header = "Why this song…" };
                why.Click += async (_, _) => await _vm.Why(row);
                items.Add(why);
            }
        }
        if (row.CanSetAir)
        {
            if (items.Count > 0) items.Add(new Separator());
            var missed = new MenuItem { Header = "Did not air", IsEnabled = !row.DidNotAir };
            missed.Click += async (_, _) => await _vm.DidNotAirRow(row);
            var airedAt = new MenuItem { Header = "Aired at…" };
            airedAt.Click += async (_, _) => await _vm.AiredAtRow(row);
            items.Add(missed); items.Add(airedAt);
            if (row.Entry.AirStatus is not null)
            {
                var reset = new MenuItem { Header = "Reset (as scheduled)" };
                reset.Click += async (_, _) => await _vm.ResetAirRow(row);
                items.Add(reset);
            }
        }
        if (_vm.ClockOf(row) is { } clk)
        {
            if (items.Count > 0) items.Add(new Separator());
            var editClock = new MenuItem { Header = $"Edit clock \"{clk.Name}\"…" };
            editClock.Click += async (_, _) => await _vm.OpenClock(clk.Id, row);
            items.Add(editClock);
        }
        if (items.Count == 0) return;
        menu.ItemsSource = items;
        menu.Open(dgRow);
    }

    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null || e.Source is not Control c || c.FindAncestorOfType<Button>(true) is not null) return;
        if (c.FindAncestorOfType<DataGridRow>(true)?.DataContext is EntryRow row) _ = _vm.EditSong(row);
    }

    /// <summary>The 📅 button: the song's schedule map in the large overlay over the log.</summary>
    private async void OnBubbleClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button b || b.DataContext is not EntryRow row) return;
        await _vm.ShowEntryBubble(row);
    }

    private void OnCandidatesLeft(object? sender, PointerEventArgs e) => _vm?.CandidatesLeft();

    private void OnLogRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border b && b.DataContext is LogRow row) _vm?.OpenRowCommand.Execute(row);
    }

    private void OnCandidateEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Border b && b.DataContext is CandidateRow c && _vm is not null) _ = _vm.ShowCandidateMap(c, pinned: false);
    }

    private void OnCandidatePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border b && b.DataContext is CandidateRow c) _vm?.SelectCandidateCommand.Execute(c);
    }

    private void OnCandidateTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border b && b.DataContext is CandidateRow c) _vm?.AssignCandidateCommand.Execute(c);
    }

    private void OnLibraryTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border b && b.DataContext is LibSongRow s) _vm?.AssignLibraryCommand.Execute(s);
    }
}
