using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Models;

namespace MusicDirector.App.Views;

/// <summary>The Event Flyout: search and filter active events, pick one for a clock position.</summary>
public sealed class EventPickerWindow : Window
{
    private static readonly (string Value, string Label)[] TypeFilters = { ("", "All Types"), ("liner", "Liner"), ("jingle", "Jingle"), ("sweeper", "Sweeper"), ("faai", "FAAI"), ("spot", "Spot"), ("news", "News"), ("promo", "Promo"), ("note", "Note"), ("spot_break", "Spot Break") };

    public EventPickerWindow(List<Event> events, string initialType)
    {
        Title = "Events"; Width = 420; Height = 560; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var search = new TextBox { Watermark = "Search…" };
        var type = new ComboBox { ItemsSource = TypeFilters.Select(t => t.Label).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(TypeFilters, t => t.Value == initialType)), MinWidth = 140 };
        var list = new ListBox { Background = Brushes.Transparent };
        var empty = new TextBlock { Text = "No events match", Foreground = Brushes.Gray, IsVisible = false, Margin = new Thickness(8) };
        void Refresh()
        {
            var q = (search.Text ?? "").Trim().ToLowerInvariant();
            var tv = TypeFilters[Math.Max(0, type.SelectedIndex)].Value;
            var rows = events.Where(e => tv.Length == 0 || e.EventType == tv)
                .Where(e => q.Length == 0 || e.EventId.ToLowerInvariant().Contains(q) || e.Title.ToLowerInvariant().Contains(q) || e.Content.ToLowerInvariant().Contains(q)).ToList();
            list.ItemsSource = rows;
            empty.IsVisible = rows.Count == 0;
        }
        // Avalonia builds the row with a null item while it recycles rows (the list was refilled or scrolled): that must give an empty row, not a crash
        list.ItemTemplate = new FuncDataTemplate<Event>((e, _) => e is null ? new Panel() : new DockPanel
        {
            Margin = new Thickness(2),
            Children =
            {
                Dock(new TextBlock { Text = Converters.Fmt.Ms(e.DurationMs), FontFamily = new FontFamily("Consolas"), Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center }, Avalonia.Controls.Dock.Right),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
                {
                    new TextBlock { Text = e.EventId, FontFamily = new FontFamily("Consolas"), Foreground = new SolidColorBrush(Color.Parse("#4f8ef7")), Width = 70, VerticalAlignment = VerticalAlignment.Center },
                    new Border { Background = new SolidColorBrush(Color.Parse("#2c3039")), CornerRadius = new CornerRadius(3), Padding = new Thickness(5, 1), Child = new TextBlock { Text = e.EventType, FontSize = 10 }, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = e.Title, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, [ToolTip.TipProperty] = e.Content },
                } },
            },
        });
        search.TextChanged += (_, _) => Refresh();
        type.SelectionChanged += (_, _) => Refresh();
        list.DoubleTapped += (_, _) => { if (list.SelectedItem is Event ev) Close(ev); };
        var pick = new Button { Content = "Select", Classes = { "primary" }, MinWidth = 80 };
        pick.Click += (_, _) => { if (list.SelectedItem is Event ev) Close(ev); };
        var cancel = new Button { Content = "Cancel", MinWidth = 80 };
        cancel.Click += (_, _) => Close(null);
        Content = new DockPanel
        {
            Margin = new Thickness(12),
            Children =
            {
                Dock(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8), Children = { search, type } }, Avalonia.Controls.Dock.Top),
                Dock(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 8, 0, 0), Children = { cancel, pick } }, Avalonia.Controls.Dock.Bottom),
                Dock(empty, Avalonia.Controls.Dock.Top),
                new ScrollViewer { Content = list },
            },
        };
        search.Width = 220;
        Refresh();
    }

    private static Control Dock(Control c, Dock d) { DockPanel.SetDock(c, d); return c; }
}
