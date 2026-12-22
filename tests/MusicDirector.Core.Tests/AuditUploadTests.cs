using System.Net;
using System.Net.Sockets;
using MusicDirector.Core.CloudBackup;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The background audit uploads after a Generate: bounded, one at a time, short deadlines, retried only when a retry can help, and never
/// able to hold up a manual send. Plus: the client for the licensing server never follows a redirect.</summary>
public class AuditUploadTests
{
    private static async Task Until(Func<bool> cond, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        while (!cond()) { if (DateTime.UtcNow > until) throw new TimeoutException("condition not met"); await Task.Delay(10); }
    }

    // ── one call's deadline ──────────────────────────────────────────────────

    [Fact]
    public async Task A_call_that_never_answers_ends_at_its_own_deadline_with_a_sentence()
    {
        var t0 = DateTime.UtcNow;
        var e = await Assert.ThrowsAsync<CloudBackupException>(() => AuditCall.RunAsync<int>(TimeSpan.FromMilliseconds(150), default, async ct => { await Task.Delay(Timeout.Infinite, ct); return 1; }));
        Assert.Contains("did not answer", e.Message);
        Assert.Null(e.StatusCode);
        Assert.True(AuditCall.Retryable(e));                                  // a timeout is the kind of failure a retry may fix
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task The_callers_own_cancel_is_still_a_cancel_not_a_timeout_message()
    {
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AuditCall.RunAsync<int>(TimeSpan.FromSeconds(30), cts.Token, async ct => { await Task.Delay(Timeout.Infinite, ct); return 1; }));
    }

    [Fact]
    public async Task Other_failures_become_a_message_and_a_server_refusal_keeps_its_status()
    {
        var odd = await Assert.ThrowsAsync<CloudBackupException>(() => AuditCall.RunAsync<int>(TimeSpan.FromSeconds(5), default, _ => throw new InvalidOperationException("boom")));
        Assert.Contains("boom", odd.Message);
        var refused = await Assert.ThrowsAsync<CloudBackupException>(() => AuditCall.RunAsync<int>(TimeSpan.FromSeconds(5), default, _ => throw new CloudBackupException("no", 401)));
        Assert.Equal(401, refused.StatusCode);
        Assert.Equal(7, await AuditCall.RunAsync(TimeSpan.FromSeconds(5), default, _ => Task.FromResult(7)));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(429, false)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(413, false)]
    public void Only_a_unreachable_or_failing_server_is_worth_a_retry(int? status, bool retry) =>
        Assert.Equal(retry, AuditCall.Retryable(new CloudBackupException("x", status)));

    [Fact]
    public void A_plain_exception_is_not_retried() => Assert.False(AuditCall.Retryable(new InvalidOperationException()));

    // ── the queue ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_long_generate_queues_at_most_the_cap_one_at_a_time_and_skips_the_rest()
    {
        var logs = new List<string>();
        var q = new AuditUploadQueue(maxPending: 20, retryDelay: TimeSpan.FromMilliseconds(20), log: m => { lock (logs) logs.Add(m); });
        var gate = new TaskCompletionSource(); int running = 0, maxRunning = 0; var sent = new List<int>();
        var accepted = new List<bool>();
        for (int i = 0; i < 30; i++)
        {
            int n = i;
            accepted.Add(q.Enqueue("day " + n, async () =>
            {
                var r = Interlocked.Increment(ref running); lock (sent) maxRunning = Math.Max(maxRunning, r);
                await gate.Task;
                lock (sent) sent.Add(n);
                Interlocked.Decrement(ref running);
            }));
        }
        Assert.Equal(20, accepted.Count(x => x)); Assert.Equal(10, accepted.Count(x => !x));
        Assert.Equal(20, q.Pending);
        Assert.Equal(10, logs.Count(l => l.Contains("skipped")));
        gate.SetResult();
        await Until(() => q.Pending == 0);
        Assert.Equal(Enumerable.Range(0, 20).ToList(), sent);                 // in order, and only the first 20 days
        Assert.Equal(1, maxRunning);                                          // one at a time
    }

    [Fact]
    public async Task While_the_worker_is_stuck_enqueue_and_pending_still_answer_and_a_manual_call_still_runs()
    {
        var q = new AuditUploadQueue(20, TimeSpan.FromMilliseconds(20));
        var never = new TaskCompletionSource();
        q.Enqueue("stuck", () => never.Task);
        await Until(() => q.Pending == 1);
        var t0 = DateTime.UtcNow;
        q.Enqueue("next", () => Task.CompletedTask);                           // returns at once
        var pending = q.Pending;
        var manual = await AuditCall.RunAsync(TimeSpan.FromSeconds(5), default, _ => Task.FromResult("sent"));   // a manual send shares nothing with the worker
        Assert.Equal("sent", manual);
        Assert.Equal(2, pending);
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(2));
        never.SetResult();
        await Until(() => q.Pending == 0);
    }

    [Theory]
    [InlineData(500, 2)]    // server error: one more try
    [InlineData(null, 2)]   // unreachable: one more try
    [InlineData(429, 1)]    // limit reached: logged, not retried
    [InlineData(401, 1)]
    [InlineData(400, 1)]
    [InlineData(413, 1)]
    public async Task A_failing_upload_is_tried_again_once_and_only_when_that_can_help(int? status, int expectedCalls)
    {
        var logs = new List<string>();
        var q = new AuditUploadQueue(20, TimeSpan.FromMilliseconds(40), m => { lock (logs) logs.Add(m); });
        int calls = 0;
        q.Enqueue("day", () => { Interlocked.Increment(ref calls); throw new CloudBackupException("fail", status); });
        await Until(() => q.Pending == 0 && Volatile.Read(ref calls) >= 1);
        await Task.Delay(300);                                                // long enough for a second try, if there is one
        Assert.Equal(expectedCalls, Volatile.Read(ref calls));
        Assert.Equal(0, q.Pending);
        lock (logs) Assert.NotEmpty(logs);                                    // every failure is logged
    }

    [Fact]
    public async Task A_retry_that_works_ends_the_story_and_a_retry_waiting_counts_toward_the_cap()
    {
        var q = new AuditUploadQueue(maxPending: 2, retryDelay: TimeSpan.FromMilliseconds(400));
        int a = 0, b = 0, c = 0; var gate = new TaskCompletionSource();
        q.Enqueue("A", () => { if (Interlocked.Increment(ref a) == 1) throw new CloudBackupException("down", 503); return Task.CompletedTask; });
        await Until(() => Volatile.Read(ref a) == 1 && q.Pending == 1);       // A failed and is waiting to retry
        Assert.True(q.Enqueue("B", async () => { Interlocked.Increment(ref b); await gate.Task; }));
        Assert.False(q.Enqueue("C", () => { Interlocked.Increment(ref c); return Task.CompletedTask; }));   // the waiting retry takes a place
        gate.SetResult();
        await Until(() => q.Pending == 0 && Volatile.Read(ref a) == 2);
        Assert.Equal((2, 1, 0), (a, b, c));
    }

    // ── no redirects ─────────────────────────────────────────────────────────

    private static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.Server.LocalEndPoint!).Port; l.Stop(); return p; }

    private static async Task<(HttpListener Listener, List<string> TokensSeen, Task Loop)> Serve(int port, Func<HttpListenerRequest, HttpListenerResponse, Task> handle)
    {
        var l = new HttpListener(); l.Prefixes.Add($"http://127.0.0.1:{port}/"); l.Start();
        var seen = new List<string>();
        var loop = Task.Run(async () =>
        {
            try
            {
                while (l.IsListening)
                {
                    var ctx = await l.GetContextAsync();
                    lock (seen) seen.Add(ctx.Request.Headers["X-Backup-Token"] ?? "");
                    await handle(ctx.Request, ctx.Response); ctx.Response.Close();
                }
            }
            catch { /* listener stopped */ }
        });
        await Task.Delay(50);
        return (l, seen, loop);
    }

    [Fact]
    public async Task The_client_does_not_follow_a_redirect_so_the_token_never_reaches_another_address()
    {
        int portB = FreePort(), portA = FreePort();
        var (b, seenB, _) = await Serve(portB, (_, r) => { r.StatusCode = 200; return Task.CompletedTask; });
        var (a, seenA, _) = await Serve(portA, (_, r) => { r.StatusCode = 302; r.RedirectLocation = $"http://127.0.0.1:{portB}/elsewhere"; return Task.CompletedTask; });
        try
        {
            var token = "tok-" + new string('b', 60);
            var safe = new CloudBackupClient(CloudBackupClient.CreateHttpClient(TimeSpan.FromSeconds(10)), $"http://127.0.0.1:{portA}", "musicdirector", "install-1234", token);
            var e = await Assert.ThrowsAsync<CloudBackupException>(() => safe.ListAuditReportsAsync());
            Assert.Equal(302, e.StatusCode);
            lock (seenA) Assert.Single(seenA);
            lock (seenB) Assert.Empty(seenB);                                  // the redirect target never saw the token

            // the control: an ordinary client would have carried it along
            var naive = new CloudBackupClient(new HttpClient(), $"http://127.0.0.1:{portA}", "musicdirector", "install-1234", token);
            try { await naive.ListAuditReportsAsync(); } catch (Exception) { /* the stand-in target answers with an empty body: only whether it was reached matters */ }
            lock (seenB) Assert.Contains(token, seenB);
        }
        finally { a.Stop(); b.Stop(); }
    }
}
