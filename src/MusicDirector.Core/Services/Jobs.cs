using System.Collections.Concurrent;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scanner;
using MusicDirector.Core.Ai;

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

/// <summary>Background EOM detection (end of message, by audio level) over many songs, 4 at a time. Each EOM is written
/// to the library as soon as it is found; nothing is written after a cancel. Songs with no audio above the level are
/// reported, not changed.</summary>
public sealed class EomJob
{
    public int Total { get; }
    public int Completed => _completed;
    public string Status { get; private set; } = "running";   // running | done | cancelled | failed
    public string? Error { get; private set; }
    public double LevelDb { get; }
    public ConcurrentDictionary<string, int?> Results { get; } = new();
    /// <summary>Why a song's CART chunk was not written (its library value was still saved), one line per song.</summary>
    public ConcurrentBag<string> CartNotes { get; } = new();
    public int CartWritten => _cartWritten;
    /// <summary>What happened to each song: kind is saved, kept, refused or silent (nothing louder than the level, or unreadable).</summary>
    public sealed record Outcome(string Kind, int? Ms, int PreviousMs, string? Note);
    public ConcurrentDictionary<string, Outcome> Outcomes { get; } = new();
    /// <summary>Re-analyse songs that already have an EOM and replace it (the user ticked the option).</summary>
    public bool Replace { get; }
    /// <summary>Songs that turned out to have an EOM already (set by someone meanwhile, or in the file): left exactly as they were.</summary>
    public int Kept => _kept;
    /// <summary>Songs whose detected EOM fell outside the library's song length, or that could not be saved.</summary>
    public int Refused => _refused;
    private int _cartWritten, _kept, _refused;
    private readonly string _musicFolder;
    public event Action? Changed;

    private int _completed;
    private readonly CancellationTokenSource _cts = new();
    private readonly Db _db;
    private readonly Tenant _tenant;
    private readonly List<(string SongId, string Path)> _work;

    public EomJob(Db db, Tenant tenant, List<(string SongId, string Path)> work, double levelDb, string musicFolder = "", bool replace = false)
    {
        _db = db; _tenant = tenant; _work = work; LevelDb = EomDetector.ClampLevel(levelDb); _musicFolder = musicFolder; Replace = replace;
        Total = work.Count;
    }

    public bool IsRunning => Status == "running";

    public Task Run() => Task.Run(async () =>
    {
        try
        {
            await Parallel.ForEachAsync(_work, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = _cts.Token }, (item, token) =>
            {
                int? eom = EomDetector.DetectMs(item.Path, LevelDb);
                if (token.IsCancellationRequested) return ValueTask.CompletedTask;
                if (eom is int e && e >= 500)
                {
                    try
                    {
                        using var c = _db.Open();
                        var row = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = item.SongId, g = _tenant.GroupId });
                        if (row is null) eom = null;
                        else
                        {
                            // library first, then the file's CART chunk, with no questions asked; a file that cannot be written is only noted
                            var res = AiApplyService.StoreEom(c, row, e, true, _musicFolder, Replace);
                            if (res.Kept) { eom = null; Interlocked.Increment(ref _kept); Outcomes[item.SongId] = new("kept", null, row.SeguePointMs, null); }
                            else if (!res.Saved) { eom = null; Interlocked.Increment(ref _refused); Outcomes[item.SongId] = new("refused", e, row.SeguePointMs, res.Note); }
                            else
                            {
                                Outcomes[item.SongId] = new("saved", e, row.SeguePointMs, res.Note);
                                if (res.Note is null) { if (AudioFormats.IsWav(row.FilePath)) Interlocked.Increment(ref _cartWritten); }
                                else CartNotes.Add($"{(row.Title.Length > 0 ? row.Title : row.Id)}: {res.Note}");
                            }
                        }
                    }
                    catch (Exception ex) { eom = null; Interlocked.Increment(ref _refused); Outcomes[item.SongId] = new("refused", e, 0, ex.Message); }
                }
                else { eom = null; Outcomes[item.SongId] = new("silent", null, 0, null); }
                Results[item.SongId] = eom;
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
    /// <summary>The song being listened to and how far through it the detector is (0 to 1); a slow processor can spend minutes on one song.</summary>
    public string CurrentTitle { get; private set; } = "";
    public double Fraction { get; private set; }
    public List<ItemResult> Results { get; } = new();
    /// <summary>True only for a job whose results wait for the user to review and apply them (the Detect Intros page). Jobs started from AI Tools or Import save as they go, so a finished one never holds anything back.</summary>
    public bool NeedsReview { get; set; }
    /// <summary>Something would be lost if the program closed now: the job is running, or its results still wait for review.</summary>
    public bool HoldsWork => IsRunning || (NeedsReview && Results.Any(r => r.Status == "ok"));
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
                CurrentTitle = title; Fraction = 0; Changed?.Invoke();
                try { r = await _detector.DetectAsync(resolved, ModelSize, IntroDetector.MaxSeconds, ct, new Progress<double>(f => { Fraction = f; Changed?.Invoke(); })); }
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
        Fraction = 0;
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
