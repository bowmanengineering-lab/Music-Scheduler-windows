using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MusicDirector.App.ViewModels;
using MusicDirector.App.Views;

namespace MusicDirector.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? Array.Empty<string>();
            if (args.Length >= 3 && args[0] == "--probe-audio") { Smoke.ProbeAudio(args[1], args[2]); return; }
            if (args.Length >= 4 && args[0] == "--find-paths") { Smoke.FindPaths(args[1], args[2], args[3]); return; }
            if (args.Length >= 2 && args[0] == "--update-check") { Smoke.UpdateCheck(args[1]); return; }
            if (args.Length >= 3 && args[0] == "--cloud-backup-check") { Smoke.CloudBackupCheck(args[1], args[2], args.Length >= 4 ? args[3] : null); return; }
            if (args.Length >= 2 && args[0] == "--license-check") { Smoke.LicenseCheck(args[1], args.Length >= 3 ? args[2] : null); return; }
            if (args.Length >= 4 && args[0] == "--walkthrough")   // a scripted tour for a screen recording (see Walkthrough.cs)
            {
                ThemeService.Apply("light");
                var wwin = new MainWindow();
                desktop.MainWindow = wwin;
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                _ = Walkthrough.RunAsync(wwin, args[1], args[2], args[3]);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            if (args.Length >= 3 && args[0] == "--smoke")
            {
                ThemeService.Apply(Environment.GetEnvironmentVariable("MD_SMOKE_THEME") is { Length: > 0 } th ? th : "light");   // smoke runs do not follow the machine
                var win = new MainWindow();
                desktop.MainWindow = win;
                desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnExplicitShutdown;
                _ = Smoke.RunAsync(win, args[1], args[2]);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            // a restart started by a restore: wait for the previous copy of the program to finish closing (it may still hold the database file)
            if (args.Length >= 3 && args[0] == "--wait-pid" && int.TryParse(args[1], out var parentPid) && long.TryParse(args[2], out var parentStartTicks))
            {
                // (this holds the start-up for up to 30 s, on purpose: nothing may open the database until the old copy has let go of it)
                try
                {
                    using var parent = System.Diagnostics.Process.GetProcessById(parentPid);
                    if (parent.StartTime.ToUniversalTime().Ticks == parentStartTicks) parent.WaitForExit(30000);   // the same process, not a later one that was given the same id
                }
                catch { }
            }
            AppState state;
            try { state = AppState.Load(); }
            catch (Exception e)
            {
                desktop.MainWindow = new Avalonia.Controls.Window
                {
                    Title = "Music Director", Width = 520, Height = 220,
                    Content = new Avalonia.Controls.TextBlock { Margin = new Thickness(20), TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = $"The database could not be opened.\n\n{e.Message}\n\nFix the database path in {Path.Combine(AppState.DataDir, "prefs.json")} and start again." },
                };
                base.OnFrameworkInitializationCompleted();
                return;
            }
            ThemeService.Apply(state.Preferences.Theme);
            var vm = new MainViewModel(state);
            desktop.MainWindow = new MainWindow { DataContext = vm };
            ActualThemeVariantChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(vm.RefreshTheme);
            vm.StartLicensing();
            vm.FolderWatch.Start();
            vm.AutoSchedule.Start();
            vm.AsPlayedAuto.Start();
            _ = vm.CheckForUpdatesQuietly();
            desktop.Exit += (_, _) => { vm.AutoSchedule.Dispose(); vm.AsPlayedAuto.Dispose(); vm.FolderWatch.Dispose(); state.Dispose(); };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
