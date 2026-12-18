using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NAudio.Wave;

namespace MusicDirector.App;

/// <summary>The Log Editor's mix preview: the last 10 s of song A, a 1 s crossfade, then 8 s of
/// song B. Only one preview plays at a time.</summary>
public sealed partial class TransitionPlayer : ObservableObject
{
    public static TransitionPlayer Instance { get; } = new();
    private const double Tail = 10, Fade = 1, BTail = 8;

    [ObservableProperty] private string? _playingEntryId;
    public bool IsPlaying => PlayingEntryId is not null;

    private AudioFileReader? _a, _b;
    private WaveOutEvent? _outA, _outB;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private DateTime _bStartedAt;
    private bool _bStarted;
    private int _gen;

    private TransitionPlayer() { _timer.Tick += (_, _) => Tick(); }

    partial void OnPlayingEntryIdChanged(string? value) => OnPropertyChanged(nameof(IsPlaying));

    public string? Error { get; private set; }

    public bool Start(string entryId, string pathA, string pathB, int durationAms)
    {
        Stop();
        Error = null;
        try
        {
            _a = new AudioFileReader(pathA); _b = new AudioFileReader(pathB);
            var durA = durationAms > 0 ? durationAms / 1000.0 : _a.TotalTime.TotalSeconds;
            if (durA > Tail) _a.CurrentTime = TimeSpan.FromSeconds(Math.Min(durA - Tail, Math.Max(0, _a.TotalTime.TotalSeconds - 0.1)));
            _a.Volume = 1f; _b.Volume = 0f;
            _outA = new WaveOutEvent { DesiredLatency = 150 }; _outA.Init(_a);
            _outB = new WaveOutEvent { DesiredLatency = 150 }; _outB.Init(_b);
            var gen = ++_gen;
            _outA.PlaybackStopped += (_, _) => Dispatcher.UIThread.Post(() => { if (gen == _gen) OnAEnded(); });
            _bStarted = false;
            _outA.Play();
            PlayingEntryId = entryId;
            _timer.Start();
            _ = Task.Delay(TimeSpan.FromSeconds(Tail + Fade + BTail + 20)).ContinueWith(_ => Dispatcher.UIThread.Post(() => { if (gen == _gen) Stop(); }));
            return true;
        }
        catch (Exception e) { Error = e.Message; Stop(); return false; }
    }

    private void StartB()
    {
        if (_bStarted || _outB is null) return;
        _bStarted = true; _bStartedAt = DateTime.UtcNow;
        _outB.Play();
    }

    private void OnAEnded()
    {
        if (_b is not null) _b.Volume = 1f;
        StartB();
    }

    private void Tick()
    {
        if (_a is null || _b is null) return;
        var remaining = _a.TotalTime.TotalSeconds - _a.CurrentTime.TotalSeconds;
        if (!_bStarted && remaining <= Fade) StartB();
        if (_bStarted && _outA?.PlaybackState == PlaybackState.Playing)
        {
            var p = Math.Clamp((Fade - Math.Max(0, remaining)) / Fade, 0, 1);
            _a.Volume = (float)(1 - p); _b.Volume = (float)p;
        }
        if (_bStarted && (DateTime.UtcNow - _bStartedAt).TotalSeconds >= Fade + BTail) Stop();
    }

    public void Stop()
    {
        _gen++;
        _timer.Stop();
        foreach (var o in new[] { _outA, _outB }) { try { o?.Stop(); o?.Dispose(); } catch { } }
        foreach (var r in new[] { _a, _b }) { try { r?.Dispose(); } catch { } }
        _outA = _outB = null; _a = _b = null;
        PlayingEntryId = null;
    }
}
