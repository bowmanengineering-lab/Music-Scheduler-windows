namespace MusicDirector.Core.CloudBackup;

/// <summary>Rules for one audit call to the licensing server: its own short time limit, and which failures are worth another try.</summary>
public static class AuditCall
{
    /// <summary>The longest one audit call may take. (The shared client allows a backup ten minutes; an audit is a few tens of KB.)</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    /// <summary>Run <paramref name="work"/> with its own deadline. Hitting the deadline is a <see cref="CloudBackupException"/> (a message fit to show),
    /// not a hang and not a cancellation; the caller's own cancellation still surfaces as <see cref="OperationCanceledException"/>.</summary>
    public static async Task<T> RunAsync<T>(TimeSpan limit, CancellationToken ct, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try { return await work(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new CloudBackupException("The licensing server did not answer within " + (int)Math.Ceiling(limit.TotalSeconds) + " seconds."); }
        catch (CloudBackupException) { throw; }
        catch (Exception e) when (e is not OperationCanceledException) { throw new CloudBackupException("The audit could not be sent: " + e.Message, null, e); }
    }

    /// <summary>Only a server that could not be reached or failed (no status, or 5xx) may be tried again. A refusal (400/401/403/413) will not change,
    /// and 429 means the hourly limit is spent: asking again in five minutes meets the same limit.</summary>
    public static bool Retryable(Exception e) => e is CloudBackupException { StatusCode: null or >= 500 };
}

/// <summary>Audit uploads after a Generate, one at a time in the background. At most <see cref="MaxPending"/> are waiting, sending or waiting to retry;
/// more are skipped and logged, so a long range cannot pile up work or run into the server's hourly limit. A failure that is worth it
/// (see <see cref="AuditCall.Retryable"/>) is tried once more after <see cref="RetryDelay"/>; every failure is logged, none is thrown.
/// Nothing here holds a lock while a send is in progress, so a manual send never waits for it.</summary>
public sealed class AuditUploadQueue
{
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly Queue<(string What, Func<Task> Send, int Attempt)> _queue = new();
    private bool _worker, _inFlight;
    private int _retryWaiting;

    public AuditUploadQueue(int maxPending = 20, TimeSpan? retryDelay = null, Action<string>? log = null)
    { MaxPending = maxPending; RetryDelay = retryDelay ?? TimeSpan.FromMinutes(5); _log = log ?? (_ => { }); }

    public int MaxPending { get; }
    public TimeSpan RetryDelay { get; set; }

    /// <summary>Waiting, sending, or waiting to retry.</summary>
    public int Pending { get { lock (_lock) return PendingLocked(); } }
    private int PendingLocked() => _queue.Count + _retryWaiting + (_inFlight ? 1 : 0);

    /// <summary>Queue one upload. False (and a log line) when the queue is full.</summary>
    public bool Enqueue(string what, Func<Task> send) => Add(what, send, 0);

    private bool Add(string what, Func<Task> send, int attempt)
    {
        lock (_lock)
        {
            if (attempt == 0 && PendingLocked() >= MaxPending) { _log($"Audit upload for {what} skipped: {MaxPending} are already waiting."); return false; }
            if (attempt > 0) _retryWaiting = Math.Max(0, _retryWaiting - 1);
            _queue.Enqueue((what, send, attempt));
            if (_worker) return true;
            _worker = true;
        }
        _ = Task.Run(Work);
        return true;
    }

    private async Task Work()
    {
        while (true)
        {
            (string What, Func<Task> Send, int Attempt) item;
            lock (_lock)
            {
                if (_queue.Count == 0) { _worker = false; return; }
                item = _queue.Dequeue(); _inFlight = true;
            }
            try { await item.Send(); }
            catch (Exception e)
            {
                if (item.Attempt == 0 && AuditCall.Retryable(e))
                {
                    lock (_lock) _retryWaiting++;
                    _log($"Audit upload for {item.What} failed ({e.Message}); trying once more in {(int)RetryDelay.TotalMinutes} min.");
                    var again = item;
                    _ = Task.Run(async () => { try { await Task.Delay(RetryDelay); } catch { return; } Add(again.What, again.Send, 1); });
                }
                else _log($"Audit upload for {item.What} failed and will not be retried: {e.Message}");
            }
            finally { lock (_lock) _inFlight = false; }
        }
    }
}
