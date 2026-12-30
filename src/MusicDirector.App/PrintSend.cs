using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using MusicDirector.Core.Export;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

/// <summary>The "Print / Send Log" popover: send the log to the configured export file and/or print it, on an installed printer
/// (chosen here) or, for a preview, as printable HTML opened in the browser.</summary>
public static class PrintSend
{
    public static Task ShowAsync(AppState state, Tenant tenant, string logId) => ShowAsync(state, tenant, new[] { logId }, null);

    /// <summary>One or several logs: Send writes each one's export file, Print prints them as one job with a new page for each day.</summary>
    public static async Task ShowAsync(AppState state, Tenant tenant, IReadOnlyList<string> logIds, string? what)
    {
        if (logIds.Count == 0) return;
        var many = logIds.Count > 1;
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var prefs = state.Preferences;
        IPrintService? printing = OperatingSystem.IsWindows() ? new WindowsPrintService() : null;
        var printers = new List<PrinterInfo>();
        bool printersLoaded = printing is null;   // no printing service on this system: nothing to wait for
        bool loading = printing is not null;      // the printer list is being filled in: that must never change or save the user's choices
        var sentDays = new HashSet<string>();     // what already worked in this window, so a retry after a failure repeats only the rest
        bool printed = false;
        var dlg = new Window
        {
            Title = many ? "Print / Send Logs" : "Print / Send Log", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var send = new CheckBox { Content = "Send to file", IsChecked = prefs.PrintSendFile };
        var print = new CheckBox { Content = "Print", IsChecked = prefs.PrintDoPrint };
        var printer = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Loading printers…" };
        var copies = new NumericUpDown { Minimum = 1, Maximum = PrinterChoice.MaxCopies, Value = 1, Increment = 1, FormatString = "0", Width = 110 };
        var landscape = new CheckBox { Content = "Landscape", IsChecked = prefs.PrintLandscape, VerticalAlignment = VerticalAlignment.Center };
        var preview = new CheckBox { Content = "Preview in browser instead of printing directly", IsChecked = prefs.PrintPreview ?? true };
        var noPrinters = new TextBlock { Foreground = Brushes.Gray, FontSize = 11, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var status = new TextBlock { Foreground = Brushes.Gray, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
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
        var printOptions = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(20, 0, 0, 0),
            Children =
            {
                new TextBlock { Text = "Printer", FontSize = 11, Foreground = Brushes.Gray },
                printer,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 10,
                    Children = { new TextBlock { Text = "Copies", FontSize = 11, Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center }, copies, landscape },
                },
                preview, noPrinters,
            },
        };
        bool Direct() => print.IsChecked == true && preview.IsChecked != true && printers.Count > 0;
        void Relabel(bool save = true)
        {
            bool s = send.IsChecked == true, p = print.IsChecked == true;
            printOptions.IsVisible = p;
            printer.IsEnabled = copies.IsEnabled = landscape.IsEnabled = preview.IsChecked != true && printers.Count > 0;
            preview.IsEnabled = printers.Count > 0;
            var n = many ? $" {logIds.Count} logs" : ""; go.Content = s && p ? "Send & Print" + n : s ? "Send to File" + n : p ? (preview.IsChecked == true ? "Preview" : "Print") + n : "Select an option";
            go.IsEnabled = (s || p) && !blocked && (!p || printersLoaded);
            prefs.PrintSendFile = s; prefs.PrintDoPrint = p; prefs.PrintLandscape = landscape.IsChecked == true;
            if (!loading && printers.Count > 0)   // no printers: the forced preview is not a choice to remember
            {
                prefs.PrintPreview = preview.IsChecked == true;
                if (printer.SelectedIndex >= 0 && printer.SelectedIndex < printers.Count) prefs.PrintPrinter = printers[printer.SelectedIndex].Name;
            }
            if (save) state.SavePrefs();
        }
        send.IsCheckedChanged += (_, _) => Relabel();
        print.IsCheckedChanged += (_, _) => Relabel();
        preview.IsCheckedChanged += (_, _) => { if (!loading) printed = false; Relabel(); };   // different print settings: printing again is meant
        landscape.IsCheckedChanged += (_, _) => { if (!loading) printed = false; Relabel(); };
        printer.SelectionChanged += (_, _) => { if (!loading) printed = false; if (printersLoaded) Relabel(); };
        copies.ValueChanged += (_, _) => { if (!loading) printed = false; };
        Relabel();

        async Task LoadPrintersAsync()
        {
            try { if (printing is not null) printers = (await Task.Run(printing.ListPrinters)).ToList(); } catch { printers = new(); }
            printersLoaded = true;
            bool previewOn = printers.Count == 0 || (prefs.PrintPreview ?? false);   // with a printer the default is to print straight to it
            preview.IsChecked = previewOn;
            printer.ItemsSource = printers.Select(PrinterChoice.Display).ToList();
            printer.PlaceholderText = "No printers installed";
            var pick = PrinterChoice.Resolve(prefs.PrintPrinter, printers);
            if (pick is not null) printer.SelectedIndex = printers.IndexOf(pick);
            if (printers.Count == 0)
            {
                noPrinters.Text = printing is null ? "Direct printing is only available on Windows. The log opens in your browser; use its Print command."
                    : "No printers are installed on this computer. The log opens in your browser; use its Print command.";
                noPrinters.IsVisible = true;
            }
            loading = false;
            Relabel(false);
        }

        go.Click += async (_, _) =>
        {
            go.IsEnabled = false; go.Content = "Working…"; err.IsVisible = false;
            var sentBefore = send.IsChecked == true && logIds.All(sentDays.Contains);
            var printedBefore = print.IsChecked == true && printed;
            status.Text = sentBefore && print.IsChecked == true && !printedBefore ? "Files already sent; printing again…"
                : printedBefore ? (send.IsChecked == true && !sentBefore ? "Already printed; sending the remaining files…" : "Already printed.") : "";
            status.IsVisible = status.Text.Length > 0;
            try
            {
                var failed = new List<string>();
                string? printFailed = null;
                if (send.IsChecked == true)
                {
                    foreach (var id in logIds.Where(i => !sentDays.Contains(i)))
                    {
                        try { await Task.Run(() => state.Schedule.ExportLog(tenant, id)); sentDays.Add(id); }
                        catch (Exception ex) { failed.Add(ex.Message); }   // one day failing does not stop the others
                    }
                }
                if (print.IsChecked == true && !printed)
                {
                    if (Direct() && printing is not null && printer.SelectedIndex >= 0 && printer.SelectedIndex < printers.Count)
                    {
                        var name = printers[printer.SelectedIndex].Name;
                        var job = await Task.Run(() => state.Schedule.BuildPrintJob(tenant, logIds));
                        var res = await printing.PrintAsync(new PrintRequest(name, PrinterChoice.ClampCopies((int)(copies.Value ?? 1)), landscape.IsChecked == true, job));
                        if (!res.Ok) printFailed = res.Message; else printed = true;
                    }
                    else
                    {
                        var html = await Task.Run(() => state.Schedule.PrintHtmlMany(tenant, logIds));
                        var dir = Path.Combine(AppState.DataDir, "print");
                        Directory.CreateDirectory(dir);
                        var file = Path.Combine(dir, $"log-{logIds[0][..8]}-{DateTime.Now:yyyyMMdd-HHmmss}.html");
                        await File.WriteAllTextAsync(file, html);
                        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                        printed = true;
                    }
                }
                if (failed.Count > 0 || printFailed is not null)
                {
                    var parts = new List<string>();
                    if (failed.Count > 0) parts.Add($"{failed.Count} of {logIds.Count} could not be sent: " + string.Join(" | ", failed.Distinct()));
                    if (printFailed is not null) parts.Add(printFailed);
                    err.Text = string.Join(" ", parts);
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
                send, print, printOptions, go, status, err, recheck,
                new TextBlock { Text = "Print sends the whole log (songs, spot breaks, news and every other line) to the printer chosen here; the preview opens it in your browser instead.", FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap },
            },
        };
        _ = LoadPrintersAsync();
        await dlg.ShowDialog(owner);
    }
}
