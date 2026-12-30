using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;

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

    public void DeleteStation(string stationId)
    {
        using var c = _db.Open();
        var counts = StationDataCounts(c, stationId);
        var used = counts.Where(kv => kv.Value > 0 && kv.Key != "unscheduled plays").ToList();   // recorded unscheduled plays are the station's own and go with it
        if (used.Count > 0)
            throw new DomainException("Cannot delete this station: still used by " + string.Join(", ", used.Select(kv => $"{kv.Value} {kv.Key}")) + ". Move or delete those first.");
        using var tx = c.BeginTransaction();
        Db.Execute(c, "DELETE FROM air_extras WHERE station_id = @s", new { s = stationId }, tx);
        Db.Execute(c, "DELETE FROM station_rules WHERE station_id = @s", new { s = stationId }, tx);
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
