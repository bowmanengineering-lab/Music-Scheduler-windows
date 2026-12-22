using System.Net;
using System.Security.Cryptography;
using System.Text;
using MusicDirector.Core.CloudBackup;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Sending the rules audit to the licensing server: what goes on the wire, how failures read, and that the text this program
/// renders is what the server accepts.</summary>
public class AuditReportClientTests
{
    private sealed class Fake : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Seen = new();
        public readonly List<byte[]> Bodies = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Reply = _ => new(HttpStatusCode.OK);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Seen.Add(r); Bodies.Add(r.Content is null ? Array.Empty<byte>() : await r.Content.ReadAsByteArrayAsync(ct));
            return Reply(r);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static CloudBackupClient Client(Fake f) => new(new HttpClient(f), "https://lic.example/", "musicdirector", "install-1234", "tok-" + new string('a', 60));

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static string Echo(HttpRequestMessage r, byte[] body, string level = "ok", string station = "x", string date = "2026-12-21", string headline = "h") =>
        $"{{\"id\":7,\"createdAt\":\"2026-12-21T12:00:00Z\",\"station\":\"{station}\",\"date\":\"{date}\",\"level\":\"{level}\",\"headline\":\"{headline}\",\"sizeBytes\":{body.Length},\"sha256\":\"{Hex(body)}\"}}";

    [Fact]
    public async Task Upload_sends_the_text_with_ascii_headers_and_the_install_proof()
    {
        var f = new Fake(); byte[]? sent = null;
        f.Reply = r => Json(Echo(r, sent!, "warn", "Caf", "2026-12-21", "4 relaxed"));
        var text = "# Music Director rules audit\nStation: Café FM ✓\n";
        sent = new UTF8Encoding(false).GetBytes(text);
        var info = await Client(f).UploadAuditReportAsync(text, "Café FM ✓", new DateOnly(2026, 12, 21), "warn", "4 relaxed\r\nX-Injected: 1");
        Assert.Equal(7, info.Id); Assert.Equal("warn", info.Level); Assert.Equal(DateTimeKind.Utc, info.CreatedAt.Kind);

        var req = f.Seen.Single();
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://lic.example/api/install/audit-reports", req.RequestUri!.ToString());
        Assert.Equal("musicdirector", req.Headers.GetValues("X-Product").Single());
        Assert.Equal("install-1234", req.Headers.GetValues("X-Install-Id").Single());
        Assert.StartsWith("tok-", req.Headers.GetValues("X-Backup-Token").Single());
        Assert.Equal("2026-12-21", req.Headers.GetValues("X-Report-Date").Single());
        Assert.Equal("warn", req.Headers.GetValues("X-Report-Level").Single());
        Assert.Equal(Hex(sent), req.Headers.GetValues("X-Report-Sha256").Single());
        Assert.Equal(sent, f.Bodies.Single());
        foreach (var h in new[] { "X-Report-Station", "X-Report-Headline" })
        {
            var v = req.Headers.GetValues(h).Single();
            Assert.All(v, c => Assert.True(c > 32 && c < 127, $"{h} must be plain ASCII: {v}"));   // no raw non-ASCII, CR or LF can reach a header
        }
        Assert.Equal("Café FM ✓", Uri.UnescapeDataString(req.Headers.GetValues("X-Report-Station").Single()));
        Assert.Equal("4 relaxedX-Injected: 1", Uri.UnescapeDataString(req.Headers.GetValues("X-Report-Headline").Single()));   // control characters dropped, not sent
        Assert.Equal("text/plain", req.Content!.Headers.ContentType!.MediaType); Assert.Equal("utf-8", req.Content.Headers.ContentType.CharSet);
    }

    [Fact]
    public async Task Long_station_and_headline_are_cut_to_what_the_server_keeps_and_an_unknown_level_becomes_warn()
    {
        var f = new Fake(); byte[]? sent = null;
        f.Reply = r => Json(Echo(r, sent!));
        sent = Encoding.UTF8.GetBytes("# Music Director rules audit\n");
        await Client(f).UploadAuditReportAsync("# Music Director rules audit\n", new string('s', 500), new DateOnly(2026, 1, 2), "banana", new string('h', 900));
        var req = f.Seen.Single();
        Assert.Equal(100, Uri.UnescapeDataString(req.Headers.GetValues("X-Report-Station").Single()).Length);
        Assert.Equal(200, Uri.UnescapeDataString(req.Headers.GetValues("X-Report-Headline").Single()).Length);
        Assert.Equal("warn", req.Headers.GetValues("X-Report-Level").Single());
        Assert.Equal("2026-01-02", req.Headers.GetValues("X-Report-Date").Single());   // not the machine's date format
    }

    [Fact]
    public async Task A_broken_character_in_a_name_cannot_make_the_upload_throw()
    {
        var f = new Fake(); byte[]? sent = null;
        f.Reply = r => Json(Echo(r, sent!));
        sent = Encoding.UTF8.GetBytes("# Music Director rules audit\n");
        await Client(f).UploadAuditReportAsync("# Music Director rules audit\n", "Bad\uD800Name\uDC00!", new DateOnly(2026, 12, 21), "ok", "h\uD800");
        Assert.All(f.Seen.Single().Headers.GetValues("X-Report-Station").Single(), c => Assert.True(c > 32 && c < 127));
    }

    [Fact]
    public async Task A_report_over_the_server_limit_is_refused_without_a_request()
    {
        var f = new Fake();
        var big = "# Music Director rules audit\n" + new string('x', CloudBackupClient.MaxAuditReportBytes);
        var e = await Assert.ThrowsAsync<CloudBackupException>(() => Client(f).UploadAuditReportAsync(big, "s", new DateOnly(2026, 12, 21), "ok", "h"));
        Assert.Contains("at most", e.Message);
        Assert.Empty(f.Seen);
    }

    [Theory]
    [InlineData(401, "{\"error\":\"Not authorized.\"}", "did not accept")]
    [InlineData(403, "{\"error\":\"Cloud backup is not enabled for this installation.\"}", "not enabled")]
    [InlineData(413, "{\"error\":\"A report may be at most 2 MB.\"}", "at most 2 MB")]
    [InlineData(400, "{\"error\":\"That does not look like a Music Director rules audit.\"}", "does not look like")]
    [InlineData(429, "", "Too many")]
    [InlineData(500, "{\"error\":\"The report could not be stored.\"}", "could not be stored")]
    public async Task Failures_read_as_a_sentence_and_carry_the_status(int code, string body, string expect)
    {
        var f = new Fake(); f.Reply = _ => Json(body.Length == 0 ? "{}" : body, (HttpStatusCode)code);
        var e = await Assert.ThrowsAsync<CloudBackupException>(() => Client(f).UploadAuditReportAsync("# Music Director rules audit\n", "s", new DateOnly(2026, 12, 21), "ok", "h"));
        Assert.Equal(code, e.StatusCode); Assert.Contains(expect, e.Message);
    }

    [Fact]
    public async Task An_unreachable_server_is_a_message_not_a_crash_and_has_no_status()
    {
        var f = new Fake(); f.Reply = _ => throw new HttpRequestException("no route");
        var e = await Assert.ThrowsAsync<CloudBackupException>(() => Client(f).UploadAuditReportAsync("# Music Director rules audit\n", "s", new DateOnly(2026, 12, 21), "ok", "h"));
        Assert.Null(e.StatusCode); Assert.Contains("Could not reach", e.Message);
    }

    [Fact]
    public async Task A_server_that_stored_different_bytes_is_not_believed()
    {
        var f = new Fake(); f.Reply = _ => Json("{\"id\":1,\"createdAt\":\"2026-12-21T12:00:00Z\",\"sizeBytes\":3,\"sha256\":\"" + new string('0', 64) + "\"}");
        await Assert.ThrowsAsync<CloudBackupException>(() => Client(f).UploadAuditReportAsync("# Music Director rules audit\n", "s", new DateOnly(2026, 12, 21), "ok", "h"));
    }

    [Fact]
    public async Task List_get_and_delete_use_the_report_paths()
    {
        var f = new Fake();
        f.Reply = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith("/audit-reports")
            ? Json("{\"keep\":60,\"reports\":[{\"id\":9,\"createdAt\":\"2026-12-21T12:00:00Z\",\"station\":\"A\",\"date\":\"2026-12-21\",\"level\":\"error\",\"headline\":\"1 hard-rule break\",\"sizeBytes\":10,\"sha256\":\"x\"}]}")
            : r.Method == HttpMethod.Get ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("report text", Encoding.UTF8, "text/plain") }
            : Json("{\"deleted\":true}");
        var c = Client(f);
        var list = await c.ListAuditReportsAsync();
        Assert.Equal("error", list.Single().Level); Assert.Equal(9, list.Single().Id);
        Assert.Equal("report text", await c.GetAuditReportAsync(9));
        await c.DeleteAuditReportAsync(9);
        Assert.Equal(new[] { "/api/install/audit-reports", "/api/install/audit-reports/9", "/api/install/audit-reports/9" }, f.Seen.Select(r => r.RequestUri!.AbsolutePath).ToArray());
        Assert.Equal(HttpMethod.Delete, f.Seen[2].Method);
        Assert.All(f.Seen, r => Assert.True(r.Headers.Contains("X-Backup-Token")));
    }

    /// <summary>The contract with the server (AuditReportService.FirstLinePrefix, 2 MB, UTF-8 without NUL): what Audit.Render makes is accepted.</summary>
    [Fact]
    public void The_rendered_audit_meets_the_servers_acceptance_rules()
    {
        using var env = new TestEnv();
        var a = env.Cat("AAA", 0, 240);
        for (int i = 0; i < 6; i++) env.Song(a, env.Artist($"u{i}"));
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        var (log, _) = env.Gen(clk);
        using var c = env.Db.Open();
        var rep = Audit.Build(c, env.T, env.GetLog(log!.Id));
        var text = Audit.Render(rep);
        var sm = Audit.Summarize(rep);
        Assert.StartsWith("# Music Director rules audit", text);                         // the server refuses anything else
        Assert.DoesNotContain('\0', text);
        Assert.True(Encoding.UTF8.GetByteCount(text) < CloudBackupClient.MaxAuditReportBytes);
        Assert.Contains(sm.Level, new[] { "ok", "warn", "error" });
        Assert.True(sm.Headline.Length > 0);
        Assert.Equal(rep.Date, DateOnly.ParseExact(rep.Date.ToString("yyyy-MM-dd"), "yyyy-MM-dd"));   // the header date round-trips
    }
}
