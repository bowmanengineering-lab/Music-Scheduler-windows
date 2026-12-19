using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Models;

namespace MusicDirector.App.Views;

/// <summary>"New category": name, a code of up to three letters and a colour; the songs that were selected go into it.</summary>
public sealed class NewCategoryWindow : Window
{
    private static readonly string[] Swatches = { "#4f8ef7", "#3dbf7d", "#e0a43c", "#e05c5c", "#8e44ad", "#16a085", "#d35400", "#7f8c8d" };

    public NewCategoryWindow(int songCount, IReadOnlyList<Category> existing, string name0 = "", string code0 = "")
    {
        Title = "New category";
        Width = 440; SizeToContent = SizeToContent.Height; CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var name = new TextBox { Watermark = "e.g. Gold Rock", Text = name0 };
        var code = new TextBox { Watermark = "e.g. GLD", MaxLength = 3, Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Text = code0 };
        var colour = Swatches[0];
        var preview = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.Parse(colour)), VerticalAlignment = VerticalAlignment.Center };
        var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var hex in Swatches)
        {
            var b = new Button { Width = 26, Height = 26, Padding = new Thickness(0), Background = new SolidColorBrush(Color.Parse(hex)) };
            b.Click += (_, _) => { colour = hex; preview.Background = new SolidColorBrush(Color.Parse(hex)); };
            swatchRow.Children.Add(b);
        }
        var err = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, IsVisible = false, TextWrapping = TextWrapping.Wrap };
        var create = new Button { Content = $"Create and assign {songCount} song{(songCount == 1 ? "" : "s")}", Classes = { "primary" }, MinWidth = 120 };
        var cancel = new Button { Content = "Cancel", MinWidth = 80 };
        cancel.Click += (_, _) => Close(null);
        create.Click += (_, _) =>
        {
            var n = (name.Text ?? "").Trim(); var c = (code.Text ?? "").Trim().ToUpperInvariant();
            string? problem = n.Length == 0 ? "Enter a name for the category."
                : c.Length == 0 ? "Enter a code of up to three letters."
                : c == "??" || !c.All(char.IsLetterOrDigit) ? "The code can only use letters and digits (?? is reserved for uncategorized songs)."
                : existing.Any(x => string.Equals(x.ShortCode, c, StringComparison.OrdinalIgnoreCase)) ? $"The code {c} is already used by another category."
                : existing.Any(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase)) ? "A category with that name already exists." : null;
            if (problem is not null) { err.Text = problem; err.IsVisible = true; return; }
            Close(new Category
            {
                Id = Guid.NewGuid().ToString(), Name = n, ShortCode = c, Color = colour, CategoryTypeValue = CategoryType.Music,
                SchedulingOrder = (existing.Count == 0 ? 0 : existing.Max(x => x.SchedulingOrder)) + 1,
            });
        };
        Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Name", FontSize = 11, Foreground = Brushes.Gray }, name,
                new TextBlock { Text = "Code (up to 3 letters)", FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 6, 0, 0) }, code,
                new TextBlock { Text = "Colour", FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 6, 0, 0) },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { preview, swatchRow } },
                new TextBlock { Text = "Songs given a category are made active.", FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 6, 0, 0) },
                err,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 8, 0, 0), Children = { cancel, create } },
            },
        };
    }
}
