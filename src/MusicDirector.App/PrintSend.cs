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
    public static async Task ShowAsync(AppState state, Tenant tenant, string logId)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var prefs = state.Preferences;
        var dlg = new Window
        {
            Title = "Print / Send Log", Width = 300, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var send = new CheckBox { Content = "Send to file", IsChecked = prefs.PrintSendFile };
        var print = new CheckBox { Content = "Print", IsChecked = prefs.PrintDoPrint };
        var err = new TextBlock { Foreground = Brushes.IndianRed, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var go = new Button { Classes = { "primary" }, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        void Relabel()
        {
            bool s = send.IsChecked == true, p = print.IsChecked == true;
            go.Content = s && p ? "Send & Print" : s ? "Send to File" : p ? "Print" : "Select an option";
            go.IsEnabled = s || p;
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
                string? sent = null;
                if (send.IsChecked == true) sent = await Task.Run(() => state.Schedule.ExportLog(tenant, logId));
                if (print.IsChecked == true)
                {
                    var html = await Task.Run(() => state.Schedule.PrintHtml(tenant, logId));
                    var dir = Path.Combine(AppState.DataDir, "print");
                    Directory.CreateDirectory(dir);
                    var file = Path.Combine(dir, $"log-{logId[..8]}-{DateTime.Now:yyyyMMdd-HHmmss}.html");
                    await File.WriteAllTextAsync(file, html);
                    Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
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
                send, print, go, err,
                new TextBlock { Text = "Print opens the log in your browser; use its Print command.", FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap },
            },
        };
        await dlg.ShowDialog(owner);
    }
}
