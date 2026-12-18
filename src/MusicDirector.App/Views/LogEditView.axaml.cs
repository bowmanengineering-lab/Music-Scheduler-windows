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
