using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class WeekGridView : UserControl
{
    private WeekGridViewModel? _vm;
    private string? _lastActive;

    public WeekGridView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind();
        Grid.RangePainted += (d0, d1, h0, h1) => { _vm?.PaintRange(d0, d1, h0, h1); Grid.Refresh(); };
        Grid.DayClicked += d => { _vm?.FillDay(d); Grid.Refresh(); };
        Grid.HourClicked += h => { _vm?.FillHour(h); Grid.Refresh(); };
        Grid.RangeCopied += (d0, d1, h0, h1, id) => { _vm?.CopyClockToRange(d0, d1, h0, h1, id); Grid.Refresh(); };
        Grid.CellMenuRequested += OpenClockMenu;
        Grid.RangeErased += (d0, d1, h0, h1) => { _vm?.EraseRange(d0, d1, h0, h1); Grid.Refresh(); };
        // Drag-painting past the top or bottom edge scrolls the page so the far cells can be reached
        Grid.AutoScrollRequested += dy =>
        {
            var sv = this.FindAncestorOfType<ScrollViewer>();
            if (sv is null) return;
            var step = Math.Sign(dy) * Math.Min(40, Math.Abs(dy) / 2 + 8);
            sv.Offset = new Vector(sv.Offset.X, Math.Max(0, sv.Offset.Y + step));
        };
    }

    private void Bind()
    {
        if (_vm is not null) { _vm.SlotsReplaced -= Sync; _vm.PropertyChanged -= OnVmChanged; }
        _vm = DataContext as WeekGridViewModel;
        if (_vm is null) return;
        _vm.SlotsReplaced += Sync;
        _vm.PropertyChanged += OnVmChanged;
        Sync();
    }

    private void OnVmChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WeekGridViewModel.BrushClockId) or nameof(WeekGridViewModel.SelectMode) or nameof(WeekGridViewModel.Slots) or nameof(WeekGridViewModel.Active)) Sync();
    }

    private void Sync()
    {
        if (_vm is null) return;
        Grid.Slots = _vm.Slots;
        Grid.Clocks = _vm.Clocks;
        Grid.BrushClockId = _vm.BrushClockId;
        Grid.SelectMode = _vm.SelectMode;
        if (_vm.Active?.Id != _lastActive) { _lastActive = _vm.Active?.Id; Grid.ClearSelection(); }
        Grid.Refresh();
    }

    private Flyout? _menu;

    /// <summary>The right-click menu: a filter box over every clock (the pinned one marked) and "Clear this hour"; choosing one sets it on every selected hour as one change.
    /// Escape or a click away closes it with nothing changed.</summary>
    private void OpenClockMenu(int d0, int d1, int h0, int h1, Point at, bool fromKeyboard)
    {
        if (_vm is null || _vm.Active is null) return;
        _menu?.Hide();
        var pinned = d0 == d1 && h0 == h1 && _vm.Slots.Count == 168 ? _vm.Slots[d0 * 24 + h0] : null;
        var clear = new ClockMenuItem(null, "Clear this hour", "#3a3f4a", false);
        var all = _vm.Clocks.Select(c => new ClockMenuItem(c.Id, c.Name, c.Color, c.Id == pinned)).ToList();
        var filter = new TextBox { Watermark = "Type to filter clocks…", MinWidth = 240 };
        var list = new ListBox { MaxHeight = 320, MinWidth = 240, ItemTemplate = new FuncDataTemplate<ClockMenuItem>((it, _) => ClockMenuRow(it), true) };
        void Fill() { var shown = Core.Services.WeekGridEdit.FilterClocks(all, x => x.Name, filter.Text); list.ItemsSource = new[] { clear }.Concat(shown).ToList(); }
        Fill();
        var flyout = new Flyout { Content = new StackPanel { Spacing = 6, Children = { filter, list } }, Placement = PlacementMode.Pointer, ShowMode = FlyoutShowMode.Standard };
        filter.TextChanged += (_, _) => Fill();
        bool refocus = false;   // the grid gets the keyboard back only after a choice or Escape, never when a click elsewhere dismissed the menu
        void Choose(ClockMenuItem? it)
        {
            if (it is null) return;
            refocus = true;
            flyout.Hide();
            _vm?.ApplyClockToRange(d0, d1, h0, h1, it.Id);
            Grid.Refresh();
        }
        list.Tapped += (_, e) => Choose(((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true))?.DataContext as ClockMenuItem);   // a click on an item only, not the scrollbar or padding
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Choose(list.SelectedItem as ClockMenuItem); e.Handled = true; } };
        filter.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Down) { list.SelectedIndex = Math.Max(list.SelectedIndex, 0); list.Focus(); e.Handled = true; }
            else if (e.Key == Key.Enter) { Choose(list.SelectedItem as ClockMenuItem ?? (list.ItemCount > 1 ? ((IEnumerable<ClockMenuItem>)list.ItemsSource!).ElementAt(1) : null)); e.Handled = true; }
            else if (e.Key == Key.Escape) { refocus = true; flyout.Hide(); e.Handled = true; }
        };
        flyout.Opened += (_, _) => filter.Focus();
        list.KeyDown += (_, e) => { if (e.Key == Key.Escape) { refocus = true; flyout.Hide(); e.Handled = true; } };
        flyout.Closed += (_, _) => { if (ReferenceEquals(_menu, flyout)) _menu = null; if (refocus) Grid.Focus(); };
        _menu = flyout;
        if (fromKeyboard)
        {
            // at the selected hour, not wherever the mouse last was: below-left of the target, moved up and right to the cell
            flyout.Placement = PlacementMode.BottomEdgeAlignedLeft;
            flyout.HorizontalOffset = at.X; flyout.VerticalOffset = at.Y - Grid.Bounds.Height;
            flyout.ShowAt(Grid);
        }
        else flyout.ShowAt(Grid, showAtPointer: true);
    }

    private static Control ClockMenuRow(ClockMenuItem it) => new StackPanel
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
        Children =
        {
            new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(3), Background = new Avalonia.Media.SolidColorBrush(MusicDirector.App.Converters.Ink.Parse(it.Color, "#555555")), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
            new TextBlock { Text = it.Name, FontWeight = it.Pinned ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal },
            new TextBlock { Text = it.Pinned ? "✓ pinned" : "", Opacity = 0.7, FontSize = 11, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center },
        },
    };

    private sealed record ClockMenuItem(string? Id, string Name, string Color, bool Pinned);

    private void OnBrushPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border b && b.DataContext is BrushChoice choice) _vm?.SelectBrushCommand.Execute(choice);
    }
}
