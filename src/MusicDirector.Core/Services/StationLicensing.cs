using System.Text.Json;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Services;

/// <summary>Per-station licensing as the licensing server sees it. At check-in the program sends its station names and the server answers each with
/// "authorized", "pending" or "revoked"; those answers are kept on the stations (license_state: "licensed", "pending", "revoked") so they hold
/// while the server cannot be reached. See <see cref="StationService.IsStationLicensed(Microsoft.Data.Sqlite.SqliteConnection, string)"/>.</summary>
public static class StationLicensing
{
    public const string Licensed = "licensed";
    public const string Pending = "pending";
    public const string Revoked = "revoked";

    /// <summary>The server's answer for one station: the id the program sent (null from a server that does not echo it), the name, the status (authorized / pending / revoked) and where the license comes from (subscription / included / admin; null from an older server).</summary>
    public sealed record StationDecision(string? Id, string Name, string Status, string? Source = null);

    public const int MaxNameLength = 80;

    /// <summary>A station name as it is sent and compared: trimmed, at most 80 characters, never cutting a surrogate pair. The server clips the same way.</summary>
    public static string ClipName(string? s)
    {
        s = (s ?? "").Trim();
        if (s.Length <= MaxNameLength) return s;
        var cut = MaxNameLength;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut].Trim();
    }

    /// <summary>Every station as (id, clipped name, creation time in UTC or null): the id is the station's own and never changes, so the server tells a rename from a
    /// new station; the creation time lets it authorize the oldest station of an install by default.</summary>
    public static List<(string Id, string Name, DateTime? CreatedAt)> StationList(Db db)
    {
        using var c = db.Open();
        return Db.Query<Station>(c, "SELECT * FROM stations ORDER BY name").Select(s => (s.Id, ClipName(s.Name), s.CreatedAt)).Where(x => x.Item2.Length > 0).ToList();
    }

    /// <summary>The names of every station, as the check-in reports them.</summary>
    public static List<string> StationNames(Db db) => StationList(db).Select(x => x.Name).ToList();

    /// <summary>The <c>stations</c> array of a check-in reply, or null when the reply has none (an older server) or it is not an array.
    /// Entries without a name or a status are skipped; <c>id</c> is optional.</summary>
    public static List<StationDecision>? ParseReplyStations(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            JsonElement arr = default;
            foreach (var p in doc.RootElement.EnumerateObject())
                if (string.Equals(p.Name, "stations", StringComparison.OrdinalIgnoreCase)) arr = p.Value;
            if (arr.ValueKind != JsonValueKind.Array) return null;
            var list = new List<StationDecision>();
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                string? id = null, name = null, status = null, source = null;
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.String) continue;
                    if (string.Equals(p.Name, "id", StringComparison.OrdinalIgnoreCase)) id = p.Value.GetString();
                    else if (string.Equals(p.Name, "name", StringComparison.OrdinalIgnoreCase)) name = p.Value.GetString();
                    else if (string.Equals(p.Name, "status", StringComparison.OrdinalIgnoreCase)) status = p.Value.GetString();
                    else if (string.Equals(p.Name, "source", StringComparison.OrdinalIgnoreCase)) source = p.Value.GetString();
                }
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(status)) list.Add(new StationDecision(string.IsNullOrWhiteSpace(id) ? null : id.Trim(), name.Trim(), status.Trim(), string.IsNullOrWhiteSpace(source) ? null : source.Trim()));
            }
            return list;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The words for a station's license source as the server names it; null for none or an unknown one (an older server, or a newer source this program does not know).</summary>
    public static string? SourceLabel(string? source) => source?.Trim().ToLowerInvariant() switch
    {
        "subscription" => "Subscription",
        "included" or "first" or "first-station" or "grandfathered" => "Included with this install",
        "admin" or "manual" => "Authorized by admin",
        _ => null,
    };

    /// <summary>The key a station's source is remembered under: its id when the server sent one, else its clipped name in lower case.</summary>
    public static string SourceKey(string? id, string? name) => !string.IsNullOrWhiteSpace(id) ? id.Trim() : "name:" + ClipName(name).ToLowerInvariant();

    /// <summary>Remembers (or forgets, when a decision carries no known source) the source of each authorized station in <paramref name="sources"/>.</summary>
    public static void RememberSources(IDictionary<string, string> sources, IEnumerable<StationDecision>? decisions)
    {
        if (decisions is null) return;
        foreach (var d in decisions)
        {
            var key = SourceKey(d.Id, d.Name);
            if (d.Status.Equals("authorized", StringComparison.OrdinalIgnoreCase) && SourceLabel(d.Source) is { } label) sources[key] = label;
            else sources.Remove(key);
        }
    }

    /// <summary>The remembered source label of a station row (by id, then by name), or null.</summary>
    public static string? SourceFor(IReadOnlyDictionary<string, string> sources, string stationId, string name)
        => sources.TryGetValue(stationId, out var a) ? a : sources.TryGetValue(SourceKey(null, name), out var b) ? b : null;

    /// <summary>Applies the server's answers to the local stations: by id first, else by name (trimmed, clipped, any case). Authorized becomes licensed;
    /// pending and revoked are kept as they say, EXCEPT for a station whose group has a licensed count typed in by hand (LicenseManual): the server never
    /// takes that unlock away. A station the reply does not name is left as it is, and so is one whose status is not one of the three. Returns how many stations changed.</summary>
    public static int ApplyDecisions(Db db, IEnumerable<StationDecision>? decisions)
    {
        if (decisions is null) return 0;
        using var c = db.Open();
        var stations = Db.Rows(c, "SELECT s.id, s.name, s.license_state, CASE WHEN g.license_manual = 1 AND g.licensed_stations IS NOT NULL THEN 1 ELSE 0 END " +
                "FROM stations s LEFT JOIN markets m ON m.id = s.market_id LEFT JOIN regions r ON r.id = m.region_id LEFT JOIN broadcast_groups g ON g.id = r.group_id")
            .Select(r => (Id: r[0]!.ToString()!, Name: ClipName(r[1]?.ToString()), State: r[2]?.ToString(), Manual: Convert.ToInt64(r[3] ?? 0) == 1)).ToList();
        var changed = 0;
        foreach (var d in decisions)
        {
            var state = d.Status.ToLowerInvariant() switch { "authorized" => Licensed, "pending" => Pending, "revoked" => Revoked, _ => null };
            if (state is null) continue;
            var hit = d.Id is null ? stations.Where(_ => false).ToList() : stations.Where(s => s.Id == d.Id).ToList();
            if (hit.Count == 0) hit = stations.Where(s => string.Equals(s.Name, ClipName(d.Name), StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var s in hit)
            {
                if (s.State == state) continue;
                if (state != Licensed && s.Manual) continue;   // the admin's own unlock stands against a pending or revoked answer
                Db.Execute(c, "UPDATE stations SET license_state = @s WHERE id = @id", new { s = state, id = s.Id });
                changed++;
            }
        }
        return changed;
    }

    /// <summary>What the Licensing section of Settings shows for one station. <see cref="Kind"/> is one of licensed, pending, revoked, group-licensed, group-limit (for colours).</summary>
    public sealed record LicenseRow(string StationId, string Name, string Code, string Group, string Status, string Kind, string Detail);

    /// <summary>One row per station, all groups, by group name and then creation order (oldest first, the order the group's licensed count uses).
    /// Read live from the database; the same decision as <see cref="StationService.IsStationLicensed(Microsoft.Data.Sqlite.SqliteConnection, string)"/>.
    /// A station the server has not decided on (license_state empty) is licensed by its group's rule and says "Not reported yet".</summary>
    public static List<LicenseRow> LicenseRows(Db db)
    {
        using var c = db.Open();
        var stations = Db.Query<Station>(c, "SELECT * FROM stations");
        var rowid = Db.Rows(c, "SELECT id, rowid FROM stations").ToDictionary(r => r[0]!.ToString()!, r => Convert.ToInt64(r[1]));
        var markets = Db.Query<Market>(c, "SELECT * FROM markets").ToDictionary(m => m.Id);
        var regions = Db.Query<Region>(c, "SELECT * FROM regions").ToDictionary(r => r.Id);
        var groups = Db.Query<BroadcastGroup>(c, "SELECT * FROM broadcast_groups").ToDictionary(g => g.Id);
        BroadcastGroup? GroupOf(Station s) => s.MarketId is not null && markets.TryGetValue(s.MarketId, out var m) && regions.TryGetValue(m.RegionId, out var r) && groups.TryGetValue(r.GroupId, out var g) ? g : null;
        var rows = new List<LicenseRow>();
        foreach (var grp in stations.GroupBy(s => GroupOf(s)?.Id ?? "").OrderBy(g => g.Key == "" ? "\uffff" : groups[g.Key].Name, StringComparer.OrdinalIgnoreCase))
        {
            var group = grp.Key == "" ? null : groups[grp.Key];
            var ordered = grp.OrderBy(s => s.CreatedAt is null).ThenBy(s => s.CreatedAt).ThenBy(s => rowid.GetValueOrDefault(s.Id)).ToList();
            for (var rank = 0; rank < ordered.Count; rank++)
            {
                var s = ordered[rank];
                string status, kind, detail;
                switch (s.LicenseState)
                {
                    case Licensed: (status, kind, detail) = ("Licensed", "licensed", "Authorized by the licensing server."); break;
                    case Pending: (status, kind, detail) = ("Pending", "pending", "Waiting for authorization by the licensing server."); break;
                    case Revoked: (status, kind, detail) = ("Revoked", "revoked", "Switched off by the licensing server."); break;
                    default:
                        var rankText = group?.LicensedStations is int n ? $"station {rank + 1} of {n} licensed" : "the group has no station limit";
                        var ok = group is null || group.LicensedStations is not int lim || rank < lim;
                        (status, kind) = ok ? ("Licensed (group)", "group-licensed") : ("Not licensed (group limit)", "group-limit");
                        detail = "Not reported yet; " + rankText + ".";
                        break;
                }
                rows.Add(new LicenseRow(s.Id, s.Name, s.ShortCode, group?.Name ?? "", status, kind, detail));
            }
        }
        return rows;
    }
}
