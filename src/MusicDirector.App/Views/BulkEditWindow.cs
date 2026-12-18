using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MusicDirector.App.Views;

/// <summary>"Edit Fields — N song(s)": set the artist and/or find-and-replace in titles.</summary>
public sealed class BulkEditWindow : Window
{
    public sealed record Result(string? ArtistName, string? TitleFind, string? TitleReplace);

    public BulkEditWindow(int count)
    {
        Title = $"Edit Fields — {count} song{(count == 1 ? "" : "s")}";
        Width = 480; SizeToContent = SizeToContent.Height; CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var artist = new TextBox { Watermark = "Artist name…" };
        var find = new TextBox { Watermark = "Find…" };
        var replace = new TextBox { Watermark = "Replace with…" };
        var err = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, IsVisible = false };
        var apply = new Button { Content = "Apply", Classes = { "primary" }, MinWidth = 80 };
        var cancel = new Button { Content = "Cancel", MinWidth = 80 };
        cancel.Click += (_, _) => Close(null);
        apply.Click += (_, _) =>
        {
            var a = artist.Text?.Trim() ?? ""; var f = find.Text ?? ""; var r = replace.Text ?? "";
            if (f.Length == 0 && r.Length > 0) { err.Text = "Enter the text to find in the titles."; err.IsVisible = true; return; }
            if (a.Length == 0 && f.Length == 0) { Close(null); return; }
            Close(new Result(a.Length > 0 ? a : null, f.Length > 0 ? f : null, f.Length > 0 ? r : null));
        };
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Set Artist (leave blank to skip)", FontSize = 11, Foreground = Brushes.Gray }, artist,
                new TextBlock { Text = "Title — Find & Replace", FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 8, 0, 0) },
                new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*"), Children = { find, WithCol(replace, 2) } },
                new TextBlock { Text = "Leave Find blank to skip title changes.", FontSize = 11, Foreground = Brushes.Gray },
                err,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 8, 0, 0), Children = { cancel, apply } },
            },
        };
    }

    private static Control WithCol(Control c, int col) { Grid.SetColumn(c, col); return c; }
}
