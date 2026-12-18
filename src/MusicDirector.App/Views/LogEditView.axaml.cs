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

    /// <summary>Schedule map in a flyout beside the clicked button, so it is always fully in view.</summary>
    private async void OnBubbleClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button b || b.DataContext is not EntryRow row) return;
        var map = new Controls.BubbleMapControl { DataContext = _vm };
        map.Bind(Controls.BubbleMapControl.PlaysProperty, new Avalonia.Data.Binding(nameof(LogEditViewModel.BubblePlays)));
        map.Bind(Controls.BubbleMapControl.ArtistPlaysProperty, new Avalonia.Data.Binding(nameof(LogEditViewModel.BubbleArtistPlays)));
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

    private void OnCandidateEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Border b && b.DataContext is CandidateRow c && _vm is not null) _ = _vm.LoadCandidateMap(c);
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
