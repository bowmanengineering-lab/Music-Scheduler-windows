using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ClocksView : UserControl
{
    public ClocksView() => InitializeComponent();

    private ClocksViewModel? Vm => DataContext as ClocksViewModel;

    private void OnClockPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Border b && b.DataContext is ClockItem item) Vm?.SelectClockCommand.Execute(item);
    }

    private void OnNameLostFocus(object? sender, RoutedEventArgs e) => Vm?.RenameCommand.Execute(null);

    private void OnNameKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { Vm?.RenameCommand.Execute(null); e.Handled = true; }
    }
}
