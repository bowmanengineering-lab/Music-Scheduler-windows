using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>A fresh database in a temp folder with one group and one station, plus builders.</summary>
public sealed class TestEnv : IDisposable
{
    public string Dir { get; }
    public Db Db { get; }
    public Tenant T { get; }
    public static readonly DateOnly Day = new(2026, 12, 14);   // a Monday

    public TestEnv()
    {
        Dir = Path.Combine(Path.GetTempPath(), "mdtest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        Db = new Db(Path.Combine(Dir, "test.db"));
        Schema.Initialize(Db);
        var stations = new StationService(Db).ListStations();
        var st = stations.Single();
        T = new Tenant(st.Station.Id, st.Station.Name, st.GroupId!);
    }

    public Tenant OtherStation(string name, string code)
    {
        var svc = new StationService(Db);
        var st = svc.CreateStation(name, code, T.GroupId);
        return new Tenant(st.Id, st.Name, T.GroupId);
    }

    public Category Cat(string name, int order = 0, int rest = 240, string type = "music", bool active = true)
    {
        var c = new Category { GroupId = T.GroupId, Name = name, ShortCode = name[..Math.Min(3, name.Length)], CategoryTypeValue = type, RestPeriodMinutes = rest, SchedulingOrder = order, IsActive = active };
        using var conn = Db.Open();
        Data.Db.Insert(conn, c);
        return c;
    }

    public Artist Artist(string name)
    {
        var a = new Artist { GroupId = T.GroupId, Name = name };
        using var conn = Db.Open();
        Data.Db.Insert(conn, a);
        return a;
    }

    public Song Song(Category cat, Artist artist, string? title = null, Action<Song>? setup = null)
    {
        var s = new Song { GroupId = T.GroupId, Title = title ?? "song-" + Guid.NewGuid().ToString("N")[..6], ArtistId = artist.Id, CategoryId = cat.Id };
        setup?.Invoke(s);
        using var conn = Db.Open();
        Data.Db.Insert(conn, s);
        s.Category = cat; s.Artist = artist;
        return s;
    }

    public Clock Clock(IEnumerable<(string Type, Category? Cat, int Offset)> positions, string name = "clk", JsonArray? rules = null, JsonObject? categoryRules = null, Tenant? station = null)
    {
        var t = station ?? T;
        var c = new Clock { StationId = t.StationId, Name = name, Rules = rules, CategoryRules = categoryRules };
        using var conn = Db.Open();
        Data.Db.Insert(conn, c);
        int i = 0;
        foreach (var (type, cat, off) in positions)
        {
            var p = new ClockPosition { ClockId = c.Id, OrderIndex = i++, PositionType = type, CategoryId = cat?.Id, OffsetSeconds = off };
            Data.Db.Insert(conn, p);
            c.Positions.Add(p);
        }
        return c;
    }

    public void Rules(params JsonObject[] rules)
    {
        var row = new StationRules { StationId = T.StationId, StationName = T.StationId, Rules = new JsonArray(rules.Select(r => (JsonNode)r).ToArray()) };
        using var conn = Db.Open();
        Data.Db.Insert(conn, row);
    }

    public List<ScheduleEntry> MusicEntries(string? logId = null, Tenant? station = null)
    {
        var t = station ?? T;
        using var conn = Db.Open();
        var sql = "SELECT e.* FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s" + (logId is null ? "" : " AND e.log_id = @l") + " ORDER BY e.scheduled_time, e.position";
        return Data.Db.Query<ScheduleEntry>(conn, sql, new { s = t.StationId, l = logId ?? "" }).Where(e => e.ClockPositionType == "music").ToList();
    }

    public List<ScheduleEntry> Entries(string logId)
    {
        using var conn = Db.Open();
        return Data.Db.Query<ScheduleEntry>(conn, "SELECT * FROM schedule_entries WHERE log_id = @l ORDER BY position", new { l = logId });
    }

    public Song GetSong(string id)
    {
        using var conn = Db.Open();
        return Data.Db.QueryOne<Song>(conn, "SELECT * FROM songs WHERE id = @id", new { id })!;
    }

    public ScheduleLog GetLog(string id)
    {
        using var conn = Db.Open();
        return Data.Db.QueryOne<ScheduleLog>(conn, "SELECT * FROM schedule_logs WHERE id = @id", new { id })!;
    }

    public void SetLast(Song s, DateTime? when)
    {
        using var conn = Db.Open();
        Data.Db.Execute(conn, "UPDATE songs SET last_scheduled_at = @w WHERE id = @id", new { w = when, id = s.Id });
    }

    public static bool GapsOk(IEnumerable<ScheduleEntry> entries, int minutes, Func<ScheduleEntry, string> key)
    {
        var by = new Dictionary<string, List<DateTime>>();
        foreach (var e in entries)
        {
            if (e.SongId is null || e.ScheduledTime is null) continue;
            if (!by.TryGetValue(key(e), out var l)) by[key(e)] = l = new();
            l.Add(e.ScheduledTime.Value);
        }
        foreach (var times in by.Values)
        {
            times.Sort();
            for (int i = 1; i < times.Count; i++) if ((times[i] - times[i - 1]).TotalMinutes < minutes) return false;
        }
        return true;
    }

    public (ScheduleLog? Log, Scheduler.Engine.GenerateInfo Info) Gen(Clock clk, DateOnly? d = null, Tenant? station = null, DateTime? start = null, DateTime? end = null, Dictionary<int, string>? hourMap = null)
        => Scheduler.Engine.GenerateDay(Db, station ?? T, d ?? Day, clk.Id, start, end, hourMap);

    public static JsonObject Rule(string type, int priority, bool hard = false, string? attr = null, int? max = null, int? min = null, int? maxPct = null, int? minutes = null, string? label = null)
    {
        var o = new JsonObject { ["id"] = type + "-" + priority, ["type"] = type, ["enabled"] = true, ["is_hard"] = hard, ["priority"] = priority, ["label"] = label ?? type };
        if (attr is not null) o["attr"] = attr;
        if (max is not null) o["max"] = max;
        if (min is not null) o["min"] = min;
        if (maxPct is not null) o["max_pct"] = maxPct;
        if (minutes is not null) o["minutes"] = minutes;
        return o;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch { }
    }
}
