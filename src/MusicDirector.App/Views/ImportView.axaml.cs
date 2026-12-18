using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ImportView : UserControl
{
    private ImportViewModel? Vm => DataContext as ImportViewModel;

    public ImportView()
    {
        InitializeComponent();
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
