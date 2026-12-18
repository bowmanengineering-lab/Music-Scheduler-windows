using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ImportView : UserControl
{
    private ImportViewModel? _vm;
    private bool _syncing;

    private ImportViewModel? Vm => DataContext as ImportViewModel;

    public ImportView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Bind();
        DropZone.AddHandler(DragDrop.DragOverEvent, (_, e) => { e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Copy : DragDropEffects.None; });
        DropZone.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            var files = e.Data.GetFiles();
            if (files is null || Vm is null) return;
            var paths = files.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
            await Vm.AddDropped(paths);
        });
        Grid.DoubleTapped += (_, e) =>
        {
            if (Vm is null || e.Source is not Control c) return;
            if (c.FindAncestorOfType<Button>(true) is not null || c.FindAncestorOfType<ComboBox>(true) is not null || c.FindAncestorOfType<TextBox>(true) is not null || c.FindAncestorOfType<CheckBox>(true) is not null) return;
            if (c.FindAncestorOfType<DataGridRow>(true)?.DataContext is ImportRow row) _ = Vm.OpenDetails(row);
        };
        // Grid selection (click, Shift-click, Ctrl-click) and the row checkboxes are two views of Selected
        Grid.SelectionChanged += (_, e) =>
        {
            if (_syncing) return;
            _syncing = true;
            try
            {
                foreach (var r in e.RemovedItems.OfType<ImportRow>()) r.Selected = false;
                foreach (var r in e.AddedItems.OfType<ImportRow>()) r.Selected = true;
            }
            finally { _syncing = false; }
        };
    }

    private void Bind()
    {
        if (_vm is not null) { _vm.Rows.CollectionChanged -= OnRows; foreach (var r in _vm.Rows) r.PropertyChanged -= OnRowChanged; }
        _vm = DataContext as ImportViewModel;
        if (_vm is null) return;
        _vm.Rows.CollectionChanged += OnRows;
        foreach (var r in _vm.Rows) r.PropertyChanged += OnRowChanged;
        SyncFromRows();
    }

    private void OnRows(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null) foreach (var r in e.OldItems.OfType<ImportRow>()) r.PropertyChanged -= OnRowChanged;
        if (e.NewItems is not null) foreach (var r in e.NewItems.OfType<ImportRow>()) r.PropertyChanged += OnRowChanged;
        // The grid sees the collection change after this handler; select once it has caught up
        Avalonia.Threading.Dispatcher.UIThread.Post(SyncFromRows, Avalonia.Threading.DispatcherPriority.Background);
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ImportRow.Selected) || _syncing || sender is not ImportRow row) return;
        _syncing = true;
        try
        {
            if (row.Selected) { if (!Grid.SelectedItems.Contains(row)) Grid.SelectedItems.Add(row); }
            else Grid.SelectedItems.Remove(row);
        }
        catch (ArgumentException) { /* row not in the grid yet; SyncFromRows catches up */ }
        finally { _syncing = false; }
    }

    /// <summary>Make the grid's selection match the rows' Selected flags (after rows are added or removed).</summary>
    private void SyncFromRows()
    {
        if (_vm is null || _syncing) return;
        _syncing = true;
        try
        {
            Grid.SelectedItems.Clear();
            foreach (var r in _vm.Rows) if (r.Selected) { try { Grid.SelectedItems.Add(r); } catch (ArgumentException) { } }
        }
        finally { _syncing = false; }
    }

    private void OnHeaderCheck(object? sender, RoutedEventArgs e)
    {
        if (sender is CheckBox cb) Vm?.SelectAllCommand.Execute(cb.IsChecked == true);
    }

    private void OnBaseFolderLostFocus(object? sender, RoutedEventArgs e) => Vm?.ApplyBaseFolder();

    private void OnNewCatKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Vm?.CreateAndApplyCommand.Execute(null);
    }
}
