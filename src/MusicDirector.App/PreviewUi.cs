using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>One line of the preview list: a differing field, or a file that could not be checked.</summary>
public sealed record PreviewRow(string Song, string Field, string FileSays, string LibrarySays);

public static class PreviewRowBuilder
{
    /// <summary>The preview as list rows (differences first, then the files that could not be checked), at most <paramref name="max"/> of them.</summary>
    public static List<PreviewRow> Flatten(ChunkPreview p, int max = 2000, bool conflictsOnly = false)
    {
        var rows = new List<PreviewRow>();
        foreach (var d in p.Differences.OrderByDescending(x => x.Fields.Any(f => f.IsConflict)))
        {
            foreach (var f in d.Fields.Where(f => !conflictsOnly || f.IsConflict).OrderByDescending(f => f.IsConflict)) { if (rows.Count >= max) return rows; rows.Add(new PreviewRow(d.Title + "  (" + d.Kind + ")", (f.IsConflict ? "CONFLICT: " : "") + f.Field, f.FileSays, f.LibrarySays)); }
            if (!conflictsOnly) foreach (var n in d.Notes ?? new()) { if (rows.Count >= max) return rows; rows.Add(new PreviewRow(d.Title + "  (" + d.Kind + ")", "note", n, "")); }
        }
        if (!conflictsOnly) foreach (var u in p.Unreadable) { if (rows.Count >= max) return rows; rows.Add(new PreviewRow(u.Title, "not checked", u.Reason, "")); }
        return rows;
    }

    /// <summary>What is wrong, in bulk: how many files per kind of difference ("WAV chunks: Artist differs 412 files"), biggest first, then the unreadable ones by reason.</summary>
    public static List<string> Summarize(ChunkPreview p)
    {
        var lines = new List<string>();
        var all = p.Differences.SelectMany(d => d.Fields.Select(f => (d.Kind, f.Field, Conflict: f.IsConflict, d.SongId))).ToList();
        var files = all.Where(x => x.Conflict).Select(x => x.SongId).Distinct().Count();
        if (files > 0) lines.Add($"CONFLICTS: {files} file{(files == 1 ? "" : "s")} hold a value that disagrees with the library (writing replaces it with the library's):");
        foreach (var g in all.Where(x => x.Conflict).GroupBy(x => (x.Kind, x.Field)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Field))
            lines.Add($"    {g.Count()} file{(g.Count() == 1 ? "" : "s")}: {g.Key.Kind}, {g.Key.Field}");
        var conflicted = all.Where(x => x.Conflict).Select(x => x.SongId).ToHashSet();
        var miss = all.Where(x => !x.Conflict && !conflicted.Contains(x.SongId)).Select(x => x.SongId).Distinct().Count();
        if (miss > 0) lines.Add($"Missing only (no conflict): {miss} file{(miss == 1 ? "" : "s")} lack a value the library has (writing just fills it in):");
        foreach (var g in all.Where(x => !x.Conflict).GroupBy(x => (x.Kind, x.Field)).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Field))
            lines.Add($"    {g.Count()} file{(g.Count() == 1 ? "" : "s")}: {g.Key.Kind}, {g.Key.Field}");
        foreach (var g in p.Unreadable.GroupBy(u => u.Reason).OrderByDescending(g => g.Count()).Take(8))
            lines.Add($"{g.Count()} not checked: {g.Key}");
        return lines;
    }

    public static int RowCount(ChunkPreview p) => p.Differences.Sum(d => d.Fields.Count + (d.Notes?.Count ?? 0)) + p.Unreadable.Count;
}

/// <summary>A scrollable list of what differs between the audio files and the library: song, field, what the file says, what the library says. Read-only.</summary>
public sealed class PreviewListWindow : Window
{
    public PreviewListWindow(ChunkPreview p, string heading)
    {
        Title = "Files that differ from the library"; Width = 900; Height = 560; WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        var rows = PreviewRowBuilder.Flatten(p, 2000);
        var list = new ListBox { ItemsSource = rows, Margin = new Thickness(0, 6) };
        var onlyConflicts = new CheckBox { Content = "Show only conflicts (the file holds a different value than the library)" };
        var empty = new TextBlock { Text = "No conflicts: nothing in these files disagrees with the library.", IsVisible = false, Opacity = 0.7 };
        onlyConflicts.IsCheckedChanged += (_, _) => { var only = onlyConflicts.IsChecked == true; var r = PreviewRowBuilder.Flatten(p, 2000, only); list.ItemsSource = r; empty.IsVisible = only && r.Count == 0; };
        list.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PreviewRow>((r, _) =>
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("240,190,*,*"), Margin = new Thickness(2, 1) };
            TextBlock Cell(string t, int col, bool muted = false) { var tb = new TextBlock { Text = t, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 8, 0), Opacity = muted ? 0.7 : 1 }; Grid.SetColumn(tb, col); return tb; }
            if (r is null) return g;
            g.Children.Add(Cell(r.Song, 0)); g.Children.Add(Cell(r.Field, 1, true)); g.Children.Add(Cell(r.FileSays, 2)); g.Children.Add(Cell(r.LibrarySays, 3));
            return g;
        });
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("240,190,*,*"), Margin = new Thickness(8, 0, 8, 0) };
        string[] heads = { "Song", "Field", "File says", "Library says" };
        for (int i = 0; i < 4; i++) { var tb = new TextBlock { Text = heads[i], FontWeight = FontWeight.SemiBold }; Grid.SetColumn(tb, i); header.Children.Add(tb); }
        var close = new Button { Content = "Close", MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var more = PreviewRowBuilder.RowCount(p) > rows.Count ? $"Showing the first {rows.Count} of {PreviewRowBuilder.RowCount(p)} lines. " : "";
        var dock = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(close, Dock.Bottom); dock.Children.Add(close);
        var top = new StackPanel { Spacing = 4, Children = { new TextBlock { Text = heading, FontSize = 14, FontWeight = FontWeight.SemiBold }, new ScrollViewer { MaxHeight = 150, Content = new TextBlock { Text = $"{p.Differences.Count} file{(p.Differences.Count == 1 ? "" : "s")} differ" + (p.Unreadable.Count > 0 ? $", {p.Unreadable.Count} could not be checked" : "") + (PreviewRowBuilder.Summarize(p) is { Count: > 0 } sm ? ":\n" + string.Join("\n", sm) : "."), TextWrapping = TextWrapping.Wrap, FontSize = 12 } }, new TextBlock { Text = more + "Nothing here has been written: this only shows what a sync would change.", Opacity = 0.7, TextWrapping = TextWrapping.Wrap }, onlyConflicts, empty, header } };
        DockPanel.SetDock(top, Dock.Top); dock.Children.Add(top);
        dock.Children.Add(list);
        Content = dock;
    }
}

public static class PreviewDialogs
{
    private static Window? Owner => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>"K of these N files already differ from the library ..." for a confirmation; null when none do. The preview is of the files as they are now: the edit about to be made is not simulated.</summary>
    public static string? Line(ChunkPreview? p, int files)
    {
        if (p is null || p.Differences.Count == 0) return null;
        return $"{p.Differences.Count} of these {files} file{(files == 1 ? "" : "s")} already differ from the library in other fields (checked before this edit; the edit itself is not simulated). They will be brought fully in line.";
    }

    public static async Task ShowListAsync(ChunkPreview p, string heading)
    {
        var owner = Owner; if (owner is null) return;
        await new PreviewListWindow(p, heading).ShowDialog(owner);
    }

    /// <summary>A confirmation like Dialogs.ConfirmAsync that adds the existing-differences line and a "Show which" link when the preview found some.</summary>
    public static async Task<bool> ConfirmAsync(string message, string title, string okText, ChunkPreview? preview, int files)
    {
        var line = Line(preview, files);
        if (line is null) return await Dialogs.ConfirmAsync(message, title, okText);
        var owner = Owner; if (owner is null) return false;
        var result = false;
        var dlg = new Window { Title = title, Width = 500, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var ok = new Button { Content = okText, Classes = { "primary" }, MinWidth = 80 };
        var cancel = new Button { Content = "Cancel", MinWidth = 80 };
        var show = new Button { Content = "Show which", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0), Background = Brushes.Transparent, Foreground = Brushes.SteelBlue };
        ok.Click += (_, _) => { result = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        show.Click += async (_, _) => await new PreviewListWindow(preview!, line.Substring(0, line.IndexOf(" (checked")) + ".").ShowDialog(dlg);
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brushes.DarkOrange },
                show,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, ok } },
            },
        };
        await dlg.ShowDialog(owner);
        return result;
    }
}

/// <summary>A small window for a running file update: "N of M" and a Cancel button. Cancel stops between files (the one being written is finished and checked first).</summary>
public sealed class SyncProgressWindow : Window
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _bar = new() { Minimum = 0, IsIndeterminate = false };
    private readonly CancellationTokenSource _cts;
    private bool _finished;

    private SyncProgressWindow(int total, CancellationTokenSource cts)
    {
        _cts = cts;
        Title = "Updating audio files"; Width = 460; SizeToContent = SizeToContent.Height; CanResize = false; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _bar.Maximum = Math.Max(1, total);
        _text.Text = $"Updating {total} audio file{(total == 1 ? "" : "s")}…";
        var cancel = new Button { Content = "Cancel", MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Click += (_, _) => { _cts.Cancel(); _text.Text = "Stopping after the file being written…"; cancel.IsEnabled = false; };
        Content = new StackPanel { Margin = new Thickness(20), Spacing = 12, Children = { _text, _bar, cancel } };
        Closing += (_, _) => { if (!_finished) _cts.Cancel(); };   // closing the window is the same as Cancel
    }

    public static SyncProgressWindow? Open(int total, CancellationTokenSource cts)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return null;
        var w = new SyncProgressWindow(total, cts);
        w.Show(owner);
        return w;
    }

    public void Report(ChunkSyncProgress p)
    {
        if (_finished) return;
        _bar.Maximum = Math.Max(1, p.Total); _bar.Value = p.Done;
        _text.Text = p.Done >= p.Total && p.Title.Length == 0 ? $"Checking the last files…" : $"Updated {p.Done} of {p.Total}: {p.Title}";
    }

    public void Finish() { _finished = true; try { Close(); } catch { } }
}
