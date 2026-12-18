using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NAudio.Wave;

namespace MusicDirector.App;

/// <summary>The Log Editor's mix preview. With an EOM (segue point) on song A: play A from a few
/// seconds before the EOM, start B exactly at the EOM and let A run out underneath, as the
/// automation would. Without an EOM: the last 10 s of A, a 1 s crossfade into B.
/// Only one preview plays at a time.</summary>
public sealed partial class TransitionPlayer : ObservableObject
{
    public static TransitionPlayer Instance { get; } = new();
    private const double Tail = 10, Fade = 1, BTail = 8, PreRoll = 6;

    [ObservableProperty] private string? _playingEntryId;
    [ObservableProperty] private string _status = "";
    public bool IsPlaying => PlayingEntryId is not null;

    private AudioFileReader? _a, _b;
    private WaveOutEvent? _outA, _outB;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private DateTime _bStartedAt;
    private bool _bStarted;
    private double? _segueAt;       // seconds into A where B starts (EOM), null = crossfade mode
    private int _gen;

    private TransitionPlayer() { _timer.Tick += (_, _) => Tick(); }

    partial void OnPlayingEntryIdChanged(string? value) => OnPropertyChanged(nameof(IsPlaying));

    public string? Error { get; private set; }

    /// <param name="segueAms">Song A's EOM (segue point) in ms, or 0 when it has none.</param>
    public bool Start(string entryId, string pathA, string pathB, int durationAms, int segueAms = 0)
    {
        Stop();
        Error = null;
        try
        {
            _a = new AudioFileReader(pathA); _b = new AudioFileReader(pathB);
            var durA = durationAms > 0 ? durationAms / 1000.0 : _a.TotalTime.TotalSeconds;
            var fileA = _a.TotalTime.TotalSeconds;
            _segueAt = segueAms > 0 && segueAms / 1000.0 < fileA ? segueAms / 1000.0 : null;
            var startA = _segueAt is double s ? Math.Max(0, s - PreRoll) : (durA > Tail ? durA - Tail : 0);
            if (startA > 0) _a.CurrentTime = TimeSpan.FromSeconds(Math.Min(startA, Math.Max(0, fileA - 0.1)));
            _a.Volume = 1f; _b.Volume = _segueAt is null ? 0f : 1f;
            _outA = new WaveOutEvent { DesiredLatency = 150 }; _outA.Init(_a);
            _outB = new WaveOutEvent { DesiredLatency = 150 }; _outB.Init(_b);
            var gen = ++_gen;
            _outA.PlaybackStopped += (_, _) => Dispatcher.UIThread.Post(() => { if (gen == _gen) OnAEnded(); });
            _bStarted = false;
            _outA.Play();
            PlayingEntryId = entryId;
            Status = _segueAt is null ? "Preview: last 10 s, 1 s crossfade (no EOM set)" : $"Preview: next song starts at the EOM ({_segueAt.Value / 60:0}:{_segueAt.Value % 60:00.0})";
            _timer.Start();
            _ = Task.Delay(TimeSpan.FromSeconds(PreRoll + Tail + Fade + BTail + 30)).ContinueWith(_ => Dispatcher.UIThread.Post(() => { if (gen == _gen) Stop(); }));
            return true;
        }
        catch (Exception e) { Error = e.Message; Stop(); return false; }
    }

    /// <summary>Song into a break: play A from just before its EOM (or its last 10 s) to the end, nothing follows.</summary>
    public bool StartSolo(string entryId, string pathA, int durationAms, int segueAms = 0)
    {
        Stop();
        Error = null;
        try
        {
            _a = new AudioFileReader(pathA);
            var fileA = _a.TotalTime.TotalSeconds;
            var durA = durationAms > 0 ? durationAms / 1000.0 : fileA;
            _segueAt = segueAms > 0 && segueAms / 1000.0 < fileA ? segueAms / 1000.0 : null;
            var startA = _segueAt is double s ? Math.Max(0, s - PreRoll) : (durA > Tail ? durA - Tail : 0);
            if (startA > 0) _a.CurrentTime = TimeSpan.FromSeconds(Math.Min(startA, Math.Max(0, fileA - 0.1)));
            _a.Volume = 1f;
            _outA = new WaveOutEvent { DesiredLatency = 150 }; _outA.Init(_a);
            var gen = ++_gen;
            _outA.PlaybackStopped += (_, _) => Dispatcher.UIThread.Post(() => { if (gen == _gen) Stop(); });
            _bStarted = true;   // nothing to start
            _outA.Play();
            PlayingEntryId = entryId;
            Status = _segueAt is null ? "Preview: last 10 s into the break (no EOM set)" : $"Preview: out-cue into the break, EOM at {_segueAt.Value / 60:0}:{_segueAt.Value % 60:00.0}";
            _ = Task.Delay(TimeSpan.FromSeconds(PreRoll + Tail + 30)).ContinueWith(_ => Dispatcher.UIThread.Post(() => { if (gen == _gen) Stop(); }));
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
        var pos = _a.CurrentTime.TotalSeconds;
        if (_segueAt is double segue)
        {
            // EOM mode: B starts at the EOM at full volume, A keeps playing until it ends
            if (!_bStarted && pos >= segue) StartB();
            if (_bStarted && (DateTime.UtcNow - _bStartedAt).TotalSeconds >= BTail && _outA?.PlaybackState != PlaybackState.Playing) Stop();
            if (_bStarted && (DateTime.UtcNow - _bStartedAt).TotalSeconds >= BTail + 12) Stop();
            return;
        }
        var remaining = _a.TotalTime.TotalSeconds - pos;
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
        PlayingEntryId = null; Status = "";
    }
}
