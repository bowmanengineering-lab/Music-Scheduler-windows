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
        // keys are caught at the window while this page is showing, so Ctrl+C / Ctrl+V work wherever the keyboard focus happens to be
        // (clicking a line's background leaves the focus in whatever had it before), and before a focused ComboBox sees them
        AttachedToVisualTree += (_, _) => { _top?.RemoveHandler(KeyDownEvent, OnPositionKeyDown); _top = TopLevel.GetTopLevel(this); _top?.AddHandler(KeyDownEvent, OnPositionKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true); };
        DetachedFromVisualTree += (_, _) => { _top?.RemoveHandler(KeyDownEvent, OnPositionKeyDown); _top = null; };
        DataContextChanged += (_, _) =>
        {
            if (_hooked is not null) _hooked.PositionTargeted -= OnPositionTargeted;
            _hooked = DataContext as ClocksViewModel;
            if (_hooked is not null) _hooked.PositionTargeted += OnPositionTargeted;
        };
        AddHandler(PointerPressedEvent, OnPositionPressedForDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPositionMovedForDrag, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnPositionRightClick, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnRowPressedMarkCurrent, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, OnRowFocused, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, (_, e) => _lastPointer = e.GetPosition(this), RoutingStrategies.Tunnel, handledEventsToo: true);   // where the mouse is
        PointerExited += (_, _) => _lastPointer = null;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnPositionDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => ClearMark());
        AddHandler(DragDrop.DropEvent, OnPositionDrop);
    }

    private const string DragFormat = "md-clock-position";
    private TopLevel? _top;
    private static WeakReference<KeyEventArgs>? _lastCtrlKey;   // one key press is acted on once, even if two views (a page rebuilt after a theme change) are listening
    private Border? _currentRow; private PositionVm? _currentVm; private Point? _lastPointer;

    /// <summary>The line last clicked is the "current" one: Ctrl+C copies it, Ctrl+V pastes below it.</summary>
    private void SetCurrent(Border? row)
    {
        _currentRow?.Classes.Set("current", false);
        _currentRow = row; _currentVm = row?.DataContext as PositionVm;
        if (row is not null) { row.Focusable = true; row.IsTabStop = false; }   // the line can hold the keyboard focus after a click, but Tab skips it
        row?.Classes.Set("current", true);
    }

    /// <summary>The pasted line becomes the current one (its row exists only after the next layout pass).</summary>
    private void HighlightPasted(PositionVm? pasted)
    {
        if (pasted is null) return;
        _currentVm = pasted;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var row = this.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("posrow") && ReferenceEquals(b.DataContext, pasted));
            if (row is not null) SetCurrent(row);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The line under the mouse right now (looked up when needed, so scrolling or a change of layout under a still mouse is respected).</summary>
    private PositionVm? HoveredLine()
    {
        if (_lastPointer is not { } pt) return null;
        var hit = this.InputHitTest(pt) as Control;
        var vm = FindPosRow(hit)?.DataContext as PositionVm;
        return vm is not null && Vm is not null && Vm.Positions.Contains(vm) ? vm : null;
    }

    private void OnRowFocused(object? sender, GotFocusEventArgs e)
    {
        if (e.Source is Control c && FindPosRow(c) is { } row) SetCurrent(row);   // Tab or click: the line you work in is the current one
    }

    private void OnRowPressedMarkCurrent(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control c && FindPosRow(c) is { } row)
        {
            SetCurrent(row);
            // a click on the line's background takes the keyboard focus (a click on a box or button keeps its own)
            if (c.FindAncestorOfType<Button>(true) is null && c.FindAncestorOfType<ComboBox>(true) is null && c.FindAncestorOfType<TextBox>(true) is null
                && c.FindAncestorOfType<CheckBox>(true) is null && c.FindAncestorOfType<NumericUpDown>(true) is null) row.Focus();
        }
    }
    private Border? _mark;
    private ClocksViewModel? _hooked;

    /// <summary>A position was asked for (right-click, Edit clock, in the Log Editor): mark it as the current line and scroll it into view.</summary>
    private void OnPositionTargeted(PositionVm pos)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var row = this.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("posrow") && ReferenceEquals(b.DataContext, pos));
            if (row is null) return;
            SetCurrent(row); row.BringIntoView();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }
    private void ClearMark() { _mark?.Classes.Set("droptarget", false); _mark?.Classes.Set("dropbelow", false); _mark = null; }

    /// <summary>Alt+Up / Alt+Down move the position that has keyboard focus (the keyboard way of dragging it).</summary>
    private void OnPositionKeyDown(object? sender, KeyEventArgs e)
    {
        if (!IsEffectivelyVisible) return;
        // Ctrl+C / Ctrl+V on a line copy and paste the whole line; inside a text box they stay plain text copy and paste
        if (Vm is not null && e.KeyModifiers == KeyModifiers.Control && e.Key is Key.C or Key.V)
        {
            if (_lastCtrlKey is not null && _lastCtrlKey.TryGetTarget(out var seen) && ReferenceEquals(seen, e)) return;
            var f = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
            if (f is TextBox || f?.FindAncestorOfType<TextBox>(true) is not null) return;
            if (Vm.Selected is null || !Vm.TabPositions) return;   // only while a clock's positions are on screen
            _lastCtrlKey = new WeakReference<KeyEventArgs>(e);
            if (_currentVm is not null && !Vm.Positions.Contains(_currentVm)) { _currentRow = null; _currentVm = null; }   // that line is gone (another clock, or deleted)
            var hovered = HoveredLine();
            if (e.Key == Key.C) { var src = hovered ?? _currentVm; if (src is not null) { Vm.CopyPosition(src); e.Handled = true; } return; }
            // paste where the mouse is; with the mouse elsewhere, at the line that was clicked; only then at the end
            if (Vm.CanPaste) { e.Handled = true; HighlightPasted(Vm.PastePosition(hovered ?? _currentVm)); }
            return;
        }
        if (Vm is null || e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down)) return;
        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        if (FindPosRow(focused) is not { DataContext: PositionVm p } row) return;
        e.Handled = true;
        if (e.Key == Key.Up) Vm.MovePositionUpCommand.Execute(p); else Vm.MovePositionDownCommand.Execute(p);
        // keep the focus on the moved row's control
        Avalonia.Threading.Dispatcher.UIThread.Post(() => (focused as InputElement)?.Focus());
    }

    /// <summary>Right-click a line: Insert new line (the line moves down), Duplicate, Delete. Built here, not in XAML, because a menu
    /// popup cannot reach the page's commands through bindings (its items came out grey).</summary>
    private void OnPositionRightClick(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is null || !e.GetCurrentPoint(this).Properties.IsRightButtonPressed || e.Source is not Control c) return;
        if (c.FindAncestorOfType<TextBox>(true) is not null) return;   // a text box keeps its own cut / copy / paste menu
        if (FindPosRow(c) is not { DataContext: PositionVm p } row) return;
        e.Handled = true;
        var vm = Vm;
        var insert = new MenuItem { Header = "Insert new line" }; insert.Click += (_, _) => vm.InsertPositionAboveCommand.Execute(p);
        var dup = new MenuItem { Header = "Duplicate" }; dup.Click += (_, _) => vm.DuplicatePositionCommand.Execute(p);
        var del = new MenuItem { Header = "Delete" }; del.Click += (_, _) => vm.RemovePositionCommand.Execute(p);
        var copy = new MenuItem { Header = "Copy  (Ctrl+C)" }; copy.Click += (_, _) => { SetCurrent(row); vm.CopyPosition(p); };
        var paste = new MenuItem { Header = "Paste here  (Ctrl+V)", IsEnabled = vm.CanPaste }; paste.Click += (_, _) => HighlightPasted(vm.PastePosition(p));
        new ContextMenu { ItemsSource = new List<Control> { insert, dup, new Separator(), copy, paste, new Separator(), del } }.Open(row);
    }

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
        catch (Exception) { /* a failed drag leaves the list as it was */ }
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
        e.DragEffects = DragDropEffects.Move;
        var below = Vm!.Positions.IndexOf(from) < Vm.Positions.IndexOf(to);   // lands below the target when dragging down
        row!.Classes.Set(below ? "dropbelow" : "droptarget", true); _mark = row; e.Handled = true;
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
        if (sender is not Border b || b.DataContext is not ClockItem item) return;
        if (e.GetCurrentPoint(b).Properties.IsRightButtonPressed) return;   // the menu belongs to ContextRequested, so a right-click works on any clock without selecting it first
        Vm?.SelectClockCommand.Execute(item);
    }

    /// <summary>Right-click (or the menu key) on a clock in the list: Rename, Copy, Hide / Unhide, Delete. Works on any clock, selected or not.</summary>
    private void OnClockContext(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Border b || b.DataContext is not ClockItem item) return;
        {
            e.Handled = true;
            var vm = Vm; if (vm is null) return;
            var rename = new MenuItem { Header = "Rename\u2026" }; rename.Click += async (_, _) => await vm.RenameClockItemAsync(item);
            var copy = new MenuItem { Header = "Copy\u2026" }; copy.Click += async (_, _) => await vm.CopyClockItemAsync(item);
            var hide = new MenuItem { Header = item.IsHidden ? "Unhide" : "Hide" }; hide.Click += async (_, _) => await vm.SetClockHiddenAsync(item, !item.IsHidden);
            var del = new MenuItem { Header = "Delete" }; del.Click += async (_, _) => await vm.DeleteClockItemAsync(item);
            new ContextMenu { ItemsSource = new List<Control> { rename, copy, hide, new Separator(), del } }.Open(b);
        }
    }

    private void OnNameLostFocus(object? sender, RoutedEventArgs e) => Vm?.RenameCommand.Execute(null);

    private void OnNameKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Vm?.RenameCommand.Execute(null); e.Handled = true; }
    }
}
