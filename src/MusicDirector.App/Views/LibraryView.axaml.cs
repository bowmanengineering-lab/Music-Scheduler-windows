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
        Grid.AddHandler(PointerPressedEvent, OnGridPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        GridScrollKeeper.Attach(Grid);
        Grid.KeyDown += OnKeyDown;
        Grid.PointerMoved += OnGridMoved;
        Grid.PointerExited += (_, _) => { _hoverRow = null; _hoverTimer.Stop(); _vm?.HideHover(); };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); if (_hoverRow is { } r && _vm is not null) _ = _vm.HoverSong(r); };
    }

    private readonly Avalonia.Threading.DispatcherTimer _hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private SongRow? _hoverRow;

    private void OnGridMoved(object? sender, PointerEventArgs e)
    {
        if (_vm is null || !_vm.HoverMapEnabled) return;
        var row = (e.Source as Control)?.FindAncestorOfType<DataGridRow>(true)?.DataContext as SongRow;
        if (ReferenceEquals(row, _hoverRow)) return;
        _hoverRow = row; _hoverTimer.Stop(); _vm.HideHover();
        if (row is not null) _hoverTimer.Start();   // only once the pointer rests on a song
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

    /// <summary>Right-click on a song: every bulk change on the selection, including assigning a category (or making a new one).</summary>
    private void OnGridPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is null || !e.GetCurrentPoint(Grid).Properties.IsRightButtonPressed || e.Source is not Control c) return;
        if (c.FindAncestorOfType<DataGridColumnHeader>(true) is not null) return;
        if (c.FindAncestorOfType<DataGridRow>(true)?.DataContext is not SongRow row) return;
        e.Handled = true; Grid.Focus();
        var vm = _vm;
        vm.EnsureSelected(row);
        var n = vm.SelectedCount;
        var title = new MenuItem { Header = $"{n} song{(n == 1 ? "" : "s")} selected", IsEnabled = false };
        var active = new MenuItem { Header = "Make Active" }; active.Click += (_, _) => vm.MakeActiveCommand.Execute(null);
        var inactive = new MenuItem { Header = "Make Inactive" }; inactive.Click += (_, _) => vm.MakeInactiveCommand.Execute(null);
        var fields = new MenuItem { Header = "Edit Fields…" }; fields.Click += (_, _) => vm.EditFieldsCommand.Execute(null);
        var assign = new MenuItem { Header = "Assign category" }; ToolTip.SetTip(assign, "Songs given a category are made active");
        var cats = new List<Control>();
        foreach (var cat in vm.Categories.Where(x => !x.IsUncategorized))   // same list and order as the Assign category box
        {
            var id = cat.Id;
            var item = new MenuItem { Header = $"{cat.ShortCode} — {cat.Name}" }; item.Click += (_, _) => _ = vm.AssignTo(id);
            cats.Add(item);
        }
        if (cats.Count > 0) cats.Add(new Separator());
        var fresh = new MenuItem { Header = "New category…" }; fresh.Click += (_, _) => _ = vm.AssignToNewCategory();
        cats.Add(fresh);
        assign.ItemsSource = cats;
        var ai = new MenuItem { Header = "AI Tools…" }; ai.Click += (_, _) => vm.OpenAiToolsCommand.Execute(null);
        var del = new MenuItem { Header = "Delete" }; del.Click += (_, _) => _ = vm.DeleteSelected();
        new ContextMenu { ItemsSource = new List<Control> { title, new Separator(), active, inactive, fields, assign, ai, new Separator(), del } }.Open(Grid);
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
