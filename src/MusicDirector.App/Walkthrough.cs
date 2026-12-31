using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App;

/// <summary>Plays a scripted tour of the real program for a screen recording: <c>--walkthrough &lt;db&gt; &lt;scenes.json&gt; &lt;workdir&gt;</c>.
/// It opens the window at a fixed size and position, writes <c>rect.json</c> (where to record) and <c>ready.flag</c>, waits for <c>go.flag</c>, then shows each scene
/// (a page, or a dialog on a page) with a caption for as long as its seconds say, and writes <c>timeline.json</c>. Use a copy of a database: the tour opens real pages.</summary>
public static class Walkthrough
{
    private sealed record Scene(string Page, string? Action, string Title, double Seconds, string? Theme);

    public static async Task RunAsync(Window window, string dbPath, string scenesPath, string workDir)
    {
        ViewModels.SongEditViewModel.CartWritesEnabled = false;   // never write into the audio files
        Directory.CreateDirectory(workDir);
        var scenes = JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(scenesPath))!.Select(e => new Scene(
            e.GetProperty("page").GetString()!, e.TryGetProperty("action", out var a) ? a.GetString() : null, e.GetProperty("title").GetString()!,
            e.GetProperty("seconds").GetDouble(), e.TryGetProperty("theme", out var th) ? th.GetString() : null)).ToList();
        var state = AppState.LoadFrom(dbPath);
        var vm = new MainViewModel(state);
        window.DataContext = vm;
        window.Width = 1280; window.Height = 720;
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Position = new PixelPoint(0, 0);
        window.Topmost = true;
        window.Show();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

        // the caption: a bar along the bottom that never takes a click
        var text = new TextBlock { FontSize = 26, Foreground = Brushes.White, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        var bar = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(215, 20, 20, 20)), CornerRadius = new CornerRadius(8), Padding = new Thickness(22, 12),
            Margin = new Thickness(0, 0, 0, 78), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 900,
            IsHitTestVisible = false, IsVisible = false, Child = text,
        };
        if (window.Content is Panel root) root.Children.Add(bar);

        var t = state.Tenant!;
        var firstLog = state.Schedule.ListLogs(t).FirstOrDefault();
        var origin = window.PointToScreen(new Point(0, 0));
        var scale = window.RenderScaling;
        var w = (int)(window.Bounds.Width * scale) / 2 * 2; var h = (int)(window.Bounds.Height * scale) / 2 * 2;
        File.WriteAllText(Path.Combine(workDir, "rect.json"), JsonSerializer.Serialize(new { x = origin.X, y = origin.Y, w, h }));
        await vm.Navigate(scenes[0].Page);
        File.WriteAllText(Path.Combine(workDir, "ready.flag"), "1");
        for (var i = 0; i < 600 && !File.Exists(Path.Combine(workDir, "go.flag")); i++) await Task.Delay(100);

        var life = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        var started = DateTime.UtcNow;
        var timeline = new List<object>();
        double cum = 0;   // scenes are scheduled from the start of the tour, so a slow page load never pushes the later scenes late
        foreach (var s in scenes)
        {
            timeline.Add(new { page = s.Page, title = s.Title, at = (DateTime.UtcNow - started).TotalSeconds });
            if (s.Theme is { } theme) ThemeService.Apply(theme);
            text.Text = s.Title; bar.IsVisible = true;
            object? param = s.Page == "log" && firstLog is not null ? new LogEditViewModel.OpenRequest(firstLog.Id) : null;
            if (vm.Page != s.Page || param is not null) await vm.Navigate(s.Page, param);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var due = started.AddSeconds(cum + s.Seconds); cum += s.Seconds;
            _ = Task.Run(async () => { await Task.Delay(900); await Dispatcher.UIThread.InvokeAsync(() => { if (vm.Current is not null) vm.Current.Error = null; }); });   // a leftover error banner from the test library stays out of the picture
            Task? shown = null; Window? dialog = null;
            if (s.Action == "why" && vm.Current is LogEditViewModel lvm)
            {
                await Task.Delay(1200);
                var row = lvm.Entries.FirstOrDefault(e => e.ShowReplace);
                if (row is not null && lvm.Log is not null)
                {
                    var ex = state.Schedule.ExplainEntry(t, lvm.Log.Log.Id, row.Id);
                    shown = ExplainDialog.ShowAsync($"{row.DisplayTime}  {row.CatCode}  {row.Title} — {row.Artist}", ex);
                    for (var i = 0; i < 30 && dialog is null; i++) { await Task.Delay(100); dialog = life?.Windows.FirstOrDefault(x => x != window && x.IsVisible); }
                }
            }
            var left = (due - DateTime.UtcNow).TotalMilliseconds;
            if (left > 0) await Task.Delay((int)left);
            if (dialog is not null) { dialog.Close(); if (shown is not null) await shown; }
        }
        File.WriteAllText(Path.Combine(workDir, "timeline.json"), JsonSerializer.Serialize(timeline));
        File.WriteAllText(Path.Combine(workDir, "done.flag"), "1");
        await Task.Delay(400);
        Environment.Exit(0);
    }
}
