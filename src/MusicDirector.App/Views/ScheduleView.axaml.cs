using Avalonia.Controls;
using Avalonia.Input;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ScheduleView : UserControl
{
    public ScheduleView() => InitializeComponent();

    private void OnLogRowTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Border b && b.DataContext is LogRow row && DataContext is ScheduleViewModel vm) vm.OpenLogCommand.Execute(row.Log.Id);
    }

    private void OnLogRowPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.ClickCount == 1 && sender is Border b && b.DataContext is LogRow row && DataContext is ScheduleViewModel vm && e.Source is not Button) vm.OpenLogCommand.Execute(row.Log.Id);
    }
}
