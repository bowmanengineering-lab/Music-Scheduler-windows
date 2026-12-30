using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>Reconcile one day with its as-played file by hand: find the file (a picker when it is not where the settings say), preview, apply. Shared by the log
/// editor's button, the Schedule menu and Utils.</summary>
public static class AsPlayedFlow
{
    /// <summary>The preview-and-apply steps for one day. Returns what was applied, or null when the person cancelled or nothing could be done (any problem has
    /// already been shown).</summary>
    public static async Task<ApplyResult?> ReconcileAsync(AppState state, Tenant t, DateOnly date)
    {
        var svc = state.AsPlayed;
        try
        {
            var rp = await Task.Run(() => svc.ResolvePath(t, date));
            var path = rp.Path;
            if (path is null || !await Task.Run(() => File.Exists(path)))
            {
                var why = rp.Path is null ? $"The as-played file for {date:yyyy-MM-dd} cannot be located from the settings ({rp.Problem})." : $"There is no as-played file at\n{rp.Path}";
                if (!await Dialogs.ConfirmAsync(why + "\n\nChoose the file to reconcile with?", "Reconcile with as-played", "Choose file…")) return null;
                path = await Dialogs.PickFileAsync($"As-played file for {date:yyyy-MM-dd}", new[] { Dialogs.CsvType, Dialogs.TextType, Avalonia.Platform.Storage.FilePickerFileTypes.All }, rp.Path);
                if (path is null) return null;
            }
            var file = path;
            var plan = await Task.Run(() => svc.PlanFromFile(t, date, file));
            if (plan.RowCount == 0)
            {
                await Dialogs.AlertAsync("No lines could be read from that file." + (plan.Problems.Count > 0 ? "\nFirst problem: " + plan.Problems[0] : ""), "Reconcile with as-played");
                return null;
            }
            if (!await AsPlayedDialog.ShowAsync(plan, file)) return null;
            var confirmed = plan.Suspicious is not null;   // the dialog only returns Apply for a suspicious plan after the extra confirmation
            return await Task.Run(() => svc.Apply(plan, force: confirmed));
        }
        catch (Exception e) { await Dialogs.AlertAsync("The as-played reconcile failed: " + e.Message); return null; }
    }

    /// <summary>Ask which day (the file the daily run reads to begin with), showing where that day's file is and whether it is there. Null when cancelled.</summary>
    public static async Task<DateOnly?> PickDateAsync(AppState state, Tenant t, DateOnly initial)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return null;
        DateOnly? result = null;
        var dlg = new Window { Title = "Reconcile with as-played", Width = 560, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var muted = Converters.HexBrushConverter.Brush(Converters.Ink.Muted);
        var picker = new DatePicker { SelectedDate = new DateTimeOffset(initial.ToDateTime(TimeOnly.MinValue)) };
        var prev = new Button { Content = "◀", MinWidth = 36 }; var next = new Button { Content = "▶", MinWidth = 36 };
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12 };
        var ok = new Button { Content = "Reconcile…", Classes = { "primary" }, MinWidth = 100, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 90, IsCancel = true };
        DateOnly Current() => DateOnly.FromDateTime((picker.SelectedDate ?? new DateTimeOffset(initial.ToDateTime(TimeOnly.MinValue))).Date);
        int version = 0;
        void Refresh()
        {
            var d = Current(); var v = ++version;
            info.Text = "…";
            _ = Task.Run(() =>
            {
                string text;
                try
                {
                    var r = state.AsPlayed.ResolvePath(t, d);
                    text = r.Path is null ? "Problem: " + r.Problem : r.Path + (File.Exists(r.Path) ? "\n(the file is there)" : "\n(no file there: you can choose one next)");
                }
                catch (Exception e) { text = "Problem: " + e.Message; }
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (v == version) info.Text = text; });
            });
        }
        picker.SelectedDateChanged += (_, _) => Refresh();
        prev.Click += (_, _) => picker.SelectedDate = new DateTimeOffset(Current().AddDays(-1).ToDateTime(TimeOnly.MinValue));
        next.Click += (_, _) => picker.SelectedDate = new DateTimeOffset(Current().AddDays(1).ToDateTime(TimeOnly.MinValue));
        ok.Click += (_, _) => { result = Current(); dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 10,
            Children =
            {
                new TextBlock { Text = $"Which day's as-played file ({t.StationName})?", FontSize = 13 },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { prev, picker, next } },
                info,
                new TextBlock { Text = "The log as scheduled is not changed; you see what would change before anything is applied.", Foreground = muted, FontSize = 12, TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, ok } },
            },
        };
        dlg.Opened += (_, _) => Refresh();
        await dlg.ShowDialog(owner);
        return result;
    }
}
