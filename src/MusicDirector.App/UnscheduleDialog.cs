using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;

namespace MusicDirector.App;

/// <summary>Pick the first day to unschedule. Everything from that day forward goes with it, and the dialog says exactly how many days that is before the button can be pressed.</summary>
public static class UnscheduleDialog
{
    /// <summary>The wording shared by every way of unscheduling: what a day-in-the-middle choice really means.</summary>
    public static string Describe(IReadOnlyList<DateOnly> daysFromChosen, string verb = "unschedule")
    {
        if (daysFromChosen.Count == 0) return "Nothing is scheduled from that day.";
        var first = daysFromChosen[0]; var last = daysFromChosen[^1];
        const string Stay = " The exported files stay as they are.";
        if (daysFromChosen.Count == 1) return $"{first:ddd d MMM yyyy} is the last day scheduled. This will {verb} it.{Stay}";
        return $"This will {verb} {first:ddd d MMM yyyy} and every day after it: {daysFromChosen.Count} days, through {last:ddd d MMM yyyy}. A day in the middle cannot be {verb}d on its own.{Stay}";
    }

    public sealed record Pick(DateOnly From, bool Delete);

    public static async Task<Pick?> PickAsync(IReadOnlyList<DateOnly> scheduledDays)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null || scheduledDays.Count == 0) return null;
        var days = scheduledDays.OrderBy(d => d).ToList();
        var dlg = new Window { Title = "Unschedule", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var pick = new ListBox { ItemsSource = days.Select(d => d.ToString("ddd d MMM yyyy")).ToList(), SelectedIndex = days.Count - 1, MaxHeight = 300, HorizontalAlignment = HorizontalAlignment.Stretch };
        var what = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.IndianRed };
        var go = new Button { Classes = { "primary" }, HorizontalContentAlignment = HorizontalAlignment.Center, MinWidth = 150 };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        var del = new CheckBox { Content = "Delete the days instead (also removes their spots, liners and manual edits)", FontSize = 12 };
        Pick? result = null;
        void Refresh()
        {
            var from = days[Math.Max(0, pick.SelectedIndex)];
            var run = days.Where(d => d >= from).ToList();
            var verb = del.IsChecked == true ? "delete" : "unschedule";
            what.Text = Describe(run, verb);
            go.Content = run.Count == 1 ? $"{(verb == "delete" ? "Delete" : "Unschedule")} 1 day" : $"{(verb == "delete" ? "Delete" : "Unschedule")} {run.Count} days";
        }
        pick.SelectionChanged += (_, _) => Refresh();
        del.IsCheckedChanged += (_, _) => Refresh();
        Refresh();
        go.Click += (_, _) => { result = new Pick(days[Math.Max(0, pick.SelectedIndex)], del.IsChecked == true); dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 10,
            Children =
            {
                new TextBlock { Text = "SCHEDULED DAYS: PICK THE FIRST DAY TO UNSCHEDULE", FontSize = 10, Foreground = Brushes.Gray, FontWeight = FontWeight.SemiBold },
                pick, del, what,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, go } },
            },
        };
        await dlg.ShowDialog(owner);
        return result;
    }
}
