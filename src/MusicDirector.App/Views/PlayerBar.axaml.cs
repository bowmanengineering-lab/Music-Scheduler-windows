using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace MusicDirector.App.Views;

/// <summary>Transport controls for the shared AudioPlayer, docked at the bottom of the main window.</summary>
public partial class PlayerBar : UserControl
{
    private bool _dragging;

    public PlayerBar()
    {
        InitializeComponent();
        DataContext = AudioPlayer.Instance;
        // Seek when the user releases the thumb (or clicks the track); ignore the player's own updates
        Seek.AddHandler(PointerPressedEvent, (_, _) => _dragging = true, RoutingStrategies.Tunnel);
        Seek.AddHandler(PointerReleasedEvent, (_, _) => { _dragging = false; AudioPlayer.Instance.Seek(Seek.Value); }, RoutingStrategies.Tunnel);
        Seek.PropertyChanged += (_, e) => { if (_dragging && e.Property == Slider.ValueProperty) AudioPlayer.Instance.Seek(Seek.Value); };
    }

    private void OnPlayPause(object? sender, RoutedEventArgs e) => AudioPlayer.Instance.Pause();
    private void OnStop(object? sender, RoutedEventArgs e) => AudioPlayer.Instance.Stop();
    private void OnBack(object? sender, RoutedEventArgs e) => AudioPlayer.Instance.Seek(AudioPlayer.Instance.PositionSeconds - 10);
    private void OnFwd(object? sender, RoutedEventArgs e) => AudioPlayer.Instance.Seek(AudioPlayer.Instance.PositionSeconds + 10);
}
