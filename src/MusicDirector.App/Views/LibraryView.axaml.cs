using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class LibraryView : UserControl
{
    private LibraryViewModel? _vm;
    private bool _syncing;

    public LibraryView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind();
        Grid.SelectionChanged += OnGridSelection;
        Grid.Sorting += OnSorting;
        Grid.DoubleTapped += OnDoubleTapped;
        GridScrollKeeper.Attach(Grid);
        Grid.KeyDown += OnKeyDown;
    }

    private void Bind()
    {
        if (_vm is not null) _vm.SelectionSync -= SyncSelection;
        _vm = DataContext as LibraryViewModel;
        if (_vm is not null) _vm.SelectionSync += SyncSelection;
    }

    private void SyncSelection()
    {
        if (_vm is null) return;
        _syncing = true;
        try
        {
            Grid.SelectedItems.Clear();
            foreach (var row in _vm.Rows) if (_vm.SelectedIds.Contains(row.Id)) Grid.SelectedItems.Add(row);
        }
        finally { _syncing = false; }
    }

    private void OnGridSelection(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _vm is null) return;
        _vm.GridSelectionChanged(e.AddedItems.OfType<SongRow>(), e.RemovedItems.OfType<SongRow>());
    }

    private void OnSorting(object? sender, DataGridColumnEventArgs e)
    {
        var member = e.Column.SortMemberPath;
        if (_vm is not null && !string.IsNullOrEmpty(member)) _vm.Sort(member);
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_vm is null || e.Source is not Control c) return;
        if (c.FindAncestorOfType<Button>(true) is not null) return;
        var row = c.FindAncestorOfType<DataGridRow>(true);
        if (row?.DataContext is SongRow sr) _ = _vm.EditSong(sr);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key is Key.Delete or Key.Back && e.KeyModifiers == KeyModifiers.None && _vm.HasSelection && e.Source is not TextBox)
        {
            e.Handled = true;
            _ = _vm.DeleteSelected();
        }
    }

    private void OnStopAudio(object? sender, RoutedEventArgs e) => AudioPlayer.Instance.Stop();
}
