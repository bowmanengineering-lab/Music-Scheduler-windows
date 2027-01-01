using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MusicDirector.Core.Services;

namespace MusicDirector.App;

public enum LicenseStatus { Unknown, Pending, Authorized, Revoked, Unreachable }

public sealed record LicenseCheck(LicenseStatus Status, string Message, bool IsNew = false, bool CloudBackup = false, string? BackupState = null, long? BackupMaxBytes = null,
    IReadOnlyList<StationLicensing.StationDecision>? StationDecisions = null);   // the server's answer per station (authorized / pending / revoked); null from an older server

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

    public static string HashSecret(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    public static async Task<LicenseCheck> CheckInAsync(string installId, string? stations, CancellationToken ct = default, string? backupSecret = null, IReadOnlyList<string>? stationNames = null, IReadOnlyList<(string Id, string Name, DateTime? CreatedAt)>? stationList = null)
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
                stations,                                                                                 // the old comma-joined list, for a server that predates per-station licensing
                stationNames,                                                                             // the same names as an array: a name may hold a comma
                stationList = stationList?.Select(x => new { id = x.Id, name = StationLicensing.ClipName(x.Name), createdAt = x.CreatedAt is { } t ? DateTime.SpecifyKind(t, t.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : t.Kind).ToUniversalTime().ToString("o") : null }).ToList(),   // with each station's own id: a rename is then not a new station
                backupSecretHash = string.IsNullOrEmpty(backupSecret) ? null : HashSecret(backupSecret),   // only the hash of the secret ever leaves this computer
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
            return new(status, r?.Message ?? (status == LicenseStatus.Unreachable ? "Unexpected reply from the licensing server." : ""), r?.IsNew ?? false,
                status == LicenseStatus.Authorized && r?.Features?.CloudBackup == true, status == LicenseStatus.Authorized ? r?.BackupState : null, status == LicenseStatus.Authorized ? r?.BackupMaxBytes : null,
                status == LicenseStatus.Authorized ? StationLicensing.ParseReplyStations(text) : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e)
        {
            return new(LicenseStatus.Unreachable, "Could not reach the licensing server: " + e.Message);
        }
    }

    /// <summary>Redeems an activation code for one station (POST /api/install/redeem); same server, product, timeout and machine id as the check-in. Never throws except on cancellation.</summary>
    public static Task<RedeemResult> RedeemAsync(string installId, string machineId, string stationId, string? code, CancellationToken ct = default)
        => LicenseRedeem.RedeemAsync(Http, BaseUrl, Product, installId, machineId, stationId, code, ct);

    /// <summary>The licensing server's page that sells a license for this station (it carries the station, so the payment unlocks it by itself).</summary>
    public static string BuyUrl(string installId, string stationId) => $"{BaseUrl}/buy?i={Uri.EscapeDataString(installId)}&s={Uri.EscapeDataString(stationId)}";

    public static Task<(bool Ok, string Message)> SendCodeAsync(string installId, string machineId, string? email, IReadOnlyList<string>? stationIds = null, CancellationToken ct = default)
        => LicenseRedeem.SendCodeAsync(Http, BaseUrl, Product, installId, machineId, email, stationIds, ct);

    private sealed class Reply
    {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("isNew")] public bool IsNew { get; set; }
        [JsonPropertyName("features")] public FeatureSet? Features { get; set; }
        [JsonPropertyName("backupState")] public string? BackupState { get; set; }
        [JsonPropertyName("backupMaxBytes")] public long? BackupMaxBytes { get; set; }
    }

    private sealed class FeatureSet
    {
        [JsonPropertyName("cloudBackup")] public bool CloudBackup { get; set; }
    }
}
