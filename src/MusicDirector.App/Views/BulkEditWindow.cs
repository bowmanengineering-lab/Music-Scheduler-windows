using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.App.ViewModels;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.App.Views;

/// <summary>"Edit Fields — N song(s)": a song card with every editable field. Tick the box in front of a field to change it on
/// all the selected songs; fields left unticked are not touched.</summary>
public sealed class BulkEditWindow : Window
{
    private sealed record FieldRow(CheckBox Use, Action<LibraryService.BulkFields> Apply);

    private readonly List<FieldRow> _rows = new();
    private readonly TextBlock _err = new() { Foreground = Brushes.IndianRed, FontSize = 12, IsVisible = false, TextWrapping = TextWrapping.Wrap };

    public BulkEditWindow(int count, IReadOnlyList<Category> categories, IEnumerable<string> artistNames)
    {
        Title = $"Edit Fields — {count} song{(count == 1 ? "" : "s")}";
        Width = 600; Height = 700; MinHeight = 420; CanResize = true; WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var form = new StackPanel { Spacing = 6, Margin = new Thickness(20, 12, 20, 12) };

        // ── identity ──
        Section(form, "Song");
        var find = new TextBox { Watermark = "Find…" }; var replace = new TextBox { Watermark = "Replace with…" };
        Add(form, "Title — find & replace", Pair(find, replace), f => { f.TitleFind = find.Text ?? ""; f.TitleReplace = replace.Text ?? ""; });
        var artist = new AutoCompleteBox { Watermark = "Artist name…", ItemsSource = artistNames.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList(), FilterMode = AutoCompleteFilterMode.Contains, MinimumPrefixLength = 1 };
        Add(form, "Artist", artist, f => f.ArtistName = artist.Text ?? "");
        var secondary = Text("existing artist names, separated by ; (or commas) — replaces each song's secondary artists; blank clears them");
        Add(form, "Secondary artists (duets)", secondary, f => f.SecondaryArtistNames = SplitNames(secondary.Text));
        var cat = new ComboBox { ItemsSource = categories.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        cat.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Category>((c, _) => new TextBlock { Text = c is null ? "" : $"{c.Name} ({c.ShortCode})" });
        Add(form, "Category", cat, f => f.CategoryId = (cat.SelectedItem as Category)?.Id);
        var album = Text(); Add(form, "Album", album, f => f.Album = album.Text ?? "");
        var genre = Text(); Add(form, "Genre", genre, f => f.Genre = genre.Text ?? "");
        var year = Num(0, 2100); Add(form, "Release year (0 = none)", year, f => f.ReleaseYear = Int(year));
        var decade = Text(); Add(form, "Decade (e.g. 1980s)", decade, f => f.Decade = decade.Text ?? "");
        var language = Text(); Add(form, "Language", language, f => f.Language = language.Text ?? "");

        // ── sound ──
        Section(form, "Sound");
        var tempo = Combo(SongEditViewModel.Tempos); Add(form, "Tempo", tempo, f => f.Tempo = tempo.SelectedItem as string);
        var bpm = Num(0, 300); Add(form, "BPM (0 = unknown)", bpm, f => f.Bpm = Int(bpm));
        var energy = Num(1, 10, 5); Add(form, "Energy (1–10)", energy, f => f.Energy = Int(energy));
        var mood = Combo(SongEditViewModel.Moods); Add(form, "Mood", mood, f => f.Mood = mood.SelectedItem as string);
        var gender = Combo(SongEditViewModel.Genders); Add(form, "Gender", gender, f => f.Gender = gender.SelectedItem as string ?? "");
        var musicalKey = Combo(SongEditViewModel.Keys); Add(form, "Musical key", musicalKey, f => f.Key = musicalKey.SelectedItem as string ?? "");

        // ── scheduling ──
        Section(form, "Scheduling");
        var active = new CheckBox { Content = "Active (the scheduler may use it)", IsChecked = true };
        Add(form, "Active", active, f => f.IsActive = active.IsChecked == true);
        var holdback = new CheckBox { Content = "Holdback (kept out of normal rotation)" };
        Add(form, "Holdback", holdback, f => f.IsHoldback = holdback.IsChecked == true);
        var maxPlays = Num(0, 99); Add(form, "Max plays per day (0 = no limit)", maxPlays, f => f.MaxPlaysPerDay = Int(maxPlays));
        var minRest = Num(0, 100000); Add(form, "Minimum rest minutes (0 = category default)", minRest, f => f.MinRestMinutes = Int(minRest));
        var priority = Num(0, 100); Add(form, "Priority override", priority, f => f.PriorityOverride = Int(priority));
        var automation = Text(); Add(form, "Automation category", automation, f => f.AutomationCategory = automation.Text ?? "");

        // ── words ──
        Section(form, "Keywords and notes");
        var keywords = Text("comma separated — replaces each song's keywords"); Add(form, "Keywords", keywords, f => f.Keywords = Split(keywords.Text));
        var codes = Text("comma separated — replaces each song's sound codes"); Add(form, "Sound codes", codes, f => f.SoundCodes = Split(codes.Text));
        var notes = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64 };
        Add(form, "Notes", notes, f => f.Notes = notes.Text ?? "");

        var apply = new Button { Content = $"Apply to {count} song{(count == 1 ? "" : "s")}", Classes = { "primary" }, MinWidth = 120 };
        var cancel = new Button { Content = "Cancel", MinWidth = 80 };
        var none = new Button { Content = "Untick all", MinWidth = 80 };
        none.Click += (_, _) => { foreach (var r in _rows) r.Use.IsChecked = false; };
        cancel.Click += (_, _) => Close(null);
        apply.Click += (_, _) =>
        {
            var f = new LibraryService.BulkFields();
            foreach (var r in _rows.Where(r => r.Use.IsChecked == true))
            {
                try { r.Apply(f); } catch (Exception e) { Fail(e.Message); return; }
            }
            if (f.IsEmpty) { Fail("Tick the box in front of each field you want to change."); return; }
            if (f.TitleFind is { Length: 0 }) { Fail("Enter the text to find in the titles."); return; }
            if (f.ArtistName is { } an && an.Trim().Length == 0) { Fail("Enter the artist name."); return; }
            Close(f);
        };

        Content = new DockPanel
        {
            Children =
            {
                Dock(new StackPanel
                {
                    Margin = new Thickness(20, 8, 20, 14), Spacing = 8,
                    Children =
                    {
                        _err,
                        new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { none, cancel, apply } },
                    },
                }, Avalonia.Controls.Dock.Bottom),
                Dock(new TextBlock { Text = "Tick the fields you want to change. Every selected song gets the value you enter; unticked fields stay as they are.", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.Gray, Margin = new Thickness(20, 14, 20, 0) }, Avalonia.Controls.Dock.Top),
                new ScrollViewer { Content = form, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto },
            },
        };
    }

    private void Fail(string message) { _err.Text = message; _err.IsVisible = true; }

    private void Add(Panel form, string label, Control editor, Action<LibraryService.BulkFields> apply)
    {
        var use = new CheckBox { Content = label, VerticalAlignment = VerticalAlignment.Center };
        editor.IsEnabled = false;
        editor.VerticalAlignment = VerticalAlignment.Center;
        use.IsCheckedChanged += (_, _) => { editor.IsEnabled = use.IsChecked == true; _err.IsVisible = false; };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*"), Margin = new Thickness(0, 1) };
        grid.Children.Add(use);
        Grid.SetColumn(editor, 1); grid.Children.Add(editor);
        form.Children.Add(grid);
        _rows.Add(new FieldRow(use, apply));
    }

    private static void Section(Panel form, string title) =>
        form.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 2) });

    private static TextBox Text(string? watermark = null) => new() { Watermark = watermark };

    private static NumericUpDown Num(int min, int max, int value = 0) => new() { Minimum = min, Maximum = max, Value = value, FormatString = "0", Increment = 1, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 140 };

    private static int Int(NumericUpDown n) => (int)Math.Round(n.Value ?? 0);

    private static ComboBox Combo(IEnumerable<string> items)
    {
        var list = items.ToList();
        return new ComboBox { ItemsSource = list, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    }

    private static Control Pair(Control a, Control b)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,*") };
        g.Children.Add(a); Grid.SetColumn(b, 2); g.Children.Add(b);
        return g;
    }

    /// <summary>Artist names: split on ; when there is one (so "Earth, Wind & Fire" survives), else on commas.</summary>
    private static List<string> SplitNames(string? s) =>
        (s ?? "").Split((s ?? "").Contains(';') ? ';' : ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> Split(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static T Dock<T>(T c, Dock d) where T : Control { DockPanel.SetDock(c, d); return c; }
}
