using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NAudio.Wave;

namespace MusicDirector.App;

/// <summary>One shared player (the web app's &lt;audio&gt; element). Plays a file from an optional
/// start point and stops at an optional end point; a second Play replaces the first.</summary>
public sealed partial class AudioPlayer : ObservableObject, IDisposable
{
    public static AudioPlayer Instance { get; } = new();

    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private string? _nowPlayingId;
    [ObservableProperty] private string _nowPlayingLabel = "";
    [ObservableProperty] private double _positionSeconds;
    [ObservableProperty] private double _durationSeconds;
    [ObservableProperty] private string? _error;

    private WaveOutEvent? _out;
    private AudioFileReader? _reader;
    private double _stopAtSeconds = double.MaxValue;
    private readonly DispatcherTimer _timer;
    private int _generation;

    /// <summary>Raised when playback reaches its end point or the file ends.</summary>
    public event Action? Finished;

    private AudioPlayer()
    {
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Tick();
    }

    /// <summary>A file is loaded (playing or paused); the transport bar shows while this is true.</summary>
    public bool HasTrack => NowPlayingId is not null;
    public bool IsPaused => HasTrack && !IsPlaying;
    public string PlayPauseGlyph => IsPlaying ? "⏸" : "▶";
    public Controls.TransportKind PlayKind => IsPlaying ? Controls.TransportKind.Pause : Controls.TransportKind.Play;
    partial void OnNowPlayingIdChanged(string? value) { OnPropertyChanged(nameof(HasTrack)); OnPropertyChanged(nameof(IsPaused)); }
    partial void OnIsPlayingChanged(bool value) { OnPropertyChanged(nameof(IsPaused)); OnPropertyChanged(nameof(PlayPauseGlyph)); OnPropertyChanged(nameof(PlayKind)); }

    public string PositionText => $"{Fmt(PositionSeconds)} / {Fmt(DurationSeconds)}";
    private static string Fmt(double s) => s < 0 || double.IsNaN(s) ? "0:00" : $"{(int)s / 60}:{(int)s % 60:00}";
    partial void OnPositionSecondsChanged(double value) => OnPropertyChanged(nameof(PositionText));
    /// <summary>The seek slider needs a range even when nothing is loaded.</summary>
    public double SliderMax => DurationSeconds > 0 ? DurationSeconds : 1;
    partial void OnDurationSecondsChanged(double value) { OnPropertyChanged(nameof(PositionText)); OnPropertyChanged(nameof(SliderMax)); }

    /// <summary>Start playing. Returns false (with Error set) when the file cannot be opened.</summary>
    public bool Play(string filePath, string id, string label, double startSeconds = 0, double? stopAtSeconds = null)
    {
        Stop();
        Error = null;
        try
        {
            var reader = new AudioFileReader(filePath);
            var dur = reader.TotalTime.TotalSeconds;
            if (startSeconds > 0 && startSeconds < dur) reader.CurrentTime = TimeSpan.FromSeconds(startSeconds);
            var dev = new WaveOutEvent { DesiredLatency = 150 };
            dev.Init(reader);
            var gen = ++_generation;
            dev.PlaybackStopped += (_, e) => OnUi(() =>
            {
                if (gen != _generation) return;
                if (e.Exception is not null) Error = e.Exception.Message;
                Cleanup();
                Finished?.Invoke();
            });
            _reader = reader; _out = dev;
            _stopAtSeconds = stopAtSeconds ?? double.MaxValue;
            NowPlayingId = id; NowPlayingLabel = label;
            DurationSeconds = dur; PositionSeconds = startSeconds;
            dev.Play();
            IsPlaying = true;
            _timer.Start();
            return true;
        }
        catch (Exception e)
        {
            Error = $"Could not play {Path.GetFileName(filePath)}: {e.Message}";
            Cleanup();
            return false;
        }
    }

    public void Toggle(string filePath, string id, string label, double startSeconds = 0, double? stopAtSeconds = null)
    {
        if (IsPlaying && NowPlayingId == id) Stop(); else Play(filePath, id, label, startSeconds, stopAtSeconds);
    }

    /// <summary>Toggle pause; the file stays loaded so the bar keeps showing.</summary>
    public void Pause()
    {
        if (_out is null) return;
        if (_out.PlaybackState == PlaybackState.Playing) { _out.Pause(); _timer.Stop(); IsPlaying = false; }
        else if (_out.PlaybackState == PlaybackState.Paused) { _out.Play(); _timer.Start(); IsPlaying = true; }
    }

    public void Seek(double seconds)
    {
        if (_reader is null) return;
        _reader.CurrentTime = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, Math.Max(0, DurationSeconds - 0.1)));
        PositionSeconds = _reader.CurrentTime.TotalSeconds;
    }

    public void Stop()
    {
        _generation++;
        var o = _out;
        Cleanup();
        try { o?.Stop(); } catch { }
        try { o?.Dispose(); } catch { }
    }

    private void Cleanup()
    {
        _timer.Stop();
        var r = _reader; _reader = null;
        var o = _out; _out = null;
        try { r?.Dispose(); } catch { }
        if (o is not null) { try { o.Dispose(); } catch { } }
        IsPlaying = false; NowPlayingId = null;
    }

    private void Tick()
    {
        if (_reader is null || _out is null) return;
        PositionSeconds = _reader.CurrentTime.TotalSeconds;
        if (PositionSeconds >= _stopAtSeconds)
        {
            Stop();
            Finished?.Invoke();
        }
    }

    private static void OnUi(Action a)
    {
        if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a);
    }

    public void Dispose() => Stop();
}
