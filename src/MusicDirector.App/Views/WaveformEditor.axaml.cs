using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MusicDirector.App.Controls;

namespace MusicDirector.App.Views;

/// <summary>Waveform plus Intro/EOM marker controls. Set FilePath; bind IntroMs and EomMs two-way.</summary>
public partial class WaveformEditor : UserControl
{
    public static readonly StyledProperty<string?> FilePathProperty = AvaloniaProperty.Register<WaveformEditor, string?>(nameof(FilePath));
    public static readonly StyledProperty<int?> IntroMsProperty = AvaloniaProperty.Register<WaveformEditor, int?>(nameof(IntroMs), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);
    public static readonly StyledProperty<int?> EomMsProperty = AvaloniaProperty.Register<WaveformEditor, int?>(nameof(EomMs), defaultBindingMode: Avalonia.Data.BindingMode.TwoWay);

    public string? FilePath { get => GetValue(FilePathProperty); set => SetValue(FilePathProperty, value); }
    public int? IntroMs { get => GetValue(IntroMsProperty); set => SetValue(IntroMsProperty, value); }
    public int? EomMs { get => GetValue(EomMsProperty); set => SetValue(EomMsProperty, value); }

    private readonly string _playerId = "wave:" + Guid.NewGuid().ToString("N");
    private CancellationTokenSource? _load;
    private bool _syncingBoxes;

    public WaveformEditor()
    {
        InitializeComponent();
        Wave.SeekRequested += sec => { if (FilePath is not null && File.Exists(FilePath)) { if (AudioPlayer.Instance.NowPlayingId == _playerId) AudioPlayer.Instance.Seek(sec); else AudioPlayer.Instance.Play(FilePath, _playerId, System.IO.Path.GetFileName(FilePath), sec); } };
        Wave.PropertyChanged += (_, e) =>
        {
            if (e.Property == WaveformControl.IntroMsProperty && Wave.IntroMs != IntroMs) IntroMs = Wave.IntroMs;
            if (e.Property == WaveformControl.EomMsProperty && Wave.EomMs != EomMs) EomMs = Wave.EomMs;
        };
        KeyDown += OnKey;
        Wave.ViewChanged += SyncScroll;
        WaveScroll.Scroll += (_, e) => Wave.ViewStartSeconds = e.NewValue;
        DataContextChanged += (_, _) => { SyncBoxes(); RefreshPlayBar(); };   // another song: no typed text of the last one stays behind
        // follow the player only while on screen (also when the editor is attached again later)
        AttachedToVisualTree += (_, _) => { AudioPlayer.Instance.PropertyChanged -= OnPlayerChanged; AudioPlayer.Instance.PropertyChanged += OnPlayerChanged; RefreshPlayBar(); };
        DetachedFromVisualTree += (_, _) => { AudioPlayer.Instance.PropertyChanged -= OnPlayerChanged; if (AudioPlayer.Instance.NowPlayingId == _playerId) AudioPlayer.Instance.Stop(); _load?.Cancel(); };
        SyncBoxes();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FilePathProperty) _ = LoadAsync();
        if (change.Property == FilePathProperty && AudioPlayer.Instance.NowPlayingId == _playerId) AudioPlayer.Instance.Stop();
        if (change.Property == FilePathProperty) SyncBoxes();
        if (change.Property == FilePathProperty) { _hasFile = !string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath); RefreshPlayBar(); }
        if (change.Property == IntroMsProperty) { Wave.IntroMs = IntroMs; SyncBoxes(); }
        if (change.Property == EomMsProperty) { Wave.EomMs = EomMs; SyncBoxes(); UpdateEomLit(); }
    }

    /// <summary>Show the scroll bar only while zoomed in, sized and placed like the visible part of the file.</summary>
    private void SyncScroll()
    {
        double total = Wave.TotalSeconds, span = Wave.ViewSpanSeconds;
        var zoomed = total > 0 && span < total - 0.01;
        WaveScroll.IsVisible = zoomed;
        if (!zoomed) return;
        WaveScroll.Minimum = 0; WaveScroll.Maximum = Math.Max(0, total - span); WaveScroll.ViewportSize = span;
        WaveScroll.SmallChange = span * 0.1; WaveScroll.LargeChange = span * 0.9;
        WaveScroll.Value = Wave.ViewStartSeconds;
    }

    private async Task LoadAsync()
    {
        _load?.Cancel();
        var cts = _load = new CancellationTokenSource();
        Wave.Peaks = null;
        var path = FilePath;
        _hasFile = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        RefreshPlayBar();
        if (string.IsNullOrWhiteSpace(path)) { Wave.Message = "No audio file"; return; }
        if (!_hasFile) { Wave.Message = "Audio file not found: " + path; return; }
        Wave.Message = "Loading waveform…";
        try
        {
            var peaks = await WaveformPeaks.LoadAsync(path, cts.Token);
            if (!cts.IsCancellationRequested) { Wave.Peaks = peaks; Wave.IntroMs = IntroMs; Wave.EomMs = EomMs; RefreshPlayBar(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Wave.Message = "Could not read the audio: " + e.Message; RefreshPlayBar(); }
    }

    private void OnPlayerChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AudioPlayer.PositionSeconds) or nameof(AudioPlayer.NowPlayingId))
            Wave.PlayheadSeconds = AudioPlayer.Instance.NowPlayingId == _playerId ? AudioPlayer.Instance.PositionSeconds : -1;
        if (e.PropertyName is nameof(AudioPlayer.PositionSeconds) or nameof(AudioPlayer.NowPlayingId) or nameof(AudioPlayer.IsPlaying) or nameof(AudioPlayer.DurationSeconds))
            RefreshPlayBar();
    }

    private bool _hasFile;

    /// <summary>m:ss.t with the tenth floored, so 59.96 s reads 0:59.9 and never 0:60.0; same text in every locale.</summary>
    private static string ClockTenths(double s)
    {
        if (s < 0 || double.IsNaN(s)) s = 0;
        var tenths = (long)Math.Floor(s * 10);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{tenths / 600}:{tenths / 10 % 60:00}.{tenths % 10}");
    }
    private static string Clock(double s)
    {
        if (s < 0 || double.IsNaN(s)) s = 0;
        var whole = (long)Math.Floor(s);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{whole / 60}:{whole % 60:00}");
    }

    /// <summary>The play button shows pause while this waveform's audio plays; the readout shows position / length.</summary>
    public void RefreshPlayBar()
    {
        var mine = AudioPlayer.Instance.NowPlayingId == _playerId;
        PlayIcon.Kind = mine && AudioPlayer.Instance.IsPlaying ? Controls.TransportKind.Pause : Controls.TransportKind.Play;
        var pos = mine ? AudioPlayer.Instance.PositionSeconds : 0;
        var len = mine && AudioPlayer.Instance.DurationSeconds > 0 ? AudioPlayer.Instance.DurationSeconds : (Wave.Peaks?.DurationSeconds ?? 0);
        TimeText.Text = $"{ClockTenths(pos)} / {Clock(len)}";
        PlayBtn.IsEnabled = _hasFile;
        UpdateEomLit();
    }

    /// <summary>The EOM button lights while the playhead (of this song's playback) is at or past the EOM marker.</summary>
    private void UpdateEomLit()
    {
        var lit = EomMs is int m && AudioPlayer.Instance.NowPlayingId == _playerId && AudioPlayer.Instance.PositionSeconds * 1000 >= m;
        EomBtn.Classes.Set("lit", lit);
    }

    private static string Fmt(int? ms) => ms is int m ? $"{m / 60000}:{m / 1000 % 60:00}.{m % 1000 / 100}" : "";

    private static int? Parse(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return null;
        double total = 0;
        foreach (var part in t.Split(':'))
        {
            if (!double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)) return null;
            total = total * 60 + v;
        }
        return (int)Math.Round(total * 1000);
    }

    /// <summary>Apply what is typed in the Intro and EOM boxes (it normally applies on Enter or when the box loses focus).</summary>
    public void CommitBoxes()
    {
        OnIntroBoxCommit(this, new RoutedEventArgs());
        OnEomBoxCommit(this, new RoutedEventArgs());
    }

    private void SyncBoxes()
    {
        _syncingBoxes = true;
        IntroBox.Text = Fmt(IntroMs); EomBox.Text = Fmt(EomMs);
        _syncingBoxes = false;
    }

    private void OnIntroBoxCommit(object? s, RoutedEventArgs e) { if (!_syncingBoxes) { var v = Parse(IntroBox.Text); if (v != IntroMs) IntroMs = v; else SyncBoxes(); } }
    private void OnEomBoxCommit(object? s, RoutedEventArgs e) { if (!_syncingBoxes) { var v = Parse(EomBox.Text); if (v != EomMs) EomMs = v; else SyncBoxes(); } }
    private void OnBoxKey(object? s, KeyEventArgs e) { if (e.Key == Key.Enter && s is TextBox tb) { if (tb == IntroBox) OnIntroBoxCommit(s, e); else OnEomBoxCommit(s, e); e.Handled = true; } }

    private int? PlayheadMs => AudioPlayer.Instance.NowPlayingId == _playerId ? (int)Math.Round(AudioPlayer.Instance.PositionSeconds * 1000) : null;
    private void OnSetIntro(object? s, RoutedEventArgs e) { if (PlayheadMs is int m) IntroMs = m; }
    private void OnSetEom(object? s, RoutedEventArgs e) { if (PlayheadMs is int m) EomMs = m; }
    private void OnClearIntro(object? s, RoutedEventArgs e) => IntroMs = null;
    private void OnClearEom(object? s, RoutedEventArgs e) => EomMs = null;
    private void OnPlayIntro(object? s, RoutedEventArgs e) => PlayFrom(Math.Max(0, (IntroMs ?? 0) / 1000.0 - 4));
    private void OnPlayEom(object? s, RoutedEventArgs e) => PlayFrom(Math.Max(0, (EomMs ?? 0) / 1000.0 - 4));
    private void OnFit(object? s, RoutedEventArgs e) => Wave.ZoomToFit();
    private void OnStop(object? s, RoutedEventArgs e) { if (AudioPlayer.Instance.NowPlayingId == _playerId) AudioPlayer.Instance.Stop(); }

    private void OnPlayPause(object? s, RoutedEventArgs e)
    {
        if (AudioPlayer.Instance.NowPlayingId == _playerId) AudioPlayer.Instance.Pause();
        else PlayFrom(0);
    }

    private void PlayFrom(double sec)
    {
        if (FilePath is null || !File.Exists(FilePath)) return;
        AudioPlayer.Instance.Play(FilePath, _playerId, System.IO.Path.GetFileName(FilePath), sec);
    }

    private void OnKey(object? s, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        switch (e.Key)
        {
            case Key.I: OnSetIntro(s, e); e.Handled = true; break;
            case Key.E: OnSetEom(s, e); e.Handled = true; break;
            case Key.Space: OnPlayPause(s, e); e.Handled = true; break;
        }
    }
}
