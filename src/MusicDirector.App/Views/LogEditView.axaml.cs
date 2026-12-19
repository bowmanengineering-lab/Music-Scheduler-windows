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
            if (_vm is not null) _vm.ScrollTo -= OnScrollTo;
            _vm = DataContext as LogEditViewModel;
            if (_vm is not null) _vm.ScrollTo += OnScrollTo;
        };
        Grid.DoubleTapped += OnGridDoubleTapped;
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
        finally { _dragging = false; ClearDropMark(); }
    }

    private void ClearDropMark() { _dropMark?.Classes.Set("droptarget", false); _dropMark = null; }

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
        targetRow!.Classes.Set("droptarget", true); _dropMark = targetRow;
        e.Handled = true;
    }

    private async void OnGridDrop(object? sender, DragEventArgs e)
    {
        var (dragged, target, _) = DropInfo(e);
        ClearDropMark();
        if (dragged is null || target is null || _vm is null || !_vm.CanDropOn(dragged, target)) return;
        e.Handled = true;
        await _vm.MoveTo(dragged, target);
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
        if (row.HasSong)
        {
            items.Add(new Separator());
            var edit = new MenuItem { Header = "Edit song…" };
            edit.Click += async (_, _) => await _vm.EditSong(row);
            items.Add(edit);
            var map = new MenuItem { Header = "Schedule map" };
            map.Click += async (_, _) => await _vm.ShowEntryBubble(row);
            items.Add(map);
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
