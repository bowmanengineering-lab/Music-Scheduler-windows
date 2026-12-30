using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>The "Print / Send Log" popover: send the log to the configured export file and/or
/// open the printable HTML in the browser (which prints it).</summary>
public static class PrintSend
{
    public static Task ShowAsync(AppState state, Tenant tenant, string logId) => ShowAsync(state, tenant, new[] { logId }, null);

    /// <summary>One or several logs: Send writes each one's export file, Print opens them as one document with a page break between days.</summary>
    public static async Task ShowAsync(AppState state, Tenant tenant, IReadOnlyList<string> logIds, string? what)
    {
        if (logIds.Count == 0) return;
        var many = logIds.Count > 1;
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var prefs = state.Preferences;
        var dlg = new Window
        {
            Title = many ? "Print / Send Logs" : "Print / Send Log", Width = 300, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var send = new CheckBox { Content = "Send to file", IsChecked = prefs.PrintSendFile };
        var print = new CheckBox { Content = "Print", IsChecked = prefs.PrintDoPrint };
        var err = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var go = new Button { Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        var blocked = !state.Stations.IsStationLicensed(tenant.StationId);   // read now, not remembered: it lifts as soon as a license is entered for the group in Admin
        if (blocked) { err.Text = StationService.NotLicensedMessage; err.IsVisible = true; }
        var recheck = new Button { Content = "Check license now", IsVisible = blocked, HorizontalAlignment = HorizontalAlignment.Left };
        recheck.Click += (_, _) =>
        {
            (owner.DataContext as ViewModels.MainViewModel)?.RequestLicenseCheckSoon();
            recheck.Content = "License check requested; reopen this window in a moment"; recheck.IsEnabled = false;
        };
        void Relabel()
        {
            bool s = send.IsChecked == true, p = print.IsChecked == true;
            var n = many ? $" {logIds.Count} logs" : ""; go.Content = s && p ? "Send & Print" + n : s ? "Send to File" + n : p ? "Print" + n : "Select an option";
            go.IsEnabled = (s || p) && !blocked;
            prefs.PrintSendFile = s; prefs.PrintDoPrint = p; state.SavePrefs();
        }
        send.IsCheckedChanged += (_, _) => Relabel();
        print.IsCheckedChanged += (_, _) => Relabel();
        Relabel();
        go.Click += async (_, _) =>
        {
            go.IsEnabled = false; go.Content = "Working…"; err.IsVisible = false;
            try
            {
                var failed = new List<string>();
                if (send.IsChecked == true)
                    foreach (var id in logIds)
                    {
                        try { await Task.Run(() => state.Schedule.ExportLog(tenant, id)); }
                        catch (Exception ex) { failed.Add(ex.Message); }   // one day failing does not stop the others
                    }
                if (print.IsChecked == true)
                {
                    var html = await Task.Run(() => state.Schedule.PrintHtmlMany(tenant, logIds));
                    var dir = Path.Combine(AppState.DataDir, "print");
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, $"log-{logIds[0][..8]}-{DateTime.Now:yyyyMMdd-HHmmss}.html");
                    await File.WriteAllTextAsync(file, html);
                    Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                }
                if (failed.Count > 0)
                {
                    err.Text = $"{failed.Count} of {logIds.Count} could not be sent: " + string.Join(" | ", failed.Distinct());
                    err.IsVisible = true; Relabel(); return;
                }
                dlg.Close();
            }
            catch (Exception e)
            {
                err.Text = e.Message.Length > 0 ? e.Message : "Failed"; err.IsVisible = true;
                Relabel();
            }
        };
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 8,
            Children =
            {
                new TextBlock { Text = "PRINT / SEND LOG", FontSize = 10, Foreground = Brushes.Gray, FontWeight = FontWeight.SemiBold },
                send, print, go, err, recheck,
                new TextBlock { Text = "Print opens the log in your browser; use its Print command.", FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap },
            },
        };
        await dlg.ShowDialog(owner);
    }
}
