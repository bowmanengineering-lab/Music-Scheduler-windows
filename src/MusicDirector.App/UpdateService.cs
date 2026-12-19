using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MusicDirector.App;

public sealed record UpdateInfo(Version Version, string Url, long Size, string? Sha256, string? Notes)
{
    public string VersionText => Version.ToString(3);
    public string SizeText => Size > 0 ? $"{Size / 1048576.0:0.0} MB" : "";
}

/// <summary>Checks the published version manifest next to the installer on streamindemon.com
/// (MusicDirector-latest.json: version, url, size, sha256; written by scripts/publish-installer.ps1),
/// downloads a newer installer to the temp folder, verifies it and starts it. MD_UPDATE_URL
/// overrides the manifest address (local testing).</summary>
public static class UpdateService
{
    public const string DefaultManifestUrl = "https://www.streamindemon.com/wp-content/installers/MusicDirector-latest.json";
    public static string ManifestUrl => Environment.GetEnvironmentVariable("MD_UPDATE_URL") is { Length: > 0 } u ? u : DefaultManifestUrl;

    public static Version Current
    {
        get { var v = typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0); return new Version(v.Major, v.Minor, Math.Max(0, v.Build)); }
    }

    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var h = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };   // per-call timeouts below
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"MusicDirector/{Current.ToString(3)}");
        return h;
    }

    /// <summary>(the newer version if there is one, a sentence for the Settings page).</summary>
    public static async Task<(UpdateInfo? Update, string Message)> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, ManifestUrl + (ManifestUrl.Contains('?') ? "&" : "?") + "t=" + DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var resp = await Http.SendAsync(req, cts.Token);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                return (null, $"No update information is published yet. You have version {Current.ToString(3)}.");
            if (!resp.IsSuccessStatusCode)
                return (null, $"The update server answered {(int)resp.StatusCode}. You have version {Current.ToString(3)}.");
            var m = JsonSerializer.Deserialize<Manifest>(await resp.Content.ReadAsStringAsync(cts.Token), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (m?.Version is null || !Version.TryParse(m.Version, out var latest) || string.IsNullOrWhiteSpace(m.Url))
                return (null, "The update information could not be read.");
            if (!UrlAllowed(m.Url))
                return (null, "The update information points at an address that is not allowed.");
            latest = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
            if (latest <= Current)
                return (null, $"You have the latest version ({Current.ToString(3)}).");
            return (new UpdateInfo(latest, m.Url, m.Size, m.Sha256, m.Notes), $"Version {latest.ToString(3)} is available; you have {Current.ToString(3)}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            return (null, "Could not check for updates: " + e.Message);
        }
    }

    /// <summary>The installer must be https on the manifest's own host, or (local tests over http)
    /// in the manifest's own folder.</summary>
    private static bool UrlAllowed(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || !Uri.TryCreate(ManifestUrl, UriKind.Absolute, out var m)) return false;
        if (u.Scheme == Uri.UriSchemeHttps && string.Equals(u.Host, m.Host, StringComparison.OrdinalIgnoreCase)) return true;
        var folder = ManifestUrl[..(ManifestUrl.LastIndexOf('/') + 1)];
        return url.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Download the installer to %TEMP%\MusicDirector-Update, check its size and SHA-256
    /// against the manifest, and return its path. Throws with a plain message on any mismatch.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo u, IProgress<double>? progress, CancellationToken ct = default)
    {
        var dir = Path.Combine(Path.GetTempPath(), "MusicDirector-Update");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"MusicDirector-Setup-{u.VersionText}.exe");
        // older downloads are of no further use
        foreach (var old in Directory.EnumerateFiles(dir, "MusicDirector-Setup-*.exe*"))
            if (!string.Equals(old, path, StringComparison.OrdinalIgnoreCase)) { try { File.Delete(old); } catch { } }
        if (File.Exists(path) && await Verified(path, u, ct)) { progress?.Report(100); return path; }
        var tmp = path + ".part";
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var idleLimit = TimeSpan.FromSeconds(60);
        idle.CancelAfter(idleLimit);
        try
        {
            using var resp = await Http.GetAsync(u.Url, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? u.Size;
            await using (var src = await resp.Content.ReadAsStreamAsync(idle.Token))
            await using (var dst = File.Create(tmp))
            {
                var buf = new byte[1 << 16]; long done = 0; int n;
                while ((n = await src.ReadAsync(buf, idle.Token)) > 0)
                {
                    idle.CancelAfter(idleLimit);   // still receiving: restart the stall timer
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n;
                    if (total > 0) progress?.Report(Math.Min(100, done * 100.0 / total));
                }
            }
            var size = new FileInfo(tmp).Length;
            if (u.Size > 0 && size != u.Size) throw new InvalidOperationException($"The download is {size:N0} bytes but {u.Size:N0} were expected. Try again.");
            if (!string.IsNullOrWhiteSpace(u.Sha256))
            {
                await using var f = File.OpenRead(tmp);
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
                if (!string.Equals(hash, u.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The downloaded file does not match its published checksum. It was not installed. Try again later.");
            }
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { File.Delete(tmp); } catch { }
            throw new InvalidOperationException("The download stalled for a minute and was stopped. Check the connection and try again.");
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    private static async Task<bool> Verified(string path, UpdateInfo u, CancellationToken ct)
    {
        try
        {
            if (u.Size > 0 && new FileInfo(path).Length != u.Size) return false;
            if (string.IsNullOrWhiteSpace(u.Sha256)) return false;
            await using var f = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).ToLowerInvariant();
            return string.Equals(hash, u.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Start the installer (its own wizard; it closes this program itself). The caller exits.</summary>
    public static void LaunchInstaller(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private sealed class Manifest
    {
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        [JsonPropertyName("notes")] public string? Notes { get; set; }
    }
}
