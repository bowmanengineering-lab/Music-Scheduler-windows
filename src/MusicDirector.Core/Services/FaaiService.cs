using System.Net;
using System.Text.Json;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Services;

public sealed record FaaiBreaknote(string Id, string Name, int EstimatedSeconds);
public sealed record FaaiSyncResult(int Added, int Updated, int Deactivated, int Total, int Conflicts = 0);
public sealed record FaaiConfig(string Url, bool HasKey, string StationIdentifier = "");

/// <summary>
/// FAAI (Futuri AudioAI) breaknotes. A station's breaknotes are pulled from its FAAI account and kept as events of type "faai"
/// (id FA + the breaknote id, title = the breaknote's name, length = its estimated length), so a clock's FAAI position picks one the
/// same way a liner or promo picks its event. A breaknote that is no longer in FAAI is only switched off here, never deleted.
/// The address and the station's API key are kept per station; the key is stored encrypted and is sent only as the X-Api-Key header to that address.
/// </summary>
public sealed class FaaiService
{
    private readonly Db _db;
    private readonly SettingsService _settings;
    private readonly HttpMessageHandler? _handler;
    private readonly SemaphoreSlim _one = new(1, 1);   // one pull at a time (Events page and clock picker)

    public FaaiService(Db db, SettingsService settings, HttpMessageHandler? handler = null) { _db = db; _settings = settings; _handler = handler; }

    public FaaiConfig GetConfig(string stationId)
    {
        using var c = _db.Open();
        var s = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = stationId });
        return new(s?.FaaiUrl ?? "", !string.IsNullOrEmpty(s?.FaaiKeyEncrypted), s?.FaaiStationIdentifier ?? "");
    }

    /// <summary>Save the address and, when <paramref name="newKey"/> is not empty, the key (empty keeps the stored one).</summary>
    public void SetConfig(string stationId, string url, string? newKey, string? identifier = null)
    {
        url = (url ?? "").Trim();
        if (url.Length > 0) EndpointFor(url);   // validates
        identifier = CheckIdentifier(identifier);
        using var c = _db.Open();
        Db.Execute(c, "UPDATE stations SET faai_url = @u, faai_station_identifier = @i WHERE id = @id", new { u = url, i = identifier, id = stationId });
        if (!string.IsNullOrWhiteSpace(newKey)) Db.Execute(c, "UPDATE stations SET faai_key_encrypted = @k WHERE id = @id", new { k = _settings.Secrets.Encrypt(newKey.Trim()), id = stationId });
    }

    /// <summary>The identifier is sent in the address, so it is limited to the characters an identifier has.</summary>
    public static string CheckIdentifier(string? id)
    {
        id = (id ?? "").Trim();
        if (id.Length > 80 || !id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or ':')) throw new DomainException("The FAAI station identifier may only contain letters, digits and - _ . :");
        return id;
    }

    public void ClearKey(string stationId) { using var c = _db.Open(); Db.Execute(c, "UPDATE stations SET faai_key_encrypted = '' WHERE id = @id", new { id = stationId }); }

    /// <summary>The breaknotes endpoint for what the user typed: a host address gets /api/v1/breaknotes, a full endpoint is used as it is.</summary>
    public static Uri EndpointFor(string url, string? identifier = null)
    {
        url = (url ?? "").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttps && !(u.Scheme == Uri.UriSchemeHttp && u.IsLoopback)))
            throw new DomainException("The FAAI address must be a full https:// address.");
        if (!string.IsNullOrEmpty(u.UserInfo)) throw new DomainException("Leave user names and passwords out of the FAAI address; the API key is entered separately.");
        var path = u.AbsolutePath.TrimEnd('/');
        // a host gets the whole path; an address that already ends at the API version (https://host/api/v1) gets the last part; a full endpoint is kept
        if (path.EndsWith("/breaknotes", StringComparison.OrdinalIgnoreCase)) { }
        else if (System.Text.RegularExpressions.Regex.IsMatch(path, "/api/v[0-9]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) path += "/breaknotes";
        else if (path.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) path += "/v1/breaknotes";
        else if (!path.Contains("/api/", StringComparison.OrdinalIgnoreCase)) path += "/api/v1/breaknotes";
        else path += "/breaknotes";
        var ident = (identifier ?? "").Trim();
        return new UriBuilder(u) { Path = path, Query = ident.Length == 0 ? "" : "station_identifier=" + Uri.EscapeDataString(ident) }.Uri;
    }

    public async Task<List<FaaiBreaknote>> ListBreaknotesAsync(string stationId, CancellationToken ct = default, string? urlOverride = null, string? keyOverride = null, string? identifierOverride = null)
    {
        string url, key, ident;
        using (var c = _db.Open())
        {
            var s = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = stationId }) ?? throw new NotFoundException("Station not found");
            ident = s.FaaiStationIdentifier ?? ""; url = s.FaaiUrl ?? ""; key = _settings.Secrets.Decrypt(s.FaaiKeyEncrypted ?? "") ?? "";
        }
        if (!string.IsNullOrWhiteSpace(urlOverride)) url = urlOverride.Trim();
        if (!string.IsNullOrWhiteSpace(keyOverride)) key = keyOverride.Trim();
        if (identifierOverride is not null) ident = CheckIdentifier(identifierOverride);
        if (url.Length == 0 || key.Length == 0) throw new DomainException("FAAI is not set up for this station: enter its address and API key first.");
        // no redirects: the key must only ever go to the address the user typed
        using var http = _handler is null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) : new HttpClient(_handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        http.MaxResponseContentBufferSize = 4 * 1024 * 1024;
        using var req = new HttpRequestMessage(HttpMethod.Get, EndpointFor(url, ident));
        req.Headers.TryAddWithoutValidation("X-Api-Key", key);
        req.Headers.Accept.ParseAdd("application/json");
        HttpResponseMessage resp;
        try { resp = await http.SendAsync(req, ct); }
        catch (HttpRequestException e) { throw new DomainException("Could not reach FAAI: " + e.Message); }
        catch (IOException e) { throw new DomainException("Could not read FAAI's answer: " + e.Message); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new DomainException("FAAI did not answer in time."); }
        using (resp)
        {
            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new DomainException("FAAI did not accept the API key for this station.");
            if ((int)resp.StatusCode is >= 300 and < 400) throw new DomainException("FAAI redirected the request; enter the address it redirects to.");
            if (!resp.IsSuccessStatusCode)
            {
                var asked = EndpointFor(url, ident); var shown = asked.GetLeftPart(UriPartial.Path);
                throw new DomainException($"FAAI answered {(int)resp.StatusCode} {resp.ReasonPhrase} for {shown}" + (resp.StatusCode == HttpStatusCode.NotFound ? ". Check the address: it should be the FAAI host, for example https://radiogpt.futurimedia.com" : "."));
            }
            string text;
            try { text = await resp.Content.ReadAsStringAsync(ct); }
            catch (Exception e) when (e is HttpRequestException or IOException) { throw new DomainException("Could not read FAAI's answer: " + e.Message); }
            return Parse(text);
        }
    }

    public static List<FaaiBreaknote> Parse(string json)
    {
        JsonElement root;
        try { root = JsonDocument.Parse(json).RootElement; }
        catch (JsonException) { throw new DomainException("FAAI sent something that is not a list of breaknotes."); }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("records", out var rec)) root = rec;   // the v2 shape
        if (root.ValueKind != JsonValueKind.Array) throw new DomainException("FAAI sent something that is not a list of breaknotes.");
        var list = new List<FaaiBreaknote>(); var ids = new HashSet<string>();
        foreach (var o in root.EnumerateArray())
        {
            if (list.Count >= 2000) break;
            if (o.ValueKind != JsonValueKind.Object) continue;
            var id = o.TryGetProperty("id", out var i) ? (i.ValueKind == JsonValueKind.String ? i.GetString() : i.ToString()) : null;
            id = (id ?? "").Trim();
            if (id.Length == 0 || id.Length > 40 || !id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_') || !ids.Add(id)) continue;
            var name = o.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? Tidy(n.GetString()!) : "";
            double secs = 0;
            foreach (var prop in new[] { "estimated_duration_seconds", "estimatedDurationSeconds" })
                if (o.TryGetProperty(prop, out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var v)) { secs = v; break; }
            list.Add(new FaaiBreaknote(id, name.Length == 0 ? "Breaknote " + id : name, (int)Math.Clamp(Math.Round(secs), 0, 36000)));
        }
        return list;
    }

    private static string Tidy(string name)
    {
        var t = new string(name.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray()).Trim();
        return t.Length > 200 ? t[..200] : t;
    }

    private static string Marker(string stationId) => $"station {stationId}";

    /// <summary>Pull the station's breaknotes and bring the events up to date. An address or key given here is tried without being saved;
    /// the caller saves it once the pull has worked.</summary>
    public async Task<FaaiSyncResult> SyncAsync(Tenant t, CancellationToken ct = default, string? urlOverride = null, string? keyOverride = null, string? identifierOverride = null)
    {
        var stationId = t.StationId ?? throw new DomainException("No station is selected.");
        await _one.WaitAsync(ct);
        try
        {
            var notes = await ListBreaknotesAsync(stationId, ct, urlOverride, keyOverride, identifierOverride);
            int added = 0, updated = 0, off = 0, conflicts = 0;
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            // every event of the group with one of these ids, of any type: a manually made event with the same id must not be taken over or make the pull fail
            var ids = notes.Select(b => "FA" + b.Id).ToList();
            var byId = ids.Count == 0 ? new Dictionary<string, Event>() : Db.QueryIn<Event>(c, "SELECT * FROM events WHERE group_id = @g AND event_id IN ({IN})", ids, new { g = t.GroupId }, tx).ToDictionary(e => e.EventId, StringComparer.OrdinalIgnoreCase);
            var mine = Db.Query<Event>(c, "SELECT * FROM events WHERE group_id = @g AND event_type = 'faai'", new { g = t.GroupId }, tx);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in notes)
            {
                var eid = "FA" + b.Id;
                var ms = b.EstimatedSeconds * 1000;
                var note = $"FAAI breaknote {b.Id}, {Marker(stationId)}";
                if (byId.TryGetValue(eid, out var ev))
                {
                    // not ours (another type, or pulled for another station of the group): leave it alone and say so
                    if (ev.EventType != "faai" || !(ev.Notes ?? "").Contains(Marker(stationId))) { conflicts++; continue; }
                    seen.Add(eid);
                    if (ev.Title != b.Name || ev.DurationMs != ms || !ev.IsActive)
                    { ev.Title = b.Name; ev.DurationMs = ms; ev.IsActive = true; Db.Update(c, ev, tx); updated++; }
                }
                else { seen.Add(eid); Db.Insert(c, new Event { GroupId = t.GroupId, EventId = eid, EventType = "faai", Title = b.Name, DurationMs = ms, Notes = note, IsActive = true }, tx); added++; }
            }
            foreach (var ev in mine)
                if (!seen.Contains(ev.EventId) && ev.IsActive && (ev.Notes ?? "").Contains(Marker(stationId))) { ev.IsActive = false; Db.Update(c, ev, tx); off++; }
            tx.Commit();
            return new(added, updated, off, notes.Count, conflicts);
        }
        finally { _one.Release(); }
    }
}
