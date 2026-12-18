using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class ScheduleView : UserControl
{
    public ScheduleView() => InitializeComponent();

    private ScheduleViewModel? Vm => DataContext as ScheduleViewModel;

    /// <summary>Double-click a log in the right-hand list: open it in the editor.</summary>
    private void OnLogDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control c && c.DataContext is LogRow row && Vm is not null) { e.Handled = true; Vm.OpenLogCommand.Execute(row.Log.Id); }
    }

    /// <summary>Right-click a log: Open, Print/Send, Unschedule, Delete.</summary>
    private void OnLogPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control c || c.DataContext is not LogRow row || Vm is null) return;
        if (!e.GetCurrentPoint(c).Properties.IsRightButtonPressed) return;
        e.Handled = true;
        var vm = Vm;
        var open = new MenuItem { Header = "Open in editor" }; open.Click += (_, _) => vm.OpenLogCommand.Execute(row.Log.Id);
        var print = new MenuItem { Header = "Print / Send…" }; print.Click += (_, _) => vm.PrintSendLogCommand.Execute(row);
        var unsched = new MenuItem { Header = "Unschedule (clear the music)" }; unsched.Click += (_, _) => vm.UnscheduleLogCommand.Execute(row);
        var del = new MenuItem { Header = "Delete log" }; del.Click += (_, _) => vm.DeleteLogCommand.Execute(row);
        var menu = new ContextMenu { ItemsSource = new List<Control> { open, print, new Separator(), unsched, del } };
        menu.Open(c);
    }
}
