using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace MusicDirector.Core.Services;

/// <summary>The licensing server's answer to an activation code: Ok with the station decisions (and the seat counts of the subscription, when it sends them),
/// or not Ok with a message to show as it is.</summary>
public sealed record RedeemResult(bool Ok, string Message, IReadOnlyList<StationLicensing.StationDecision>? Decisions = null, int? Seats = null, int? SeatsUsed = null);

/// <summary>Redeeming an activation code (POST /api/install/redeem). 200 {status:"ok", stations:[{id,name,status,source}], seats, seatsUsed}; any failure is
/// 400 {status:"error", error:"..."}. The HttpClient and base URL come from the caller so the check-in and this share them (and a test can fake the server).</summary>
public static class LicenseRedeem
{
    public const string Path = "/api/install/redeem";

    public static async Task<RedeemResult> RedeemAsync(HttpClient http, string baseUrl, string product, string installId, string machineId, string stationId, string? code, CancellationToken ct = default)
    {
        code = (code ?? "").Trim();
        if (code.Length == 0) return new(false, "Enter the activation code from your email.");
        try
        {
            var body = new { product, installId, machineId, stationId, code };
            using var resp = await http.PostAsJsonAsync(baseUrl.TrimEnd('/') + Path, body, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            return ParseReply((int)resp.StatusCode, text);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(false, "Could not reach the licensing server: the request timed out. Check your internet connection and try again."); }
        catch (Exception e) { return new(false, "Could not reach the licensing server: " + e.Message + " Check your internet connection and try again."); }
    }

    public const string SendCodePath = "/api/install/send-code";

    /// <summary>"Send me my code again": asks the server to email a fresh activation code to the address the subscription was bought with. The same reply whatever the address,
    /// so the message only says what happens when it is a known one. Never throws except on cancellation.</summary>
    public static async Task<(bool Ok, string Message)> SendCodeAsync(HttpClient http, string baseUrl, string product, string installId, string machineId, string? email, CancellationToken ct = default)
    {
        email = (email ?? "").Trim();
        if (email.Length == 0 || !email.Contains('@')) return (false, "Enter the email address you bought with.");
        try
        {
            using var resp = await http.PostAsJsonAsync(baseUrl.TrimEnd('/') + SendCodePath, new { product, installId, machineId, email }, ct);
            if (resp.IsSuccessStatusCode) return (true, "If that address has a Music Director subscription, a new activation code is on its way. The old code no longer works.");
            return (false, $"The licensing server answered {(int)resp.StatusCode}. Try again in a few minutes.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { return (false, "Could not reach the licensing server: " + e.Message); }
    }

    /// <summary>Reads a redeem reply. An error message from the server is returned as it is; a reply that is neither is reported by its HTTP status.</summary>
    public static RedeemResult ParseReply(int httpStatus, string? text)
    {
        string? status = null, error = null; int? seats = null, used = null;
        try
        {
            using var doc = JsonDocument.Parse(text ?? "");
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Name.Equals("status", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String) status = p.Value.GetString();
                    else if (p.Name.Equals("error", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String) error = p.Value.GetString();
                    else if (p.Name.Equals("seats", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var n)) seats = n;
                    else if (p.Name.Equals("seatsUsed", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var u)) used = u;
                }
        }
        catch (JsonException) { }
        if (httpStatus is >= 200 and < 300 && string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
            return new(true, "", StationLicensing.ParseReplyStations(text ?? "") ?? new List<StationLicensing.StationDecision>(), seats, used);
        if (!string.IsNullOrWhiteSpace(error)) return new(false, error.Trim());
        return new(false, $"The licensing server answered {httpStatus} without a usable reply.");
    }
}
