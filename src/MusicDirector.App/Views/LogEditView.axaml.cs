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

    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null || e.Source is not Control c || c.FindAncestorOfType<Button>(true) is not null) return;
        if (c.FindAncestorOfType<DataGridRow>(true)?.DataContext is EntryRow row) _ = _vm.EditSong(row);
    }

    /// <summary>Schedule map in a flyout beside the clicked button, so it is always fully in view.</summary>
    private async void OnBubbleClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button b || b.DataContext is not EntryRow row) return;
        var map = new Controls.BubbleMapControl { DataContext = _vm };
        map.Bind(Controls.BubbleMapControl.PlaysProperty, new Avalonia.Data.Binding(nameof(LogEditViewModel.BubblePlays)));
        var title = new TextBlock { FontWeight = Avalonia.Media.FontWeight.SemiBold, FontSize = 12, DataContext = _vm, MaxWidth = 360, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        title.Bind(TextBlock.TextProperty, new Avalonia.Data.Binding(nameof(LogEditViewModel.BubbleTitle)));
        var flyout = new Flyout
        {
            Placement = PlacementMode.LeftEdgeAlignedTop, ShowMode = FlyoutShowMode.Transient,
            Content = new StackPanel { Spacing = 6, Children = { title, map, new TextBlock { Text = "Loading…", FontSize = 11, Foreground = Avalonia.Media.Brushes.Gray, IsVisible = _vm.BubblePlays is null } } },
        };
        flyout.ShowAt(b);
        await _vm.ShowEntryBubble(row);
    }

    private void OnLogRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border b && b.DataContext is LogRow row) _vm?.OpenRowCommand.Execute(row);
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
