using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace MusicDirector.Core.CloudBackup;

/// <summary>One backup held in the cloud, as the licensing server lists it.</summary>
public sealed record CloudBackupInfo(int Id, DateTime CreatedAt, long SizeBytes, string Sha256, string? Label, string? Machine = null, bool Mine = true);   // Machine / Mine: the PC that made it (a station's PCs see each other's backups)

/// <summary>One rules-audit report held on the licensing server, as it lists it.</summary>
public sealed record AuditReportInfo(int Id, DateTime CreatedAt, string Station, string Date, string Level, string Headline, long SizeBytes, string Sha256);

/// <summary>A cloud backup call that failed, with a message fit to show.</summary>
public sealed class CloudBackupException : Exception
{
    public int? StatusCode { get; }
    public CloudBackupException(string message, int? status = null, Exception? inner = null) : base(message, inner) { StatusCode = status; }
}

/// <summary>Talks to the licensing server's cloud backup endpoints. The install proves itself with its install id and the secret token the
/// server issued to it; nothing else identifies it.</summary>
public sealed class CloudBackupClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl, _product, _installId, _token;

    /// <summary>The HTTP client every call here should use. It never follows a redirect: the token travels in a header, and a redirect would send it on to wherever it points.</summary>
    public static HttpClient CreateHttpClient(TimeSpan timeout) => new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = timeout };

    public CloudBackupClient(HttpClient http, string baseUrl, string product, string installId, string token)
    { _http = http; _baseUrl = baseUrl.TrimEnd('/'); _product = product; _installId = installId; _token = token; }

    private HttpRequestMessage Req(HttpMethod m, string path, HttpContent? content = null)
    {
        var r = new HttpRequestMessage(m, _baseUrl + path) { Content = content };
        r.Headers.Add("X-Product", _product); r.Headers.Add("X-Install-Id", _installId); r.Headers.Add("X-Backup-Token", _token);
        return r;
    }

    private static async Task<CloudBackupException> Fail(HttpResponseMessage resp, string what, CancellationToken ct)
    {
        string? server = null;
        try { server = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct)).RootElement.TryGetProperty("error", out var e) ? e.GetString() : null; } catch { }
        var msg = resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "The licensing server did not accept this installation's backup credentials. Ask for the backup token to be reset, then restart the program.",
            HttpStatusCode.Forbidden => server ?? "Cloud backup is not enabled for this installation.",
            HttpStatusCode.RequestEntityTooLarge => server ?? "The backup is too large for the server.",
            HttpStatusCode.TooManyRequests => "Too many backup requests; try again in a little while.",
            _ => server ?? $"The licensing server answered {(int)resp.StatusCode}.",
        };
        return new CloudBackupException($"{what}: {msg}", (int)resp.StatusCode);
    }

    public async Task<(IReadOnlyList<CloudBackupInfo> Backups, int Keep)> ListAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Get, "/api/install/backups"), ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "Could not list the backups", ct);
            var r = await resp.Content.ReadFromJsonAsync<ListReply>(cancellationToken: ct) ?? new();
            return (r.Backups.Select(b => new CloudBackupInfo(b.Id, DateTime.SpecifyKind(b.CreatedAt, DateTimeKind.Utc), b.SizeBytes, b.Sha256 ?? "", b.Label, b.Machine, b.Mine ?? true)).ToList(), r.Keep);
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CloudBackupException("The licensing server did not answer in time.", null, e); }
    }

    public async Task<CloudBackupInfo> UploadAsync(string zipPath, string? label, CancellationToken ct = default)
    {
        try
        {
            string sha;
            await using (var h = File.OpenRead(zipPath)) sha = Convert.ToHexString(await SHA256.HashDataAsync(h, ct)).ToLowerInvariant();
            await using var fs = File.OpenRead(zipPath);
            var content = new StreamContent(fs); content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            using var req = Req(HttpMethod.Post, "/api/install/backups", content);
            req.Headers.Add("X-Backup-Sha256", sha);
            if (!string.IsNullOrWhiteSpace(label)) req.Headers.Add("X-Backup-Label", new string(label.Where(c => c >= 32 && c < 127).ToArray()));   // header text: plain ASCII
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "The backup was not stored", ct);
            var b = await resp.Content.ReadFromJsonAsync<Item>(cancellationToken: ct) ?? throw new CloudBackupException("The licensing server sent an unreadable answer.");
            if (!string.Equals(b.Sha256, sha, StringComparison.OrdinalIgnoreCase)) throw new CloudBackupException("The server stored a different file than the one sent. Try again.");
            return new CloudBackupInfo(b.Id, DateTime.SpecifyKind(b.CreatedAt, DateTimeKind.Utc), b.SizeBytes, b.Sha256 ?? sha, b.Label);
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CloudBackupException("The licensing server did not answer in time.", null, e); }
    }

    /// <summary>Download one backup to <paramref name="destZip"/>, refusing it unless its checksum matches what the server listed.</summary>
    public async Task DownloadAsync(CloudBackupInfo info, string destZip, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Get, $"/api/install/backups/{info.Id}"), HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "Could not download the backup", ct);
            using var hash = SHA256.Create();
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(destZip, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[81920]; int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0) { hash.TransformBlock(buf, 0, n, null, 0); await dst.WriteAsync(buf.AsMemory(0, n), ct); }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            }
            var got = Convert.ToHexString(hash.Hash!).ToLowerInvariant();
            if (info.Sha256.Length > 0 && !string.Equals(got, info.Sha256, StringComparison.OrdinalIgnoreCase))
            { try { File.Delete(destZip); } catch { } throw new CloudBackupException("The downloaded backup is damaged (checksum mismatch). Nothing was changed. Try again."); }
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CloudBackupException("The licensing server did not answer in time.", null, e); }
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/install/backups/{id}"), ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "Could not delete the backup", ct);
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
    }

    // ── rules-audit reports (same install proof as the backups; see the server's AUDIT-REPORTS.md) ──

    /// <summary>The server refuses a report over this size.</summary>
    public const int MaxAuditReportBytes = 2 * 1024 * 1024;

    /// <summary>Header text must be ASCII: percent-encode it, after cutting it to the length the server keeps.</summary>
    internal static string HeaderText(string? s, int max)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (t.Length > max) t = t[..max];
        return Uri.EscapeDataString(t);
    }

    /// <summary>Send one day's audit text. <paramref name="level"/> is ok, warn or error.</summary>
    public async Task<AuditReportInfo> UploadAuditReportAsync(string text, string station, DateOnly date, string level, string headline, CancellationToken ct = default)
    {
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(text);
        if (bytes.Length > MaxAuditReportBytes) throw new CloudBackupException($"The audit report is {bytes.Length / 1024} KB; the licensing server accepts at most {MaxAuditReportBytes / 1024} KB.");
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        try
        {
            var content = new ByteArrayContent(bytes); content.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
            using var req = Req(HttpMethod.Post, "/api/install/audit-reports", content);
            req.Headers.Add("X-Report-Date", date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            req.Headers.Add("X-Report-Level", level is "ok" or "warn" or "error" ? level : "warn");
            req.Headers.Add("X-Report-Station", HeaderText(station, 100));
            req.Headers.Add("X-Report-Headline", HeaderText(headline, 200));
            req.Headers.Add("X-Report-Sha256", sha);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "The audit report was not stored", ct);
            var r = await resp.Content.ReadFromJsonAsync<AuditItem>(cancellationToken: ct) ?? throw new CloudBackupException("The licensing server sent an unreadable answer.");
            if (!string.Equals(r.Sha256, sha, StringComparison.OrdinalIgnoreCase)) throw new CloudBackupException("The server stored a different report than the one sent. Try again.");
            return r.ToInfo();
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CloudBackupException("The licensing server did not answer in time.", null, e); }
    }

    public async Task<IReadOnlyList<AuditReportInfo>> ListAuditReportsAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Get, "/api/install/audit-reports"), ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "Could not list the audit reports", ct);
            var r = await resp.Content.ReadFromJsonAsync<AuditList>(cancellationToken: ct) ?? new();
            return r.Reports.Select(x => x.ToInfo()).ToList();
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CloudBackupException("The licensing server did not answer in time.", null, e); }
    }

    public async Task<string> GetAuditReportAsync(int id, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Get, $"/api/install/audit-reports/{id}"), ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "Could not read the audit report", ct);
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested) { throw new CloudBackupException("The licensing server did not answer in time.", null, e); }
    }

    public async Task DeleteAuditReportAsync(int id, CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.SendAsync(Req(HttpMethod.Delete, $"/api/install/audit-reports/{id}"), ct);
            if (!resp.IsSuccessStatusCode) throw await Fail(resp, "Could not delete the audit report", ct);
        }
        catch (HttpRequestException e) { throw new CloudBackupException("Could not reach the licensing server: " + e.Message, null, e); }
    }

    private sealed class AuditItem
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; }
        [JsonPropertyName("station")] public string? Station { get; set; }
        [JsonPropertyName("date")] public string? Date { get; set; }
        [JsonPropertyName("level")] public string? Level { get; set; }
        [JsonPropertyName("headline")] public string? Headline { get; set; }
        [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        public AuditReportInfo ToInfo() => new(Id, DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc), Station ?? "", Date ?? "", Level ?? "", Headline ?? "", SizeBytes, Sha256 ?? "");
    }
    private sealed class AuditList { [JsonPropertyName("reports")] public List<AuditItem> Reports { get; set; } = new(); }

    private sealed class Item
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; set; }
        [JsonPropertyName("sizeBytes")] public long SizeBytes { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("machine")] public string? Machine { get; set; }
        [JsonPropertyName("mine")] public bool? Mine { get; set; }
    }
    private sealed class ListReply
    {
        [JsonPropertyName("keep")] public int Keep { get; set; }
        [JsonPropertyName("backups")] public List<Item> Backups { get; set; } = new();
    }
}

/// <summary>The backup file itself: a zip holding a consistent copy of the database and a small manifest.</summary>
public static class BackupPackage
{
    public const string DatabaseEntry = "musicdirector.db";
    public const string ManifestEntry = "backup.json";

    /// <summary>Copy the live database with SQLite's own VACUUM INTO (a consistent snapshot even while the program writes to it) and zip it.</summary>
    public static string CreateZip(string dbPath, string workDir, string appVersion, IEnumerable<string> stationNames)
    {
        Directory.CreateDirectory(workDir);
        var copy = Path.Combine(workDir, "snapshot-" + Guid.NewGuid().ToString("N") + ".db");
        var zip = Path.Combine(workDir, $"musicdirector-backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}.zip");
        try
        {
            using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "VACUUM INTO $p";
                cmd.Parameters.AddWithValue("$p", copy);
                cmd.ExecuteNonQuery();
            }
            using (var za = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                za.CreateEntryFromFile(copy, DatabaseEntry, CompressionLevel.Optimal);
                var manifest = za.CreateEntry(ManifestEntry);
                using var w = new StreamWriter(manifest.Open());
                w.Write(JsonSerializer.Serialize(new { app = "Music Director", version = appVersion, createdUtc = DateTime.UtcNow, stations = stationNames.ToArray() }));
            }
            return zip;
        }
        catch { try { File.Delete(zip); } catch { } throw; }   // never leave a half-written copy of the database behind
        finally { try { File.Delete(copy); } catch { } }
    }

    /// <summary>The program version that made a backup (from its manifest), or null when the zip has none.</summary>
    public static string? ReadManifestVersion(string zipPath)
    {
        try
        {
            using var za = ZipFile.OpenRead(zipPath);
            var e = za.GetEntry(ManifestEntry); if (e is null) return null;
            using var r = new StreamReader(e.Open());
            return JsonDocument.Parse(r.ReadToEnd()).RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>True when the backup was made by a newer version of the program than <paramref name="appVersion"/>.</summary>
    public static bool IsNewerThan(string? backupVersion, string appVersion) =>
        Version.TryParse(backupVersion, out var b) && Version.TryParse(appVersion, out var a) && b > a;

    /// <summary>Unpack the database from a backup zip and make sure it really is a Music Director database before anything is replaced.</summary>
    public static string ExtractDatabase(string zipPath, string destDbPath)
    {
        using (var za = ZipFile.OpenRead(zipPath))
        {
            var e = za.GetEntry(DatabaseEntry) ?? throw new CloudBackupException("That backup does not contain a Music Director database.");
            if (e.Length < 4096) throw new CloudBackupException("That backup's database is empty or damaged.");
            if (e.Length > 4L * 1024 * 1024 * 1024) throw new CloudBackupException("That backup's database is implausibly large (over 4 GB); it was not unpacked.");
            e.ExtractToFile(destDbPath, overwrite: true);
        }
        Validate(destDbPath);
        return destDbPath;
    }

    /// <summary>Opens the file read-only, runs SQLite's quick integrity check and looks for the tables every Music Director database has.</summary>
    public static void Validate(string dbPath)
    {
        try
        {
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            c.Open();
            using (var q = c.CreateCommand()) { q.CommandText = "PRAGMA quick_check"; var r = q.ExecuteScalar()?.ToString(); if (r != "ok") throw new CloudBackupException("The backup's database failed its integrity check: " + r); }
            foreach (var table in new[] { "songs", "artists", "categories", "stations" })
            {
                using var q = c.CreateCommand(); q.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$n"; q.Parameters.AddWithValue("$n", table);
                if (q.ExecuteScalar() is null) throw new CloudBackupException($"The backup's database has no \"{table}\" table; it is not a Music Director database.");
            }
        }
        catch (SqliteException e) { throw new CloudBackupException("The backup's database could not be read: " + e.Message, null, e); }
        finally { foreach (var side in new[] { dbPath + "-wal", dbPath + "-shm" }) { try { File.Delete(side); } catch { } } }
    }
}

/// <summary>A restore is staged next to the database and swapped in the next time the program starts, before the database is opened, so the
/// running program never has its file pulled from under it. The staged file is named for the database it is for and carries a marker with that
/// path and the time; a staged restore for another file, or older than <see cref="MaxAge"/>, is discarded rather than applied. The database being
/// replaced is kept beside it, together with its write-ahead log.</summary>
public static class PendingRestore
{
    public const string KeepPrefix = ".before-restore-";
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);

    public static string StagedPath(string dbPath) => Path.GetFullPath(dbPath) + ".restore-pending";
    private static string MarkerPath(string dbPath) => StagedPath(dbPath) + ".json";

    /// <summary>Put a validated database where the next start will find it.</summary>
    public static void Stage(string dbPath, string validatedDb)
    {
        var staged = StagedPath(dbPath);
        var tmp = staged + ".tmp";
        File.Copy(validatedDb, tmp, overwrite: true);
        File.Move(tmp, staged, overwrite: true);
        File.WriteAllText(MarkerPath(dbPath), JsonSerializer.Serialize(new { target = Path.GetFullPath(dbPath), stagedUtc = DateTime.UtcNow }));
    }

    /// <summary>Forget a staged restore (the restart it was for did not happen).</summary>
    public static void Unstage(string dbPath) { foreach (var f in new[] { StagedPath(dbPath), MarkerPath(dbPath), StagedPath(dbPath) + ".tmp" }) { try { File.Delete(f); } catch { } } }

    /// <summary>Call before the database is opened. Returns a message to show, or null when nothing was staged.</summary>
    public static string? TryApply(string dbPath)
    {
        var staged = StagedPath(dbPath);
        if (!File.Exists(staged)) return null;
        var full = Path.GetFullPath(dbPath);
        // is it still wanted? (made for this very file, a short while ago)
        try
        {
            var m = JsonDocument.Parse(File.ReadAllText(MarkerPath(dbPath))).RootElement;
            var target = m.GetProperty("target").GetString(); var at = m.GetProperty("stagedUtc").GetDateTime().ToUniversalTime();
            if (!string.Equals(target, full, StringComparison.OrdinalIgnoreCase)) { Unstage(dbPath); return "A staged restore for a different database file was discarded."; }
            if (DateTime.UtcNow - at > MaxAge) { Unstage(dbPath); return "A restore that was prepared earlier was not applied because it was more than two hours old; the current database was kept. Restore it again if you still want it."; }
        }
        catch { Unstage(dbPath); return "A staged restore without a valid note was discarded; the current database was kept."; }

        var kept = full + KeepPrefix + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var moved = new List<(string From, string To)>();
        void Move(string from, string to, bool overwrite) { File.Move(from, to, overwrite); moved.Add((from, to)); }
        void Undo() { for (int i = moved.Count - 1; i >= 0; i--) { try { if (File.Exists(moved[i].To)) File.Move(moved[i].To, moved[i].From, overwrite: true); } catch { } } }
        try
        {
            BackupPackage.Validate(staged);
            // the previous copy of the program may still be closing: give the database file a few seconds before giving up
            for (int attempt = 0; ; attempt++)
            {
                try { if (File.Exists(full)) Move(full, kept, overwrite: false); break; }
                catch (IOException) when (attempt < 12) { System.Threading.Thread.Sleep(500); }
            }
            // the old write-ahead log goes with the old database (it may hold work that was never checkpointed); if it cannot move, nothing does
            foreach (var side in new[] { "-wal", "-shm" }) if (File.Exists(full + side)) Move(full + side, kept + side, overwrite: true);
            Move(staged, full, overwrite: true);
            try { File.Delete(MarkerPath(dbPath)); } catch { }
            return File.Exists(kept)
                ? $"The restored backup is now in use. The database it replaced was kept as {Path.GetFileName(kept)} in the same folder."
                : "The restored backup is now in use.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // still busy after the wait: undo everything and drop the restore, so it cannot be applied by surprise later over work done in between
            Undo(); Unstage(dbPath);
            return "The restore could not be applied because the database file was still in use, so nothing was changed and the restore was dropped. Restore the backup again (" + e.Message + ").";
        }
        catch (Exception e)
        {
            // the staged file itself is no good: discard it and never leave the program without a database
            if (!File.Exists(full) && File.Exists(kept)) { try { File.Move(kept, full); } catch { } }
            Unstage(dbPath);
            return "A staged restore was discarded and the current database was kept: " + e.Message;
        }
    }
}
