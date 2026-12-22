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

    /// <summary>The value every selected song shares, or default when they differ (then the box starts empty).</summary>
    private static T? Common<T>(IReadOnlyList<Song>? songs, Func<Song, T> get)
    {
        if (songs is null || songs.Count == 0) return default;
        var first = get(songs[0]);
        return songs.All(x => EqualityComparer<T>.Default.Equals(get(x), first)) ? first : default;
    }

    /// <summary>The shared number, or null (shown as "(mixed)") when the songs differ or it is outside what the box can hold.</summary>
    private static int? SharedNum(IReadOnlyList<Song>? songs, Func<Song, int> get, int min, int max)
    {
        if (songs is null || songs.Count == 0) return null;
        var v = get(songs[0]);
        return v >= min && v <= max && songs.All(x => get(x) == v) ? v : null;
    }

    /// <summary>A list every song has in common (any order), shown comma-separated; blank when they differ or a name would not survive being split on commas.</summary>
    private static string SharedList(IReadOnlyList<Song>? songs, Func<Song, List<string>> get)
    {
        if (songs is null || songs.Count == 0) return "";
        string Key(List<string> l) => l.Any(n => n.Contains(',') || n.Contains(';')) || l.Select(n => n.ToLowerInvariant()).Distinct().Count() != l.Count
            ? "\u0001" + Guid.NewGuid() : string.Join("\u001f", l.OrderBy(n => n, StringComparer.Ordinal));
        var first = Key(get(songs[0]));
        return songs.All(x => Key(get(x)) == first) ? string.Join(", ", get(songs[0])) : "";
    }

    /// <param name="selected">The songs being edited: a field they all agree on is filled in, so only the correction has to be typed.</param>
    public BulkEditWindow(int count, IReadOnlyList<Category> categories, IEnumerable<string> artistNames,
                          IReadOnlyList<Song>? selected = null, IReadOnlyDictionary<string, string>? artistById = null)
    {
        Title = $"Edit Fields — {count} song{(count == 1 ? "" : "s")}";
        Width = 600; Height = 700; MinHeight = 420; CanResize = true; WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var form = new StackPanel { Spacing = 6, Margin = new Thickness(20, 12, 20, 12) };

        // ── identity ──
        Section(form, "Song");
        var find = new TextBox { Watermark = "Find…" }; var replace = new TextBox { Watermark = "Replace with…" };
        Add(form, "Title — find & replace", Pair(find, replace), f => { f.TitleFind = find.Text ?? ""; f.TitleReplace = replace.Text ?? ""; });
        var artist = new AutoCompleteBox { Text = Common(selected, x => x.Artist?.Name ?? ""), Watermark = "Artist name…", ItemsSource = artistNames.OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList(), FilterMode = AutoCompleteFilterMode.Contains, MinimumPrefixLength = 1 };
        Add(form, "Artist", artist, f => f.ArtistName = artist.Text ?? "");
        var secondary = Text("existing artist names, separated by ; (or commas) — replaces each song's secondary artists; blank clears them");
        secondary.Text = Common(selected, x => x.SecondaryArtistIds.Any(id => artistById is null || !artistById.ContainsKey(id))
            ? "\u0001" + x.Id   // an artist we cannot name: never show half a list that Apply would then write
            : string.Join("; ", x.SecondaryArtistIds.Select(id => artistById![id]))) is { } sharedSecondary && !sharedSecondary.StartsWith('\u0001')
            ? (sharedSecondary.Contains(',') ? sharedSecondary + "; " : sharedSecondary) : "";
        Add(form, "Secondary artists (duets)", secondary, f => f.SecondaryArtistNames = SplitNames(secondary.Text));
        var catList = categories.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        var cat = new ComboBox { ItemsSource = catList, HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
        if (selected is { Count: > 0 })
        {
            if (Common(selected, x => x.CategoryId) is { Length: > 0 } sharedCat && catList.FirstOrDefault(c => c.Id == sharedCat) is { } sharedCategory) cat.SelectedItem = sharedCategory;
            else { cat.SelectedIndex = -1; cat.PlaceholderText = "(mixed)"; }
        }
        cat.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<Category>((c, _) => new TextBlock { Text = c is null ? "" : $"{c.Name} ({c.ShortCode})" });
        Add(form, "Category", cat, f => f.CategoryId = (cat.SelectedItem as Category)?.Id);
        var album = Text(); album.Text = Common(selected, x => x.Album); Add(form, "Album", album, f => f.Album = album.Text ?? "");
        var genre = Text(); genre.Text = Common(selected, x => x.Genre); Add(form, "Genre", genre, f => f.Genre = genre.Text ?? "");
        var year = Num(0, 2100, SharedNum(selected, x => x.ReleaseYear, 0, 2100)); Add(form, "Release year (0 = none)", year, f => f.ReleaseYear = Int(year));
        var decade = Text(); decade.Text = Common(selected, x => x.Decade); Add(form, "Decade (e.g. 1980s)", decade, f => f.Decade = decade.Text ?? "");
        var language = Text(); language.Text = Common(selected, x => x.Language); Add(form, "Language", language, f => f.Language = language.Text ?? "");

        // ── sound ──
        Section(form, "Sound");
        var tempo = Combo(SongEditViewModel.Tempos, Common(selected, x => x.Tempo), selected is { Count: > 0 }); Add(form, "Tempo", tempo, f => f.Tempo = tempo.SelectedItem as string);
        var bpm = Num(0, 300, SharedNum(selected, x => x.Bpm, 0, 300)); Add(form, "BPM (0 = unknown)", bpm, f => f.Bpm = Int(bpm));
        var energy = Num(1, 10, selected is { Count: > 0 } ? SharedNum(selected, x => x.Energy, 1, 10) : 5); Add(form, "Energy (1–10)", energy, f => f.Energy = Int(energy));
        var mood = Combo(SongEditViewModel.Moods, Common(selected, x => x.Mood), selected is { Count: > 0 }); Add(form, "Mood", mood, f => f.Mood = mood.SelectedItem as string);
        var gender = Combo(SongEditViewModel.Genders, Common(selected, x => x.Gender), selected is { Count: > 0 }); Add(form, "Gender", gender, f => f.Gender = gender.SelectedItem as string ?? "");
        var musicalKey = Combo(SongEditViewModel.Keys, Common(selected, x => x.Key), selected is { Count: > 0 }); Add(form, "Musical key", musicalKey, f => f.Key = musicalKey.SelectedItem as string ?? "");

        // ── scheduling ──
        Section(form, "Scheduling");
        var active = new CheckBox { Content = "Active (the scheduler may use it)", IsChecked = selected is { Count: > 0 } ? selected.Any(x => x.IsActive) : true };
        Add(form, "Active", active, f => f.IsActive = active.IsChecked == true);
        var holdback = new CheckBox { Content = "Holdback (kept out of normal rotation)", IsChecked = selected is { Count: > 0 } && selected.All(x => x.IsHoldback) };
        Add(form, "Holdback", holdback, f => f.IsHoldback = holdback.IsChecked == true);
        var maxPlays = Num(0, 99, SharedNum(selected, x => x.MaxPlaysPerDay, 0, 99)); Add(form, "Max plays per day (0 = no limit)", maxPlays, f => f.MaxPlaysPerDay = Int(maxPlays));
        var minRest = Num(0, 100000, SharedNum(selected, x => x.MinRestMinutes, 0, 100000)); Add(form, "Minimum rest minutes (0 = category default)", minRest, f => f.MinRestMinutes = Int(minRest));
        var priority = Num(0, 100, SharedNum(selected, x => x.PriorityOverride, 0, 100)); Add(form, "Priority override", priority, f => f.PriorityOverride = Int(priority));
        var automation = Text(); automation.Text = Common(selected, x => x.AutomationCategory); Add(form, "Automation category", automation, f => f.AutomationCategory = automation.Text ?? "");

        // ── words ──
        Section(form, "Keywords and notes");
        var keywords = Text("comma separated — replaces each song's keywords"); keywords.Text = SharedList(selected, x => x.Keywords); Add(form, "Keywords", keywords, f => f.Keywords = Split(keywords.Text));
        var codes = Text("comma separated — replaces each song's sound codes"); codes.Text = SharedList(selected, x => x.SoundCodes); Add(form, "Sound codes", codes, f => f.SoundCodes = Split(codes.Text));
        var notes = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 64, Text = Common(selected, x => x.Notes) };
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
        var typed = editor is TextBox || editor is AutoCompleteBox;
        editor.IsEnabled = typed;
        editor.VerticalAlignment = VerticalAlignment.Center;
        use.IsCheckedChanged += (_, _) => { editor.IsEnabled = typed || use.IsChecked == true; _err.IsVisible = false; };
        // typing in a box ticks its field (a value filled in for you does not: only your own edit counts)
        var seed = (editor as TextBox)?.Text ?? (editor as AutoCompleteBox)?.Text ?? "";
        var autoTicked = false;
        void Typed(string? now, bool focused)
        {
            if (!focused) return;
            if (!string.Equals(now ?? "", seed, StringComparison.Ordinal)) { if (use.IsChecked != true) { use.IsChecked = true; autoTicked = true; } }
            else if (autoTicked) { use.IsChecked = false; autoTicked = false; }   // typed back to what it was: nothing to change
        }
        use.IsCheckedChanged += (_, _) => { if (use.IsChecked != true) autoTicked = false; };
        if (editor is TextBox tb) tb.TextChanged += (_, _) => Typed(tb.Text, tb.IsKeyboardFocusWithin);
        if (editor is AutoCompleteBox ac) ac.TextChanged += (_, _) => Typed(ac.Text, ac.IsKeyboardFocusWithin);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("210,*"), Margin = new Thickness(0, 1) };
        grid.Children.Add(use);
        Grid.SetColumn(editor, 1); grid.Children.Add(editor);
        form.Children.Add(grid);
        _rows.Add(new FieldRow(use, apply));
    }

    private static void Section(Panel form, string title) =>
        form.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 2) });

    private static TextBox Text(string? watermark = null) => new() { Watermark = watermark };

    private static NumericUpDown Num(int min, int max, int? value = 0) => new() { Minimum = min, Maximum = max, Value = value, Watermark = "(mixed)", FormatString = "0", Increment = 1, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 140 };

    private static int Int(NumericUpDown n) => n.Value is { } v ? (int)Math.Round(v) : throw new InvalidOperationException("Enter a number in each numeric field you ticked (the songs have different values).");

    private static ComboBox Combo(IEnumerable<string> items, string? shared = null, bool mixed = false)
    {
        var list = items.ToList();
        var box = new ComboBox { ItemsSource = list, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (shared is not null && list.Contains(shared)) box.SelectedItem = shared;
        else if (mixed) { box.SelectedIndex = -1; box.PlaceholderText = "(mixed)"; }
        return box;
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
