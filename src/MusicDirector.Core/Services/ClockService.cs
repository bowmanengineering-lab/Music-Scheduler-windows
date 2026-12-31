using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Services;

/// <summary>Clocks, week grids and station rules of the active station. Port of the
/// clocks/grids/rules routers.</summary>
public sealed class ClockService
{
    private readonly Db _db;
    public ClockService(Db db) => _db = db;

    // ── Clocks ────────────────────────────────────────────────────────────────

    public static List<Clock> LoadClocks(SqliteConnection c, string stationId, IEnumerable<string>? ids = null, SqliteTransaction? tx = null)
    {
        List<Clock> clocks = ids is null
            ? Db.Query<Clock>(c, "SELECT * FROM clocks WHERE station_id = @s ORDER BY name", new { s = stationId }, tx)
            : Db.QueryIn<Clock>(c, "SELECT * FROM clocks WHERE station_id = @s AND id IN ({IN})", ids, new { s = stationId }, tx);
        if (clocks.Count == 0) return clocks;
        var positions = Db.QueryIn<ClockPosition>(c, "SELECT * FROM clock_positions WHERE clock_id IN ({IN}) ORDER BY order_index, rowid", clocks.Select(x => x.Id), tx: tx);
        var byClock = positions.GroupBy(p => p.ClockId).ToDictionary(g => g.Key, g => g.OrderBy(p => p.OrderIndex).ToList());
        foreach (var cl in clocks) cl.Positions = byClock.GetValueOrDefault(cl.Id) ?? new List<ClockPosition>();
        return clocks;
    }

    public List<Clock> ListClocks(Tenant t)
    {
        using var c = _db.Open();
        return LoadClocks(c, t.StationId);
    }

    public Clock? GetClock(Tenant t, string clockId)
    {
        using var c = _db.Open();
        return LoadClocks(c, t.StationId, new[] { clockId }).FirstOrDefault();
    }

    private static void CheckRefs(SqliteConnection c, Tenant t, IEnumerable<ClockPosition>? positions, IEnumerable<string>? allowed, JsonObject? categoryRules, Clock? existing)
    {
        var haveCats = new HashSet<string>();
        var haveEvents = new HashSet<string>();
        if (existing is not null)
        {
            foreach (var p in existing.Positions)
            {
                if (p.CategoryId is not null) haveCats.Add(p.CategoryId);
                foreach (var a in p.AlternateCategoryIds) haveCats.Add(a);
                if (p.EventId is not null) haveEvents.Add(p.EventId);
            }
            foreach (var a in existing.AllowedCategoryIds ?? new()) haveCats.Add(a);
            if (existing.CategoryRules is not null) foreach (var k in existing.CategoryRules.Select(kv => kv.Key)) haveCats.Add(k);
        }
        var cats = new HashSet<string>();
        var events = new HashSet<string>();
        foreach (var p in positions ?? Array.Empty<ClockPosition>())
        {
            if (!string.IsNullOrEmpty(p.CategoryId)) cats.Add(p.CategoryId);
            foreach (var a in p.AlternateCategoryIds) if (!string.IsNullOrEmpty(a)) cats.Add(a);
            if (!string.IsNullOrEmpty(p.EventId)) events.Add(p.EventId);
        }
        foreach (var a in allowed ?? Array.Empty<string>()) if (!string.IsNullOrEmpty(a)) cats.Add(a);
        if (categoryRules is not null) foreach (var k in categoryRules.Select(kv => kv.Key)) cats.Add(k);
        cats.ExceptWith(haveCats);
        if (cats.Count > 0)
        {
            var found = Db.QueryIn<Category>(c, "SELECT id FROM categories WHERE group_id = @g AND id IN ({IN})", cats, new { g = t.GroupId }).Select(x => x.Id).ToHashSet();
            if (!found.SetEquals(cats)) throw new DomainException("Unknown category");
        }
        events.ExceptWith(haveEvents);
        if (events.Count > 0)
        {
            var found = Db.QueryIn<Event>(c, "SELECT * FROM events WHERE group_id = @g AND event_id IN ({IN})", events, new { g = t.GroupId }).Select(x => x.EventId).ToHashSet();
            if (!found.SetEquals(events)) throw new DomainException("Unknown event");
        }
    }

    public Clock CreateClock(Tenant t, string name, string description, IEnumerable<ClockPosition>? positions = null)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainException("Clock name is required.");
        using var c = _db.Open();
        var posList = positions?.ToList() ?? new List<ClockPosition>();
        CheckRefs(c, t, posList, null, null, null);
        var clock = new Clock { StationId = t.StationId, Name = name.Trim(), Description = description ?? "", IsActive = true };
        using var tx = c.BeginTransaction();
        Db.Insert(c, clock, tx);
        foreach (var p in posList)
        {
            p.Id = Guid.NewGuid().ToString();
            p.ClockId = clock.Id;
            Db.Insert(c, p, tx);
        }
        tx.Commit();
        return LoadClocks(c, t.StationId, new[] { clock.Id }).First();
    }

    /// <summary>A new clock that is a full copy of an existing one: its positions (new ids), rules, per-category rules and allowed categories.</summary>
    public Clock CopyClock(Tenant t, string clockId, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) throw new DomainException("Clock name is required.");
        using var c = _db.Open();
        var src = LoadClocks(c, t.StationId, new[] { clockId }).FirstOrDefault() ?? throw new NotFoundException("Clock not found");
        var clock = new Clock
        {
            StationId = t.StationId, Name = newName.Trim(), Description = src.Description, IsActive = src.IsActive,
            Rules = src.Rules is null ? null : (System.Text.Json.Nodes.JsonArray)src.Rules.DeepClone(),
            CategoryRules = src.CategoryRules is null ? null : (System.Text.Json.Nodes.JsonObject)src.CategoryRules.DeepClone(),
            AllowedCategoryIds = src.AllowedCategoryIds?.ToList(),
        };
        using var tx = c.BeginTransaction();
        Db.Insert(c, clock, tx);
        foreach (var p in src.Positions.OrderBy(x => x.OrderIndex))
        {
            Db.Insert(c, new ClockPosition
            {
                Id = Guid.NewGuid().ToString(), ClockId = clock.Id, OrderIndex = p.OrderIndex, PositionType = p.PositionType, CategoryId = p.CategoryId,
                AlternateCategoryIds = p.AlternateCategoryIds.ToList(), EventId = p.EventId, OffsetSeconds = p.OffsetSeconds, IsBreak = p.IsBreak,
                BreakDurationMs = p.BreakDurationMs, Notes = p.Notes, HardSync = p.HardSync,
            }, tx);
        }
        tx.Commit();
        return LoadClocks(c, t.StationId, new[] { clock.Id }).First();
    }

    /// <summary>Why a new clock cannot have this name (blank, or one of the station's clocks has it, any case), or null.</summary>
    public static string? CheckNewClockName(IEnumerable<string> existingNames, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Clock name is required.";
        return existingNames.Any(n => string.Equals(n.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)) ? $"A clock named '{name.Trim()}' already exists." : null;
    }

    /// <summary>A new clock with a name no other clock of the station has: empty, or a full copy of another clock when copyFromId is given.</summary>
    public Clock AddClock(Tenant t, string name, string? copyFromId = null)
    {
        using (var c = _db.Open())
            if (CheckNewClockName(Db.Query<Clock>(c, "SELECT * FROM clocks WHERE station_id = @s", new { s = t.StationId }).Select(x => x.Name), name) is { } why) throw new DomainException(why);
        return string.IsNullOrEmpty(copyFromId) ? CreateClock(t, name, "") : CopyClock(t, copyFromId, name);
    }

    public sealed class ClockUpdate
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool? IsActive { get; set; }
        public bool? IsHidden { get; set; }
        public List<ClockPosition>? Positions { get; set; }
        public List<string>? AllowedCategoryIds { get; set; }
        public JsonArray? Rules { get; set; }
        public bool RulesSet { get; set; }
        public JsonObject? CategoryRules { get; set; }
    }

    public Clock UpdateClock(Tenant t, string clockId, ClockUpdate u)
    {
        using var c = _db.Open();
        var clock = LoadClocks(c, t.StationId, new[] { clockId }).FirstOrDefault() ?? throw new NotFoundException("Clock not found");
        foreach (var p in u.Positions ?? new())
            if (p.OffsetSeconds < 0 || p.OffsetSeconds >= 3600) throw new DomainException("A position's offset must stay inside the hour.");
        CheckRefs(c, t, u.Positions, u.AllowedCategoryIds, u.CategoryRules, clock);
        using var tx = c.BeginTransaction();
        if (u.Name is not null) clock.Name = u.Name;
        if (u.Description is not null) clock.Description = u.Description;
        if (u.IsActive is not null) clock.IsActive = u.IsActive.Value;
        if (u.IsHidden is not null) clock.IsHidden = u.IsHidden.Value;
        if (u.AllowedCategoryIds is not null) clock.AllowedCategoryIds = u.AllowedCategoryIds;
        if (u.RulesSet) clock.Rules = u.Rules;
        if (u.CategoryRules is not null) clock.CategoryRules = u.CategoryRules;
        Db.Update(c, clock, tx);
        if (u.Positions is not null) UpsertPositions(c, tx, clockId, u.Positions);
        tx.Commit();
        return LoadClocks(c, t.StationId, new[] { clockId }).First();
    }

    /// <summary>Update positions in place so their ids (referenced by log entries) survive.
    /// Matching is by the position's own id; a payload without any ids falls back to
    /// (order_index, type, category), then to (type, category) nearest in order.</summary>
    private static void UpsertPositions(SqliteConnection c, SqliteTransaction tx, string clockId, List<ClockPosition> incoming)
    {
        var existing = Db.Query<ClockPosition>(c, "SELECT * FROM clock_positions WHERE clock_id = @c", new { c = clockId }, tx);
        var byId = existing.ToDictionary(p => p.Id);
        var claimed = new HashSet<string>();
        var plan = new ClockPosition?[incoming.Count];
        for (int i = 0; i < incoming.Count; i++)
        {
            var pd = incoming[i];
            if (!string.IsNullOrEmpty(pd.Id) && byId.TryGetValue(pd.Id, out var e) && !claimed.Contains(pd.Id))
            {
                plan[i] = e;
                claimed.Add(pd.Id);
            }
        }
        bool legacy = incoming.All(p => string.IsNullOrEmpty(p.Id));
        if (legacy)
        {
            for (int i = 0; i < incoming.Count; i++)
            {
                if (plan[i] is not null) continue;
                var pd = incoming[i];
                var match = existing.FirstOrDefault(p => !claimed.Contains(p.Id) && p.OrderIndex == pd.OrderIndex && p.PositionType == pd.PositionType && p.CategoryId == pd.CategoryId);
                if (match is not null) { plan[i] = match; claimed.Add(match.Id); }
            }
            for (int i = 0; i < incoming.Count; i++)
            {
                if (plan[i] is not null) continue;
                var pd = incoming[i];
                var same = existing.Where(p => !claimed.Contains(p.Id) && p.PositionType == pd.PositionType && p.CategoryId == pd.CategoryId).ToList();
                if (same.Count > 0)
                {
                    var match = same.MinBy(p => Math.Abs(p.OrderIndex - pd.OrderIndex))!;
                    plan[i] = match; claimed.Add(match.Id);
                }
            }
        }
        for (int i = 0; i < incoming.Count; i++)
        {
            var pd = incoming[i];
            var pos = plan[i];
            if (pos is null)
            {
                var np = new ClockPosition
                {
                    Id = Guid.NewGuid().ToString(), ClockId = clockId, OrderIndex = pd.OrderIndex, PositionType = pd.PositionType,
                    CategoryId = string.IsNullOrEmpty(pd.CategoryId) ? null : pd.CategoryId, AlternateCategoryIds = pd.AlternateCategoryIds ?? new(),
                    EventId = string.IsNullOrEmpty(pd.EventId) ? null : pd.EventId, OffsetSeconds = pd.OffsetSeconds, IsBreak = pd.IsBreak,
                    BreakDurationMs = pd.BreakDurationMs, Notes = pd.Notes ?? "", HardSync = pd.HardSync,
                };
                Db.Insert(c, np, tx);
            }
            else
            {
                pos.OrderIndex = pd.OrderIndex; pos.PositionType = pd.PositionType;
                pos.CategoryId = string.IsNullOrEmpty(pd.CategoryId) ? null : pd.CategoryId;
                pos.AlternateCategoryIds = pd.AlternateCategoryIds ?? new();
                pos.EventId = string.IsNullOrEmpty(pd.EventId) ? null : pd.EventId;
                pos.OffsetSeconds = pd.OffsetSeconds; pos.IsBreak = pd.IsBreak; pos.BreakDurationMs = pd.BreakDurationMs; pos.Notes = pd.Notes ?? ""; pos.HardSync = pd.HardSync;
                Db.Update(c, pos, tx);
            }
        }
        var removed = existing.Where(p => !claimed.Contains(p.Id)).Select(p => p.Id).ToList();
        DetachEntries(c, tx, removed);
        foreach (var chunk in removed.Chunk(500))
        {
            using var cmd = Db.Cmd(c, "", null, tx);
            cmd.CommandText = $"DELETE FROM clock_positions WHERE id IN ({Db.InList(cmd, chunk)})";
            cmd.ExecuteNonQuery();
        }
    }

    private static void DetachEntries(SqliteConnection c, SqliteTransaction tx, List<string> positionIds)
    {
        foreach (var chunk in positionIds.Chunk(500))
        {
            using var cmd = Db.Cmd(c, "", null, tx);
            cmd.CommandText = $"UPDATE schedule_entries SET clock_position_id = NULL WHERE clock_position_id IN ({Db.InList(cmd, chunk)})";
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteClock(Tenant t, string clockId)
    {
        using var c = _db.Open();
        var clock = LoadClocks(c, t.StationId, new[] { clockId }).FirstOrDefault() ?? throw new NotFoundException("Clock not found");
        var grids = Db.Query<WeekGrid>(c, "SELECT * FROM week_grids WHERE station_id = @s", new { s = t.StationId }).Count(g => g.Slots.Contains(clockId));
        if (grids > 0) throw new DomainException($"Cannot delete this clock: still used by {grids} week grids. Move or delete those first.");
        using var tx = c.BeginTransaction();
        DetachEntries(c, tx, clock.Positions.Select(p => p.Id).ToList());
        Db.Execute(c, "DELETE FROM clock_positions WHERE clock_id = @c", new { c = clockId }, tx);
        Db.Execute(c, "DELETE FROM clocks WHERE id = @c", new { c = clockId }, tx);
        tx.Commit();
    }

    // ── Week grids ────────────────────────────────────────────────────────────

    public List<WeekGrid> ListGrids(Tenant t)
    {
        using var c = _db.Open();
        return Db.Query<WeekGrid>(c, "SELECT * FROM week_grids WHERE station_id = @s ORDER BY name", new { s = t.StationId });
    }

    private static void CheckSlotClocks(SqliteConnection c, Tenant t, List<string?> slots, IEnumerable<string?>? already, SqliteTransaction? tx)
    {
        var keep = (already ?? Array.Empty<string?>()).Where(x => x is not null).Select(x => x!).ToHashSet();
        var ids = slots.Where(x => !string.IsNullOrEmpty(x) && !keep.Contains(x)).Select(x => x!).ToHashSet();
        if (ids.Count == 0) return;
        var found = Db.QueryIn<Clock>(c, "SELECT id FROM clocks WHERE station_id = @s AND id IN ({IN})", ids, new { s = t.StationId }, tx).Select(x => x.Id).ToHashSet();
        if (!found.SetEquals(ids)) throw new DomainException("Unknown clock");
    }

    private static void ClearDefault(SqliteConnection c, Tenant t, string excludeId, bool holiday, SqliteTransaction tx)
    {
        Db.Execute(c, "UPDATE week_grids SET is_default = 0 WHERE station_id = @s AND is_holiday = @h AND id != @id AND is_default = 1",
            new { s = t.StationId, h = holiday ? 1 : 0, id = excludeId }, tx);
    }

    public WeekGrid CreateGrid(Tenant t, WeekGrid grid)
    {
        if (string.IsNullOrWhiteSpace(grid.Name)) throw new DomainException("Name is required.");
        using var c = _db.Open();
        if (grid.Slots.Count != 168) grid.Slots = Enumerable.Repeat<string?>(null, 168).ToList();
        using var tx = c.BeginTransaction();
        CheckSlotClocks(c, t, grid.Slots, null, tx);
        grid.StationId = t.StationId;
        if (grid.IsDefault) ClearDefault(c, t, grid.Id, grid.IsHoliday, tx);
        Db.Insert(c, grid, tx);
        tx.Commit();
        return grid;
    }

    public WeekGrid UpdateGrid(Tenant t, WeekGrid grid)
    {
        using var c = _db.Open();
        var cur = Db.QueryOne<WeekGrid>(c, "SELECT * FROM week_grids WHERE id = @id AND station_id = @s", new { id = grid.Id, s = t.StationId }) ?? throw new NotFoundException("Grid not found");
        if (grid.Slots.Count != 168) throw new DomainException("slots must have exactly 168 elements");
        using var tx = c.BeginTransaction();
        CheckSlotClocks(c, t, grid.Slots, cur.Slots, tx);
        if (grid.IsDefault) ClearDefault(c, t, grid.Id, cur.IsHoliday, tx);
        grid.StationId = cur.StationId;
        Db.Update(c, grid, tx);
        tx.Commit();
        return grid;
    }

    public void SetDefaultGrid(Tenant t, string gridId)
    {
        using var c = _db.Open();
        var cur = Db.QueryOne<WeekGrid>(c, "SELECT * FROM week_grids WHERE id = @id AND station_id = @s", new { id = gridId, s = t.StationId }) ?? throw new NotFoundException("Grid not found");
        using var tx = c.BeginTransaction();
        ClearDefault(c, t, gridId, cur.IsHoliday, tx);
        Db.Execute(c, "UPDATE week_grids SET is_default = 1 WHERE id = @id", new { id = gridId }, tx);
        tx.Commit();
    }

    public void DeleteGrid(Tenant t, string gridId)
    {
        using var c = _db.Open();
        _ = Db.QueryOne<WeekGrid>(c, "SELECT id FROM week_grids WHERE id = @id AND station_id = @s", new { id = gridId, s = t.StationId }) ?? throw new NotFoundException("Grid not found");
        using var tx = c.BeginTransaction();
        Db.Execute(c, "DELETE FROM grid_assignments WHERE grid_id = @id", new { id = gridId }, tx);   // dates assigned to a grid that is gone would point at nothing
        Db.Execute(c, "DELETE FROM week_grids WHERE id = @id", new { id = gridId }, tx);
        tx.Commit();
    }

    // ── Grids assigned to dates ───────────────────────────────────────────────

    /// <summary>The station's assignments (of one grid when given), earliest start first.</summary>
    public List<GridAssignment> ListAssignments(Tenant t, string? gridId = null)
    {
        using var c = _db.Open();
        var all = string.IsNullOrEmpty(gridId)
            ? Db.Query<GridAssignment>(c, "SELECT * FROM grid_assignments WHERE station_id = @s", new { s = t.StationId })
            : Db.Query<GridAssignment>(c, "SELECT * FROM grid_assignments WHERE station_id = @s AND grid_id = @g", new { s = t.StationId, g = gridId });
        return all.OrderBy(a => a.StartDate).ThenBy(a => a.CreatedAt).ToList();
    }

    /// <summary>Assign the grid to the dates (end inclusive); saved at once. A yearly range must be shorter than a year.</summary>
    public GridAssignment AddAssignment(Tenant t, string gridId, DateOnly start, DateOnly end, bool repeatYearly, string? note)
    {
        if (end < start) throw new DomainException("The end date must be on or after the start date.");
        var a = new GridAssignment { StationId = t.StationId, GridId = gridId, StartDate = start, EndDate = end, RepeatYearly = repeatYearly, Note = (note ?? "").Trim() };
        if (a.Note.Length > 200) throw new DomainException("The note is too long (200 characters at most).");
        if (repeatYearly && GridAssignments.SpanDays(a) >= 365) throw new DomainException("A range that repeats every year must be shorter than a year.");
        using var c = _db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM week_grids WHERE id = @id AND station_id = @s", new { id = gridId, s = t.StationId }) is null) throw new NotFoundException("Grid not found");
        if (Db.Scalar(c, "SELECT 1 FROM grid_assignments WHERE station_id = @s AND grid_id = @g AND start_date = @a AND end_date = @b AND repeat_yearly = @y",
                new { s = t.StationId, g = gridId, a = Db.FormatDate(start), b = Db.FormatDate(end), y = repeatYearly ? 1 : 0 }) is not null)
            throw new DomainException("That grid is already assigned to exactly those dates.");
        Db.Insert(c, a);
        return a;
    }

    public void RemoveAssignment(Tenant t, string assignmentId)
    {
        using var c = _db.Open();
        if (Db.Scalar(c, "SELECT 1 FROM grid_assignments WHERE id = @id AND station_id = @s", new { id = assignmentId, s = t.StationId }) is null) throw new NotFoundException("Assignment not found");
        Db.Execute(c, "DELETE FROM grid_assignments WHERE id = @id", new { id = assignmentId });
    }

    /// <summary>Which grid the date uses (an assigned one, else the default) and why: what a person checks before trusting the dates.</summary>
    public GridChoice GridFor(Tenant t, DateOnly d)
    {
        using var c = _db.Open();
        return ScheduleService.GridFor(c, t, d);
    }

    /// <summary>Overlap warnings for the station's assignments, by assignment id ("overlaps 'Normal MORE MUSIC' Dec 20-31: the shorter range wins").</summary>
    public Dictionary<string, List<string>> AssignmentWarnings(Tenant t, DateOnly today)
    {
        using var c = _db.Open();
        var names = Db.Query<WeekGrid>(c, "SELECT * FROM week_grids WHERE station_id = @s", new { s = t.StationId }).ToDictionary(g => g.Id, g => g.Name);
        var list = Db.Query<GridAssignment>(c, "SELECT * FROM grid_assignments WHERE station_id = @s", new { s = t.StationId });
        return GridAssignments.OverlapWarnings(list, id => names.GetValueOrDefault(id, "?"), today);
    }

    // ── Station rules ─────────────────────────────────────────────────────────

    public StationRules GetOrCreateRules(Tenant t)
    {
        using var c = _db.Open();
        var row = Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = t.StationId });
        if (row is not null) return row;
        row = new StationRules { StationId = t.StationId, StationName = t.StationId };
        try { Db.Insert(c, row); }
        catch (SqliteException)
        {
            row = Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = t.StationId });
            if (row is null) throw;
        }
        return row;
    }

    public StationRules SaveRules(Tenant t, JsonArray rules)
    {
        var row = GetOrCreateRules(t);
        row.Rules = rules;
        using var c = _db.Open();
        Db.Update(c, row);
        return row;
    }
}
