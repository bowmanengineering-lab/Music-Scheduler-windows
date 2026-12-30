using Avalonia;
using Avalonia.Controls;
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

    private void OnBrushPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border b && b.DataContext is BrushChoice choice) _vm?.SelectBrushCommand.Execute(choice);
    }
}
