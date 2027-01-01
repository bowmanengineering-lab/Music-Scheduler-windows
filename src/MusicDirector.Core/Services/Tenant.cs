using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;

namespace MusicDirector.Core.Services;

/// <summary>Which station's schedule and which group's library the app works on, as plain values.</summary>
public sealed record Tenant(string StationId, string StationName, string GroupId)
{
    public static Tenant? For(SqliteConnection c, Station station)
    {
        var group = StationService.GroupOf(c, station.Id);
        return group is null ? null : new Tenant(station.Id, station.Name, group);
    }
}

public sealed class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message) { }
}

/// <summary>A user-facing refusal (the web app's 400/409 responses).</summary>
public sealed class DomainException : Exception
{
    public DomainException(string message) : base(message) { }
}

public sealed class StationService
{
    private readonly Db _db;
    public StationService(Db db) => _db = db;

    public static string? GroupOf(SqliteConnection c, string stationId)
    {
        var v = Db.Scalar(c, "SELECT g.id FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id JOIN broadcast_groups g ON g.id = r.group_id WHERE s.id = @id",
            new { id = stationId });
        return v?.ToString();
    }

    public sealed record StationInfo(Station Station, string? GroupId, string? GroupName, bool ChainActive);

    public List<StationInfo> ListStations()
    {
        using var c = _db.Open();
        var stations = Db.Query<Station>(c, "SELECT * FROM stations ORDER BY name");
        var groups = Db.Query<BroadcastGroup>(c, "SELECT * FROM broadcast_groups").ToDictionary(g => g.Id);
        var regions = Db.Query<Region>(c, "SELECT * FROM regions").ToDictionary(r => r.Id);
        var markets = Db.Query<Market>(c, "SELECT * FROM markets").ToDictionary(m => m.Id);
        var list = new List<StationInfo>();
        foreach (var s in stations)
        {
            Market? m = s.MarketId is not null && markets.TryGetValue(s.MarketId, out var mm) ? mm : null;
            Region? r = m is not null && regions.TryGetValue(m.RegionId, out var rr) ? rr : null;
            BroadcastGroup? g = r is not null && groups.TryGetValue(r.GroupId, out var gg) ? gg : null;
            bool active = (m?.IsActive ?? true) && (r?.IsActive ?? true) && (g?.IsActive ?? true);
            list.Add(new StationInfo(s, g?.Id, g?.Name, active));
        }
        return list;
    }

    /// <summary>What a station without a licence is told whenever it is asked to schedule, print or export.</summary>
    public const string NotLicensedMessage = "This station needs a license before it can be scheduled, printed or exported. Press Check license now on the Schedule page to subscribe (the station unlocks as soon as the payment goes through), or enter your activation code in Settings > Licensing.";

    /// <summary>The licensed-stations box of the Admin page: empty = unlimited (null), otherwise a whole number of 0 or more. Anything else is an error, never "unlimited".</summary>
    public static bool TryParseLicensedStations(string? text, out int? value)
    {
        value = null;
        var t = (text ?? "").Trim();
        if (t.Length == 0) return true;
        if (int.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)) { value = n; return true; }
        return false;
    }

    /// <summary>A station the licensing server has decided on (license_state set: "licensed", "pending" or "revoked") is licensed exactly when the server said
    /// "licensed", whatever its group's count is (and that never unlocks its siblings). Otherwise it is licensed when its group has no limit (NULL), or when
    /// its place among the group's stations (oldest first, by creation order) is within the group's licensed count. Always read live from the database,
    /// never cached: a license check-in or a manual authorization lifts the gate at once. A station that belongs to no group is not held back.</summary>
    public static bool IsStationLicensed(SqliteConnection c, string stationId)
    {
        if (Db.Scalar(c, "SELECT license_state FROM stations WHERE id = @id", new { id = stationId })?.ToString() is { Length: > 0 } state)
            return state == StationLicensing.Licensed;
        var group = GroupOf(c, stationId);
        if (group is null) return true;
        var limit = Db.Scalar(c, "SELECT licensed_stations FROM broadcast_groups WHERE id = @g", new { g = group });
        if (limit is null) return true;
        var n = Convert.ToInt64(limit, System.Globalization.CultureInfo.InvariantCulture);
        // oldest first by creation time, then rowid: the same order the tenancy migration uses
        var order = Db.Rows(c, "SELECT s.id FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g ORDER BY s.created_at IS NULL, s.created_at, s.rowid",
            new { g = group }).Select(r => r[0]!.ToString()!).ToList();
        var rank = order.IndexOf(stationId);
        return rank >= 0 && rank < n;
    }

    public static bool IsStationLicensed(Db db, string stationId)
    {
        using var c = db.Open();
        return IsStationLicensed(c, stationId);
    }

    public bool IsStationLicensed(string stationId) => IsStationLicensed(_db, stationId);

    /// <summary>Refuses (a DomainException with <see cref="NotLicensedMessage"/>) when the station is not licensed.</summary>
    public static void RequireLicensed(SqliteConnection c, string stationId)
    {
        if (!IsStationLicensed(c, stationId)) throw new DomainException(NotLicensedMessage);
    }

    public static void RequireLicensed(Db db, string stationId)
    {
        using var c = db.Open();
        RequireLicensed(c, stationId);
    }

    public Tenant? TenantFor(string stationId)
    {
        using var c = _db.Open();
        var st = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = stationId });
        return st is null ? null : Tenant.For(c, st);
    }

    public List<BroadcastGroup> ListGroups()
    {
        using var c = _db.Open();
        return Db.Query<BroadcastGroup>(c, "SELECT * FROM broadcast_groups ORDER BY name");
    }

    public sealed record TreeNode(string Kind, string Id, string Name, string ShortCode, bool IsActive, List<TreeNode> Children);

    public List<TreeNode> Tree()
    {
        using var c = _db.Open();
        var groups = Db.Query<BroadcastGroup>(c, "SELECT * FROM broadcast_groups ORDER BY name");
        var regions = Db.Query<Region>(c, "SELECT * FROM regions ORDER BY name");
        var markets = Db.Query<Market>(c, "SELECT * FROM markets ORDER BY name");
        var stations = Db.Query<Station>(c, "SELECT * FROM stations ORDER BY name");
        return groups.Select(g => new TreeNode("group", g.Id, g.Name, g.ShortCode, g.IsActive,
            regions.Where(r => r.GroupId == g.Id).Select(r => new TreeNode("region", r.Id, r.Name, "", r.IsActive,
                markets.Where(m => m.RegionId == r.Id).Select(m => new TreeNode("market", m.Id, m.Name, "", m.IsActive,
                    stations.Where(s => s.MarketId == m.Id).Select(s => new TreeNode("station", s.Id, s.Name, s.ShortCode, s.IsActive, new())).ToList()
                )).ToList()
            )).ToList()
        )).ToList();
    }

    // ── Groups ────────────────────────────────────────────────────────────────

    public BroadcastGroup CreateGroup(string name, string shortCode)
    {
        name = name.Trim(); shortCode = shortCode.Trim().ToUpperInvariant();
        if (name.Length == 0 || shortCode.Length == 0) throw new DomainException("Group name and code are required.");
        using var c = _db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM broadcast_groups WHERE name = @n", new { n = name }) is not null)
            throw new DomainException($"A group named \"{name}\" already exists.");
        var g = new BroadcastGroup { Name = name, ShortCode = shortCode };
        using var tx = c.BeginTransaction();
        Db.Insert(c, g, tx);
        // Every group gets a Default region and market so stations can be placed at once
        var region = new Region { GroupId = g.Id, Name = "Default" };
        var market = new Market { RegionId = region.Id, Name = "Default" };
        Db.Insert(c, region, tx);
        Db.Insert(c, market, tx);
        tx.Commit();
        return g;
    }

    public void UpdateGroup(BroadcastGroup g)
    {
        using var c = _db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM broadcast_groups WHERE name = @n AND id != @id", new { n = g.Name, id = g.Id }) is not null)
            throw new DomainException($"A group named \"{g.Name}\" already exists.");
        Db.Update(c, g);
        // a licensed count typed in by hand is the way to unlock a station without the server: it takes the group's stations off "pending" or "revoked" so the
        // count decides again, and a later "pending" or "revoked" answer from the server is not applied to them while the count stays (StationLicensing.ApplyDecisions)
        if (g.LicenseManual && g.LicensedStations is not null)
            Db.Execute(c, "UPDATE stations SET license_state = NULL WHERE license_state IN (@p, @rv) AND market_id IN (SELECT m.id FROM markets m JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g)", new { p = StationLicensing.Pending, rv = StationLicensing.Revoked, g = g.Id });
    }

    public void DeleteGroup(string groupId)
    {
        using var c = _db.Open();
        var regions = Db.ScalarLong(c, "SELECT COUNT(*) FROM regions WHERE group_id = @g", new { g = groupId });
        var stations = Db.ScalarLong(c, "SELECT COUNT(*) FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g", new { g = groupId });
        var songs = Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE group_id = @g", new { g = groupId });
        if (stations > 0 || songs > 0)
            throw new DomainException($"Cannot delete this group: still used by {stations} stations and {songs} songs. Move or delete those first.");
        using var tx = c.BeginTransaction();
        Db.Execute(c, "DELETE FROM markets WHERE region_id IN (SELECT id FROM regions WHERE group_id = @g)", new { g = groupId }, tx);
        Db.Execute(c, "DELETE FROM regions WHERE group_id = @g", new { g = groupId }, tx);
        Db.Execute(c, "DELETE FROM categories WHERE group_id = @g AND id NOT IN (SELECT category_id FROM songs)", new { g = groupId }, tx);
        Db.Execute(c, "DELETE FROM artists WHERE group_id = @g AND id NOT IN (SELECT artist_id FROM songs)", new { g = groupId }, tx);
        Db.Execute(c, "DELETE FROM events WHERE group_id = @g", new { g = groupId }, tx);
        Db.Execute(c, "DELETE FROM broadcast_groups WHERE id = @g", new { g = groupId }, tx);
        tx.Commit();
        _ = regions;
    }

    /// <summary>The group's first market (created with the group), used when adding a station.</summary>
    public Market? DefaultMarketOf(string groupId)
    {
        using var c = _db.Open();
        return Db.QueryOne<Market>(c, "SELECT m.* FROM markets m JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g ORDER BY m.rowid LIMIT 1", new { g = groupId });
    }

    // ── Stations ──────────────────────────────────────────────────────────────

    public Station CreateStation(string name, string shortCode, string groupId)
    {
        name = name.Trim(); shortCode = shortCode.Trim().ToUpperInvariant();
        if (name.Length == 0 || shortCode.Length == 0) throw new DomainException("Station name and code are required.");
        var market = DefaultMarketOf(groupId) ?? throw new DomainException("That group has no market to place the station in.");
        using var c = _db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM stations WHERE name = @n OR short_code = @s", new { n = name, s = shortCode }) is not null)
            throw new DomainException("A station with that name or code already exists.");
        var group = Db.QueryOne<BroadcastGroup>(c, "SELECT * FROM broadcast_groups WHERE id = @g", new { g = groupId });
        if (group?.LicensedStations is int limit)
        {
            var current = Db.ScalarLong(c, "SELECT COUNT(*) FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g", new { g = groupId });
            if (current >= limit) throw new DomainException($"Station limit reached: {current}/{limit} licensed stations used");
        }
        var st = new Station { Name = name, ShortCode = shortCode, MarketId = market.Id };
        Db.Insert(c, st);
        return st;
    }

    public void UpdateStation(Station st, string? newGroupId = null)
    {
        using var c = _db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM stations WHERE (name = @n OR short_code = @s) AND id != @id", new { n = st.Name, s = st.ShortCode, id = st.Id }) is not null)
            throw new DomainException("A station with that name or code already exists.");
        if (newGroupId is not null && GroupOf(c, st.Id) != newGroupId)
        {
            var counts = StationDataCounts(c, st.Id);
            var used = counts.Where(kv => kv.Value > 0).ToList();
            if (used.Count > 0)
                throw new DomainException("Cannot move this station to another group: it has " +
                    string.Join(", ", used.Select(kv => $"{kv.Value} {kv.Key}")) + " built on its current group's library. Delete those first.");
            var market = DefaultMarketOf(newGroupId) ?? throw new DomainException("That group has no market.");
            st.MarketId = market.Id;
        }
        st.ShortCode = st.ShortCode.ToUpperInvariant();
        Db.Update(c, st);
    }

    public static Dictionary<string, long> StationDataCounts(SqliteConnection c, string stationId) => new()
    {
        ["clocks"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM clocks WHERE station_id = @s", new { s = stationId }),
        ["week grids"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM week_grids WHERE station_id = @s", new { s = stationId }),
        ["schedule logs"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_logs WHERE station_id = @s", new { s = stationId }),
        ["unscheduled plays"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM air_extras WHERE station_id = @s", new { s = stationId }),
    };

    /// <summary>Deletes the station and everything that belongs to it, in one transaction (all or nothing): its schedule logs and their entries, week grids and their
    /// assignments, clocks and their positions, rules, imports and unscheduled plays. The group's library (songs, artists, categories, events) stays; the play history of the
    /// songs the station had scheduled or played is recomputed from what is left.</summary>
    public void DeleteStationWithData(string stationId)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var songIds = Db.Rows(c, "SELECT DISTINCT song_id FROM schedule_entries WHERE song_id IS NOT NULL AND log_id IN (SELECT id FROM schedule_logs WHERE station_id = @s) " +
                "UNION SELECT DISTINCT song_id FROM air_extras WHERE station_id = @s AND song_id IS NOT NULL", new { s = stationId }, tx).Select(r => r[0]!.ToString()!).ToList();
        Db.Execute(c, "DELETE FROM schedule_entries WHERE log_id IN (SELECT id FROM schedule_logs WHERE station_id = @s)", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM schedule_logs WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM grid_assignments WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM week_grids WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM clock_positions WHERE clock_id IN (SELECT id FROM clocks WHERE station_id = @s)", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM clocks WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM air_extras WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM station_rules WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM import_keys WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM import_sources WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM stations WHERE id = @s", new { s = stationId }, tx);
        if (songIds.Count > 0) Engine.RecomputeSongHistory(c, songIds, tx: tx);
        tx.Commit();
    }

    public void DeleteStation(string stationId)
    {
        using var c = _db.Open();
        var counts = StationDataCounts(c, stationId);
        var used = counts.Where(kv => kv.Value > 0 && kv.Key != "unscheduled plays").ToList();   // recorded unscheduled plays are the station's own and go with it
        if (used.Count > 0)
            throw new DomainException("Cannot delete this station: still used by " + string.Join(", ", used.Select(kv => $"{kv.Value} {kv.Key}")) + ". Move or delete those first.");
        using var tx = c.BeginTransaction();
        Db.Execute(c, "DELETE FROM grid_assignments WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM air_extras WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM station_rules WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM import_keys WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM import_sources WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM stations WHERE id = @s", new { s = stationId }, tx);
        tx.Commit();
    }

    public Dictionary<string, long> GroupLibraryCounts(string groupId)
    {
        using var c = _db.Open();
        return new Dictionary<string, long>
        {
            ["songs"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE group_id = @g", new { g = groupId }),
            ["artists"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM artists WHERE group_id = @g", new { g = groupId }),
            ["categories"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM categories WHERE group_id = @g", new { g = groupId }),
            ["events"] = Db.ScalarLong(c, "SELECT COUNT(*) FROM events WHERE group_id = @g", new { g = groupId }),
        };
    }
}
