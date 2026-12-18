using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MusicDirector.App;

public enum LicenseStatus { Unknown, Pending, Authorized, Revoked, Unreachable }

public sealed record LicenseCheck(LicenseStatus Status, string Message, bool IsNew = false);

/// <summary>Registers this installation with the licensing server and asks whether it has been
/// authorized. No key: the install id is a GUID made on first run and kept in prefs; the server
/// lists the install as pending until someone authorizes it by hand. MD_LICENSE_URL overrides the
/// server (local testing).</summary>
public sealed class LicenseClient
{
    public const string Product = "musicdirector";
    public static string BaseUrl => Environment.GetEnvironmentVariable("MD_LICENSE_URL")?.TrimEnd('/') is { Length: > 0 } u ? u : "https://api.streamindemon.com";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>Same derivation as the StreaminDemon engine: the machine and the Windows user.</summary>
    public static string MachineId()
    {
        var raw = Environment.MachineName + "|" + Environment.UserName;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public static string AppVersion()
    {
        var v = typeof(LicenseClient).Assembly.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    public static async Task<LicenseCheck> CheckInAsync(string installId, string? stations, CancellationToken ct = default)
    {
        try
        {
            var body = new
            {
                product = Product,
                installId,
                machineId = MachineId(),
                machineName = Environment.MachineName,
                userName = Environment.UserName,
                version = AppVersion(),
                stations,
            };
            using var resp = await Http.PostAsJsonAsync(BaseUrl + "/api/install/checkin", body, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                return new(LicenseStatus.Unreachable, $"The licensing server answered {(int)resp.StatusCode}.");
            var r = JsonSerializer.Deserialize<Reply>(text, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var status = r?.Status?.ToLowerInvariant() switch
            {
                "authorized" => LicenseStatus.Authorized,
                "pending" => LicenseStatus.Pending,
                "revoked" => LicenseStatus.Revoked,
                _ => LicenseStatus.Unreachable,
            };
            return new(status, r?.Message ?? (status == LicenseStatus.Unreachable ? "Unexpected reply from the licensing server." : ""), r?.IsNew ?? false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            return new(LicenseStatus.Unreachable, "Could not reach the licensing server: " + e.Message);
        }
    }

    private sealed class Reply
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("isNew")] public bool IsNew { get; set; }
    }
}
