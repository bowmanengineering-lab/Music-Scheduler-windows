using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>The preview before a reconcile with the as-played file: what would change, and what would not. Nothing is written until Apply.</summary>
public static class AsPlayedDialog
{
    /// <summary>How many lines of a long list (uncertain entries) are shown.</summary>
    public const int MaxListed = 50;

    /// <summary>The counts and notes shown above the list (also what the tests and the dialog share).</summary>
    public static List<string> Summary(ReconcilePlan plan)
    {
        var lines = new List<string>
        {
            $"{plan.MovedCount} moved to the time they aired",
            $"{plan.MissedCount} scheduled but did not air (they stop counting as plays)",
            $"{plan.NewExtraCount} aired but not scheduled: will be recorded as plays",
            plan.NotRecordedCount > 0 ? $"{plan.NotRecordedCount} aired but not scheduled: will NOT be recorded (ambiguous, loose match or too old)" : "",
            plan.ExtrasToRemove > 0 ? $"{plan.ExtrasToRemove} earlier unscheduled plays will be taken back (now scheduled, or no longer in the file)" : "",
            $"{plan.Unmatched.Count} not music or unknown (liners, \"HR\" and the like; left alone)",
        };
        var manual = plan.SkippedManual.Count();
        if (manual > 0) lines.Add($"{manual} set by hand earlier (left as they are)");
        return lines;
    }

    /// <summary>Returns true when the person chose Apply.</summary>
    public static async Task<bool> ShowAsync(ReconcilePlan plan, string path)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return false;
        bool apply = false;
        var dlg = new Window { Title = "Reconcile with as-played", Width = 820, Height = 640, MinWidth = 560, MinHeight = 380, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var muted = Converters.HexBrushConverter.Brush(Converters.Ink.Muted);
        var warn = Converters.HexBrushConverter.Brush(Converters.Ink.Warn);
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = $"{plan.Tenant.StationName}, {plan.Date:yyyy-MM-dd}: {plan.RowCount} lines in {Path.GetFileName(path)}", FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        foreach (var line in Summary(plan).Where(l => l.Length > 0)) body.Children.Add(new TextBlock { Text = line, FontSize = 13 });
        var suspicious = plan.Suspicious;
        if (suspicious is not null)
            body.Children.Add(new TextBlock { Text = "Check before applying: " + suspicious, Foreground = Converters.HexBrushConverter.Brush(Converters.Ink.Danger), FontSize = 13, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        if (plan.IsPartial) body.Children.Add(new TextBlock { Text = plan.CoverageNote, Foreground = warn, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        if (plan.Problems.Count > 0)
            body.Children.Add(new TextBlock { Text = $"{plan.Problems.Count} line{(plan.Problems.Count == 1 ? "" : "s")} could not be read and {(plan.Problems.Count == 1 ? "was" : "were")} skipped (first: {plan.Problems[0]})", Foreground = warn, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = "The log as scheduled is not changed; plays that did not air stop counting against the songs.", Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap });

        var changes = plan.Items.Where(i => i.Differs).OrderBy(i => i.Scheduled).ToList();
        body.Children.Add(new TextBlock { Text = changes.Count == 0 ? "NOTHING TO CHANGE" : "CHANGES", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = muted, Margin = new Thickness(0, 10, 0, 0) });
        if (changes.Count > 0)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,2*,80,110"), RowSpacing = 3 };
            void Cell(int row, int col, string text, bool head = false, IBrush? brush = null)
            {
                var tb = new TextBlock { Text = text, FontSize = head ? 10 : 12, FontWeight = head ? FontWeight.SemiBold : FontWeight.Normal, Margin = new Thickness(0, 0, 10, 0), TextTrimming = TextTrimming.CharacterEllipsis };
                if (head) tb.Foreground = muted; else if (brush is not null) tb.Foreground = brush;
                Grid.SetRow(tb, row); Grid.SetColumn(tb, col); grid.Children.Add(tb);
            }
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Cell(0, 0, "SONG", true); Cell(0, 1, "ARTIST", true); Cell(0, 2, "SCHEDULED", true); Cell(0, 3, "AIRED", true);
            int r = 1;
            foreach (var i in changes)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Cell(r, 0, i.Title); Cell(r, 1, i.Artist, brush: muted);
                Cell(r, 2, i.Scheduled.ToString("HH:mm:ss"));
                if (i.Kind == PlanKind.Missed) Cell(r, 3, "did not air", brush: Converters.HexBrushConverter.Brush(Converters.Ink.Danger));
                else Cell(r, 3, i.Aired!.Value.ToString("HH:mm:ss"));
                r++;
            }
            body.Children.Add(grid);
        }
        void Section(string heading, List<AiredNotScheduled> list, bool warn)
        {
            if (list.Count == 0) return;
            body.Children.Add(new TextBlock { Text = heading, FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = muted, Margin = new Thickness(0, 10, 0, 0) });
            foreach (var a in list.Take(MaxListed))
                body.Children.Add(new TextBlock
                {
                    Text = $"{a.Row.Time:HH:mm:ss}   {a.Title}" + (a.Artist.Length > 0 ? " - " + a.Artist : "") + (a.Reason is not null ? $"   ({a.Reason})" : a.AlreadyRecorded ? "   (already recorded)" : ""),
                    FontSize = 12, Foreground = warn ? Converters.HexBrushConverter.Brush(Converters.Ink.Warn) : null,
                });
            if (list.Count > MaxListed) body.Children.Add(new TextBlock { Text = $"… and {list.Count - MaxListed} more", Foreground = muted, FontSize = 12 });
        }
        Section("AIRED BUT NOT SCHEDULED — WILL BE RECORDED AS PLAYS", plan.AiredNotScheduled.Where(a => a.Recordable).ToList(), false);
        Section("AIRED BUT NOT SCHEDULED — WILL NOT BE RECORDED (ambiguous / loose match / too old)", plan.AiredNotScheduled.Where(a => !a.Recordable).ToList(), true);

        var uncertain = plan.Uncertain.OrderBy(i => i.Scheduled).ToList();
        if (uncertain.Count > 0 && plan.NothingMatches)
            body.Children.Add(new TextBlock { Text = $"{uncertain.Count} scheduled songs could not be checked", Foreground = muted, FontSize = 12, Margin = new Thickness(0, 10, 0, 0) });
        else if (uncertain.Count > 0)
        {
            body.Children.Add(new TextBlock { Text = "UNCERTAIN (left as they are: the file cannot say whether they aired)", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = muted, Margin = new Thickness(0, 10, 0, 0) });
            foreach (var u in uncertain.Take(MaxListed))
                body.Children.Add(new TextBlock { Text = $"{u.Scheduled:HH:mm:ss}   {u.Title}" + (u.Artist.Length > 0 ? " - " + u.Artist : "") + "   (" + u.Note + ")", FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (uncertain.Count > MaxListed) body.Children.Add(new TextBlock { Text = $"… and {uncertain.Count - MaxListed} more", Foreground = muted, FontSize = 12 });
        }
        var sure = new CheckBox { Content = "I have checked the file and its settings: apply anyway", IsVisible = suspicious is not null, Foreground = Converters.HexBrushConverter.Brush(Converters.Ink.Danger) };
        var ok = new Button { Content = plan.ChangeCount == 0 ? "Nothing to apply" : suspicious is null ? "Apply" : "Apply anyway", Classes = { "primary" }, MinWidth = 90, IsEnabled = plan.ChangeCount > 0 && suspicious is null };
        sure.IsCheckedChanged += (_, _) => ok.IsEnabled = plan.ChangeCount > 0 && sure.IsChecked == true;
        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        ok.Click += (_, _) => { apply = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 10, 0, 0), Children = { sure, cancel, ok } };
        var root = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        dlg.Content = root;
        await dlg.ShowDialog(owner);
        return apply;
    }
}
