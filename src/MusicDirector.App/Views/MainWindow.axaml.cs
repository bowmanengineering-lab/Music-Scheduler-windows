using Avalonia;
using Avalonia.Controls;
using MusicDirector.App.ViewModels;

namespace MusicDirector.App.Views;

public partial class MainWindow : Window
{
    /// <summary>"Change station": a menu of the stations. The switch itself runs after the menu has closed, so no page is torn down while the menu is still handling its click.</summary>
    private void OnChangeStation(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var items = new List<Control>();
        foreach (var st in vm.Stations.ToList())
        {
            var mi = new MenuItem { Header = st.Label, FontWeight = st.Id == vm.SelectedStation?.Id ? Avalonia.Media.FontWeight.Bold : Avalonia.Media.FontWeight.Normal };
            mi.Click += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => vm.SelectedStation = st);
            items.Add(mi);
        }
        new ContextMenu { ItemsSource = items, MinWidth = 240 }.Open(StationButton);
    }

    /// <summary>One of the Schedule tab strip's action buttons (they are not pages): the action named in its Tag.</summary>
    private void OnNavMenuClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string page } || DataContext is not MainViewModel vm) return;
        if (page == "unschedule") _ = UnscheduleFromMenu(vm);
        else if (page == "reconcile") _ = vm.ReconcileAsPlayedAsync();
        else vm.NavigateToCommand.Execute(page);
    }

    /// <summary>"Unschedule…" at the bottom of the Schedule menu: show the Schedule page, then ask which day to start from.</summary>
    private static async Task UnscheduleFromMenu(MainViewModel vm)
    {
        await vm.Navigate("schedule");
        if (vm.Current is ScheduleViewModel s) await s.UnscheduleFromDay();
    }

    public MainWindow()
    {
        InitializeComponent();
        Opened += (_, _) => { try { RestoreBounds(); } catch { /* a window that cannot be placed stays where the system put it */ } };
        Closing += (_, e) =>
        {
            if (DataContext is MainViewModel vm && !vm.CanClose()) { e.Cancel = true; return; }
            try { SaveBounds(); } catch { }
        };
    }

    private AppState? State => (DataContext as MainViewModel)?.State;

    /// <summary>Open where it was left (when that is still on a screen), otherwise centred on the screen and never larger than it.</summary>
    private void RestoreBounds()
    {
        var st = State; if (st is null) return;
        var p = st.Preferences;
        var screen = Screens.ScreenFromVisual(this) ?? Screens.Primary; if (screen is null) return;
        var scale = screen.Scaling <= 0 ? 1.0 : screen.Scaling;

        if (p.WindowW is int sw && p.WindowH is int sh && p.WindowX is int sx && p.WindowY is int sy && sw >= MinWidth && sh >= MinHeight)
        {
            var saved = new PixelRect(sx, sy, (int)(sw * scale), (int)(sh * scale));
            // only if enough of it is on a screen to be grabbed
            if (Screens.All.Any(s => { var i = s.WorkingArea.Intersect(saved); return i.Width >= 200 && i.Height >= 100; }))
            {
                Width = sw; Height = sh; Position = new PixelPoint(sx, sy);
                if (p.WindowMaximized) WindowState = WindowState.Maximized;
                return;
            }
        }
        var wa = screen.WorkingArea;
        Width = Math.Max(MinWidth, Math.Min(Width, wa.Width / scale * 0.94));
        Height = Math.Max(MinHeight, Math.Min(Height, wa.Height / scale * 0.94));
        Position = new PixelPoint(wa.X + (int)((wa.Width - Width * scale) / 2), wa.Y + (int)((wa.Height - Height * scale) / 2));
        if (p.WindowMaximized) WindowState = WindowState.Maximized;
    }

    private void SaveBounds()
    {
        var st = State; if (st is null) return;
        var p = st.Preferences;
        p.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            p.WindowX = Position.X; p.WindowY = Position.Y; p.WindowW = (int)Width; p.WindowH = (int)Height;
        }
        st.SavePrefs();
    }
}
