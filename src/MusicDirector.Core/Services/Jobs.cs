using System.Collections.Concurrent;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;

namespace MusicDirector.Core.Services;

/// <summary>Background BPM detection over many songs (4 at a time). Each result is written as soon
/// as it arrives, so progress survives a crash; nothing is written after a cancel.</summary>
public sealed class BpmJob
{
    public string Id { get; } = Guid.NewGuid().ToString();
    public int Total { get; }
    public int Completed => _completed;
    public string Status { get; private set; } = "running";   // running | done | cancelled | failed
    public string? Error { get; private set; }
    public ConcurrentDictionary<string, int?> Results { get; } = new();
    public event Action? Changed;

    private int _completed;
    private readonly CancellationTokenSource _cts = new();
    private readonly Db _db;
    private readonly Tenant _tenant;
    private readonly List<(string SongId, string Path)> _work;
    private readonly bool _useAbyssmedia;
    private readonly string _exe;

    public BpmJob(Db db, Tenant tenant, List<(string SongId, string Path)> work, bool useAbyssmedia, string exe)
    {
        _db = db; _tenant = tenant; _work = work; _useAbyssmedia = useAbyssmedia; _exe = exe;
        Total = work.Count;
    }

    public bool IsRunning => Status == "running";

    public Task Run() => Task.Run(async () =>
    {
        try
        {
            var ct = _cts.Token;
            await Parallel.ForEachAsync(_work, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (item, token) =>
            {
                int? bpm = null;
                try
                {
                    bpm = _useAbyssmedia ? BpmDetector.DetectAbyssmedia(_exe, item.Path) : BpmDetector.Detect(item.Path, 10, 30);
                }
                catch { }
                if (token.IsCancellationRequested) return ValueTask.CompletedTask;
                if (bpm is int b)
                {
                    try
                    {
                        using var c = _db.Open();
                        Db.Execute(c, "UPDATE songs SET bpm = @b, tempo = @t WHERE id = @id AND group_id = @g", new { b, t = BpmDetector.TempoLabel(b), id = item.SongId, g = _tenant.GroupId });
                    }
                    catch { }
                }
                Results[item.SongId] = bpm;
                Interlocked.Increment(ref _completed);
                Changed?.Invoke();
                return ValueTask.CompletedTask;
            });
            if (Status == "running") Status = _cts.IsCancellationRequested ? "cancelled" : "done";
        }
        catch (OperationCanceledException) { if (Status == "running") Status = "cancelled"; }
        catch (Exception e) { Status = "failed"; Error = e.Message; }
        Changed?.Invoke();
    });

    public void Cancel()
    {
        _cts.Cancel();
        if (Status == "running") Status = "cancelled";
        Changed?.Invoke();
    }
}

/// <summary>Background Whisper intro detection, one song at a time (the model is memory-heavy).</summary>
public sealed class IntroJob
{
    public sealed class ItemResult
    {
        public string SongId { get; init; } = "";
        public string Title { get; init; } = "";
        public string File { get; init; } = "";
        public string Status { get; set; } = "";       // ok | skipped | error
        public string Reason { get; set; } = "";
        public int? IntroMs { get; set; }
        public string FirstWords { get; set; } = "";
        public bool Accepted { get; set; }
    }

    public string Id { get; } = Guid.NewGuid().ToString();
    public int Total { get; }
    public int Completed => Results.Count;
    public string Status { get; private set; } = "running";
    public string? Error { get; private set; }
    public List<ItemResult> Results { get; } = new();
    public string ModelSize { get; }
    public bool WriteCart { get; }
    public event Action? Changed;

    private readonly CancellationTokenSource _cts = new();
    private readonly IntroDetector _detector;
    private readonly List<(string SongId, string Title, string FilePath)> _work;
    private readonly string _musicFolder;
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public IntroJob(IntroDetector detector, List<(string SongId, string Title, string FilePath)> work, string modelSize, bool writeCart, string musicFolder)
    {
        _detector = detector; _work = work; ModelSize = modelSize; WriteCart = writeCart; _musicFolder = musicFolder;
        Total = work.Count;
    }

    public bool IsRunning => Status == "running";

    public static bool Busy => OneAtATime.CurrentCount == 0;

    public Task Run() => Task.Run(async () =>
    {
        if (!await OneAtATime.WaitAsync(0))
        {
            Status = "failed"; Error = "The intro detector is busy. Try again in a few minutes."; Changed?.Invoke(); return;
        }
        try
        {
            var ct = _cts.Token;
            await _detector.EnsureModelAsync(ModelSize, null, ct);
            foreach (var (songId, title, fpath) in _work)
            {
                if (ct.IsCancellationRequested) break;
                var resolved = AudioPaths.ResolveAudioFile(fpath, _musicFolder);
                if (resolved is null) { Record(new ItemResult { SongId = songId, Title = title, File = fpath, Status = "skipped", Reason = "file not found" }); continue; }
                IntroDetector.Result r;
                try { r = await _detector.DetectAsync(resolved, ModelSize, IntroDetector.MaxSeconds, ct); }
                catch (OperationCanceledException) { break; }
                catch (Exception e) { Record(new ItemResult { SongId = songId, Title = title, File = fpath, Status = "error", Reason = "detection failed: " + e.Message }); continue; }
                if (r.Error is not null) { Record(new ItemResult { SongId = songId, Title = title, File = fpath, Status = "error", Reason = r.Error }); continue; }
                if (r.IntroSeconds is null) { Record(new ItemResult { SongId = songId, Title = title, File = fpath, Status = "skipped", Reason = $"no vocals found in the first {IntroDetector.MaxSeconds} s" }); continue; }
                Record(new ItemResult { SongId = songId, Title = title, File = fpath, Status = "ok", IntroMs = (int)Math.Round(r.IntroSeconds.Value * 1000), FirstWords = r.FirstWords, Accepted = true });
            }
            if (Status == "running") Status = _cts.IsCancellationRequested ? "cancelled" : "done";
        }
        catch (OperationCanceledException) { if (Status == "running") Status = "cancelled"; }
        catch (Exception e) { Status = "failed"; Error = e.Message; }
        finally { OneAtATime.Release(); }
        Changed?.Invoke();
    });

    private void Record(ItemResult r)
    {
        lock (Results) Results.Add(r);
        Changed?.Invoke();
    }

    public void Cancel()
    {
        _cts.Cancel();
        if (Status == "running") Status = "cancelled";
        Changed?.Invoke();
    }
}
