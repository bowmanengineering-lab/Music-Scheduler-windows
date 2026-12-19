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
            if (args.Length >= 2 && args[0] == "--license-check") { Smoke.LicenseCheck(args[1], args.Length >= 3 ? args[2] : null); return; }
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
            _ = vm.CheckForUpdatesQuietly();
            desktop.Exit += (_, _) => state.Dispose();
        }
        base.OnFrameworkInitializationCompleted();
    }
}
