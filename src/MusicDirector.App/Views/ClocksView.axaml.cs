using Avalonia.Controls.Primitives;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ClocksView : UserControl
{
    public ClocksView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnPositionPressedForDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPositionMovedForDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnPositionDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ClearMark());
        AddHandler(DragDrop.DropEvent, OnPositionDrop);
    }

    private const string DragFormat = "md-clock-position";
    private Border? _mark;
    private void ClearMark() { _mark?.Classes.Set("droptarget", false); _mark = null; }

    private Point _dragStart; private PositionVm? _dragPos; private bool _dragging;

    private void OnPositionPressedForDrag(object? sender, PointerPressedEventArgs e)
    {
        _dragPos = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Control c) return;
        if (c.FindAncestorOfType<Button>(true) is not null || c.FindAncestorOfType<ComboBox>(true) is not null
            || c.FindAncestorOfType<TextBox>(true) is not null || c.FindAncestorOfType<CheckBox>(true) is not null
            || c.FindAncestorOfType<ScrollBar>(true) is not null) return;
        var row = FindPosRow(c);
        if (row?.DataContext is PositionVm p) { _dragPos = p; _dragStart = e.GetPosition(this); }
    }

    private async void OnPositionMovedForDrag(object? sender, PointerEventArgs e)
    {
        if (_dragPos is null || _dragging) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { _dragPos = null; return; }
        var d = e.GetPosition(this) - _dragStart;
        if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;
        var p = _dragPos; _dragPos = null; _dragging = true;
        var data = new DataObject(); data.Set(DragFormat, p);
        try
        {
#pragma warning disable CS0618
            await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
#pragma warning restore CS0618
        }
        finally { _dragging = false; ClearMark(); }
    }

    private static (PositionVm? From, PositionVm? To, Border? Row) Info(DragEventArgs e)
    {
        var row = (e.Source as Control)?.FindAncestorOfType<Border>(true) is { } b ? FindPosRow(e.Source as Control) : null;
        return (e.Data.Get(DragFormat) as PositionVm, row?.DataContext as PositionVm, row);
    }

    private static Border? FindPosRow(Control? c)
    {
        for (var v = c as Avalonia.Visual; v is not null; v = Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
            if (v is Border b && b.Classes.Contains("posrow")) return b;
        return null;
    }

    private void OnPositionDragOver(object? sender, DragEventArgs e)
    {
        var (from, to, row) = Info(e);
        ClearMark();
        if (from is null || to is null || from == to) { e.DragEffects = DragDropEffects.None; return; }
        e.DragEffects = DragDropEffects.Move; row!.Classes.Set("droptarget", true); _mark = row; e.Handled = true;
    }

    private void OnPositionDrop(object? sender, DragEventArgs e)
    {
        var (from, to, _) = Info(e);
        ClearMark();
        if (from is null || to is null || from == to) return;
        e.Handled = true; Vm?.MovePositionTo(from, to);
    }

    private ClocksViewModel? Vm => DataContext as ClocksViewModel;

    private void OnClockPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border b && b.DataContext is ClockItem item) Vm?.SelectClockCommand.Execute(item);
    }

    private void OnNameLostFocus(object? sender, RoutedEventArgs e) => Vm?.RenameCommand.Execute(null);

    private void OnNameKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Vm?.RenameCommand.Execute(null); e.Handled = true; }
    }
}
