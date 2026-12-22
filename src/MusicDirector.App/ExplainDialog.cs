using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Scheduler;

namespace MusicDirector.App;

/// <summary>"Why this song": the pool the slot was filled from, the rules the pick had to relax, and the best other candidates with the reason each lost.</summary>
public static class ExplainDialog
{
    private static string ScoreText(double s) => s >= Audit.NeverPlayedScore ? "∞" : s.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

    public static string Describe(ExplainResult r)
    {
        var lines = new List<string>
        {
            $"Category {r.Category ?? "—"}: {r.PoolSize} songs in the pool, {r.PoolPassingHard} pass every hard rule, {r.PoolPassingAll} pass every rule.",
        };
        lines.AddRange(r.Notes);
        if (r.Chosen is not null)
        {
            lines.Add($"Chosen: rotation score {(r.ChosenScore is double sc ? (sc >= Audit.NeverPlayedScore ? "∞ (never played)" : ScoreText(sc)) : "—")}. "
                + (r.ChosenViolations.Count == 0 ? "Breaks no rules." : "Rules relaxed to place it: " + string.Join(", ", r.ChosenViolations.Select(v => $"{(v.Label.Length > 0 ? v.Label : v.RuleName)} ({v.Severity})")) + "."));
        }
        return string.Join("\n", lines);
    }

    public static async Task ShowAsync(string title, ExplainResult r)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var dlg = new Window { Title = "Why this song", Width = 780, Height = 560, MinWidth = 520, MinHeight = 320, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var muted = Converters.HexBrushConverter.Brush(Converters.Ink.Muted);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = Describe(r), TextWrapping = TextWrapping.Wrap, FontSize = 13 });
        body.Children.Add(new TextBlock { Text = "OTHER CANDIDATES, BEST FIRST", FontSize = 10, FontWeight = FontWeight.SemiBold, Foreground = muted, Margin = new Thickness(0, 8, 0, 0) });
        if (r.Alternatives.Count == 0) body.Children.Add(new TextBlock { Text = "No other candidates.", Foreground = muted });
        else
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3*,60,4*"), RowSpacing = 4 };
            void Cell(int row, int col, string text, bool head = false)
            {
                var tb = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = head ? 10 : 12, FontWeight = head ? FontWeight.SemiBold : FontWeight.Normal, Margin = new Thickness(0, 0, 10, 0) };
                if (head) tb.Foreground = muted;
                Grid.SetRow(tb, row); Grid.SetColumn(tb, col); grid.Children.Add(tb);
            }
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            Cell(0, 0, "SONG", true); Cell(0, 1, "SCORE", true); Cell(0, 2, "WHY IT WAS NOT USED", true);
            int i = 1;
            foreach (var a in r.Alternatives)
            {
                grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Cell(i, 0, a.Song.Title + (string.IsNullOrEmpty(a.Artist) ? "" : " — " + a.Artist));
                Cell(i, 1, ScoreText(a.RotationScore));
                Cell(i, 2, a.WhyNot);
                i++;
            }
            body.Children.Add(grid);
        }
        body.Children.Add(new TextBlock { Text = "Re-checked against the day as it stands now. It can differ from what the scheduler saw while it was still filling the day.", FontSize = 11, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
        var close = new Button { Content = "Close", MinWidth = 90, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => dlg.Close();
        dlg.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) dlg.Close(); };
        var root = new DockPanel { Margin = new Thickness(18) };
        DockPanel.SetDock(close, Dock.Bottom);
        close.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(close);
        root.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        dlg.Content = root;
        await dlg.ShowDialog(owner);
    }
}
