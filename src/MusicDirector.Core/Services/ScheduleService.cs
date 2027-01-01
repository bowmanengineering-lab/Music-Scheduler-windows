using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Export;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;

namespace MusicDirector.Core.Services;

/// <summary>Logs: generation, editing, candidates, unscheduling, export. Port of the schedule router.</summary>
public sealed class ScheduleService
{
    private readonly Db _db;
    private readonly SettingsService _settings;

    public ScheduleService(Db db, SettingsService settings)
    {
        _db = db;
        _settings = settings;
    }

    // ── Logs ──────────────────────────────────────────────────────────────────

    /// <summary>Whether this station may be scheduled, printed and exported (see <see cref="StationService.IsStationLicensed(SqliteConnection, string)"/>); read live.</summary>
    public bool IsLicensed(Tenant t) => StationService.IsStationLicensed(_db, t.StationId);

    public List<ScheduleLog> ListLogs(Tenant t)
    {
        using var c = _db.Open();
        return Db.Query<ScheduleLog>(c, "SELECT * FROM schedule_logs WHERE station_id = @s ORDER BY schedule_date DESC", new { s = t.StationId });
    }

    /// <summary>The logs the lists show: those with at least one music entry that holds a song (liners and spots alone do not count). A log without one is
    /// only hidden, never deleted: it still opens by id and generation still finds and reuses it (<see cref="ListLogs"/> returns every log).</summary>
    public List<ScheduleLog> ListVisibleLogs(Tenant t)
    {
        var logs = ListLogs(t);
        if (logs.Count == 0) return logs;
        using var c = _db.Open();
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(x => x.Id);
        var withMusic = new HashSet<string>();
        foreach (var row in Db.Rows(c, "SELECT e.log_id, e.clock_position_type, e.category_id FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id IS NOT NULL", new { s = t.StationId }))
        {
            var lid = row[0]!.ToString()!;
            if (withMusic.Contains(lid)) continue;
            var probe = new ScheduleEntry { ClockPositionType = row[1]?.ToString() ?? "", CategoryId = row[2]?.ToString() };
            if (Engine.IsMusicEntry(probe, cats)) withMusic.Add(lid);
        }
        return logs.Where(l => withMusic.Contains(l.Id)).ToList();
    }

    /// <summary>Dates of the station's logs after a day (hidden empty ones included): the days an unschedule of that day also clears.</summary>
    public List<DateOnly> LaterDays(Tenant t, DateOnly after) => ListLogs(t).Where(l => l.ScheduleDate > after).Select(l => l.ScheduleDate).OrderBy(d => d).ToList();

    /// <summary>Unscheduling a day unschedules every LATER day of the station too (a schedule is a run of days: the next day's rotation was built on this one),
    /// inside the caller's transaction. Every category (no set): the later logs are removed completely, entries and log row. A category set: those categories are
    /// cleared on all later days and the logs stay. The affected songs are added to <paramref name="historySongs"/> for the single recount. Returns the later dates.</summary>
    private static List<DateOnly> CascadeLater(SqliteConnection c, SqliteTransaction tx, Tenant t, DateOnly after, HashSet<string>? catSet, List<string> historySongs)
    {
        var later = Db.Query<ScheduleLog>(c, "SELECT * FROM schedule_logs WHERE station_id = @s AND schedule_date > @d ORDER BY schedule_date",
            new { s = t.StationId, d = Db.FormatDate(after) }, tx);
        if (later.Count == 0) return new();
        if (catSet is not null)
        {
            foreach (var e in MusicEntriesIn(c, t, later.Select(l => l.Id).ToList(), null, null, catSet, tx))
            {
                historySongs.Add(e.SongId!);
                e.SongId = null; e.WasManual = false; e.RotationScore = null; e.RuleViolations = new JsonArray(); e.ClearAir();
                Db.Update(c, e, tx);
            }
        }
        else
        {
            foreach (var l in later)
            {
                historySongs.AddRange(Db.Rows(c, "SELECT DISTINCT song_id FROM schedule_entries WHERE log_id = @l AND song_id IS NOT NULL", new { l = l.Id }, tx).Select(r => r[0]!.ToString()!));
                Db.Execute(c, "DELETE FROM schedule_entries WHERE log_id = @l", new { l = l.Id }, tx);
                Db.Execute(c, "DELETE FROM schedule_logs WHERE id = @l", new { l = l.Id }, tx);
            }
        }
        return later.Select(l => l.ScheduleDate).ToList();
    }

    /// <summary>How many music positions are still empty in each of the station's logs (log id to count; logs with none are left out).</summary>
    public Dictionary<string, int> UnscheduledCounts(Tenant t)
    {
        using var c = _db.Open();
        var rows = Db.Rows(c, @"SELECT e.log_id, COUNT(*) FROM schedule_entries e
            JOIN schedule_logs l ON l.id = e.log_id LEFT JOIN categories k ON k.id = e.category_id
            WHERE l.station_id = @s AND e.song_id IS NULL
              AND (e.clock_position_type = 'music' OR (coalesce(e.clock_position_type, '') = '' AND k.category_type != 'non_music'))
              AND (k.id IS NULL OR k.category_type != 'non_music')
            GROUP BY e.log_id", new { s = t.StationId });
        return rows.ToDictionary(r => r[0]!.ToString()!, r => Convert.ToInt32(r[1]));
    }

    private static ScheduleLog ScopedLog(SqliteConnection c, Tenant t, string logId)
        => Db.QueryOne<ScheduleLog>(c, "SELECT * FROM schedule_logs WHERE id = @id AND station_id = @s", new { id = logId, s = t.StationId }) ?? throw new NotFoundException("Log not found");

    private static ScheduleEntry ScopedEntry(SqliteConnection c, Tenant t, string logId, string entryId)
        => Db.QueryOne<ScheduleEntry>(c, "SELECT e.* FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE e.id = @e AND e.log_id = @l AND l.station_id = @s",
               new { e = entryId, l = logId, s = t.StationId }) ?? throw new NotFoundException("Entry not found");

    /// <summary>Per-entry clock position details the editor shows (break time, event title, notes).</summary>
    public sealed class EntryView
    {
        public ScheduleEntry Entry { get; init; } = null!;
        public string PositionType { get; init; } = "";
        public string Notes { get; init; } = "";
        public int OffsetSeconds { get; init; }
        public bool IsBreak { get; init; }
        public int BreakDurationMs { get; init; }
        public bool HardSync { get; init; }
        public int? EventStartsAtSeconds { get; init; }
        public string EventTitle { get; init; } = "";
        public string EventId { get; init; } = "";
        public string EventSync { get; init; } = "";
        public string EventEnd { get; init; } = "";
        public bool IsMusic { get; init; }
    }

    public sealed class LogView
    {
        public ScheduleLog Log { get; init; } = null!;
        public Dictionary<string, Category> Categories { get; init; } = new();
        public List<EntryView> Entries { get; init; } = new();
    }

    /// <summary>The log with its entries (songs, artists, categories, clock position details attached).</summary>
    public LogView GetLog(Tenant t, string logId)
    {
        using var c = _db.Open();
        var log = ScopedLog(c, t, logId);
        return BuildView(c, t, log);
    }

    private static LogView BuildView(SqliteConnection c, Tenant t, ScheduleLog log)
    {
        var entries = Db.Query<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id = @l ORDER BY position", new { l = log.Id });
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(x => x.Id);
        var songIds = entries.Where(e => e.SongId is not null).Select(e => e.SongId!).Distinct().ToList();
        var songs = Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", songIds).ToDictionary(s => s.Id);
        var artists = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id);
        foreach (var s in songs.Values) { s.Artist = artists.GetValueOrDefault(s.ArtistId); s.Category = cats.GetValueOrDefault(s.CategoryId); }
        var cpIds = entries.Where(e => e.ClockPositionId is not null).Select(e => e.ClockPositionId!).Distinct().ToList();
        var cps = Db.QueryIn<ClockPosition>(c, "SELECT cp.* FROM clock_positions cp JOIN clocks k ON k.id = cp.clock_id WHERE k.station_id = @s AND cp.id IN ({IN})", cpIds, new { s = t.StationId }).ToDictionary(p => p.Id);
        var eventIds = cps.Values.Where(p => !string.IsNullOrEmpty(p.EventId)).Select(p => p.EventId!).Distinct().ToList();
        var events = Db.QueryIn<Event>(c, "SELECT * FROM events WHERE group_id = @g AND event_id IN ({IN})", eventIds, new { g = t.GroupId }).ToDictionary(e => e.EventId);
        var views = new List<EntryView>();
        foreach (var e in entries)
        {
            e.Song = e.SongId is not null ? songs.GetValueOrDefault(e.SongId) : null;
            e.Category = e.CategoryId is not null ? cats.GetValueOrDefault(e.CategoryId) : null;
            var cp = e.ClockPositionId is not null ? cps.GetValueOrDefault(e.ClockPositionId) : null;
            var ev = cp?.EventId is not null ? events.GetValueOrDefault(cp.EventId) : null;
            var posType = cp?.PositionType ?? e.ClockPositionType ?? "";
            bool isSpotBreak = posType == "spot_break" || ev?.EventType == "spot_break";
            views.Add(new EntryView
            {
                Entry = e,
                PositionType = posType,
                Notes = cp?.Notes ?? "",
                OffsetSeconds = cp?.OffsetSeconds ?? 0,
                IsBreak = cp?.IsBreak ?? false,
                BreakDurationMs = cp is { BreakDurationMs: > 0 } ? cp.BreakDurationMs : ev?.DurationMs ?? 0,
                HardSync = cp?.HardSync ?? false,
                EventStartsAtSeconds = ev is not null && isSpotBreak ? ev.StartsAtSeconds : null,
                EventTitle = ev?.Title ?? "",
                EventSync = ev?.SyncStyle ?? "",
                EventEnd = ev?.EndStyle ?? "",
                EventId = ev?.EventId ?? "",
                IsMusic = Engine.IsMusicEntry(e, cats) || (e.Category is null && string.IsNullOrEmpty(e.ClockPositionType) && e.ClockPositionId is not null),
            });
        }
        return new LogView { Log = log, Categories = cats, Entries = views };
    }

    public void DeleteLog(Tenant t, string logId)
    {
        using var c = _db.Open();
        var log = ScopedLog(c, t, logId);
        using var tx = c.BeginTransaction();
        var songIds = Db.Rows(c, "SELECT DISTINCT song_id FROM schedule_entries WHERE log_id = @l AND song_id IS NOT NULL", new { l = log.Id }, tx).Select(r => r[0]!.ToString()).ToList();
        Db.Execute(c, "DELETE FROM schedule_entries WHERE log_id = @l", new { l = log.Id }, tx);
        Db.Execute(c, "DELETE FROM schedule_logs WHERE id = @l", new { l = log.Id }, tx);
        Engine.RecomputeSongHistory(c, songIds, tx: tx);
        tx.Commit();
    }

    /// <summary>Categories that have scheduled entries in the date range (for the Unschedule panel).</summary>
    public List<Category> ScheduledCategories(Tenant t, DateOnly start, DateOnly end)
    {
        using var c = _db.Open();
        var logIds = Db.Rows(c, "SELECT id FROM schedule_logs WHERE station_id = @s AND schedule_date >= @a AND schedule_date <= @b",
            new { s = t.StationId, a = Db.FormatDate(start), b = Db.FormatDate(end) }).Select(r => r[0]!.ToString()!).ToList();
        if (logIds.Count == 0) return new();
        var catIds = new HashSet<string>();
        foreach (var chunk in logIds.Chunk(500))
        {
            using var cmd = Db.Cmd(c, "");
            cmd.CommandText = $"SELECT DISTINCT category_id FROM schedule_entries WHERE log_id IN ({Db.InList(cmd, chunk)}) AND category_id IS NOT NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read()) catIds.Add(r.GetString(0));
        }
        return Db.QueryIn<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND id IN ({IN})", catIds, new { g = t.GroupId }).OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
    }

    // ── Clock selection from the week grid ────────────────────────────────────

    /// <summary>(main clock id, {hour: clock id}) from the week grid that applies to the date: the one assigned to it (shortest range wins) or else the default non-holiday grid;
    /// falls back to the station's first clock. The main clock is the day's most common one.</summary>
    public (string? MainClockId, Dictionary<int, string> HourMap) ClockMapForDate(Tenant t, DateOnly d)
    {
        using var c = _db.Open();
        return ClockMapForDate(c, t, d);
    }

    public static (string?, Dictionary<int, string>) ClockMapForDate(SqliteConnection c, Tenant t, DateOnly d)
    {
        var p = ClockPlanForDate(c, t, d);
        return (p.MainClockId, p.HourMap);
    }

    /// <summary>What a date's clocks are decided by: the main clock, the hour map, the grid used (null when the station has no usable grid) and the sentence for the result
    /// ("" when the default grid was used in the ordinary way).</summary>
    public sealed record ClockPlan(string? MainClockId, Dictionary<int, string> HourMap, GridChoice Choice);

    /// <summary>The week grid for a date: gridIdOverride (a one-off choice of the person generating) if given, else the assignment that covers the date, else the default non-holiday grid.
    /// A chosen grid with no usable clock falls back to the default grid, and that to the station's first clock.</summary>
    public static GridChoice GridFor(SqliteConnection c, Tenant t, DateOnly d, string? gridIdOverride = null)
    {
        var def = Db.QueryOne<WeekGrid>(c, "SELECT * FROM week_grids WHERE station_id = @s AND is_default = 1 AND is_holiday = 0 LIMIT 1", new { s = t.StationId });
        WeekGrid? want = null; GridAssignment? asg = null;
        bool over = !string.IsNullOrEmpty(gridIdOverride);
        if (over) want = Db.QueryOne<WeekGrid>(c, "SELECT * FROM week_grids WHERE id = @id AND station_id = @s", new { id = gridIdOverride, s = t.StationId }) ?? throw new NotFoundException("Grid not found");
        else
        {
            asg = GridAssignments.Resolve(Db.Query<GridAssignment>(c, "SELECT * FROM grid_assignments WHERE station_id = @s", new { s = t.StationId }), d);
            if (asg is not null) want = Db.QueryOne<WeekGrid>(c, "SELECT * FROM week_grids WHERE id = @id AND station_id = @s", new { id = asg.GridId, s = t.StationId });
        }
        if (want is null || (def is not null && want.Id == def.Id && !over)) return new GridChoice(def, want is null ? null : asg, false);   // the default grid assigned to a date: the date check says so, the generate message does not
        if (HourMapOf(c, t, want, d).Count > 0) return new GridChoice(want, asg, over);
        return new GridChoice(def, null, false, want.Name);
    }

    public static ClockPlan ClockPlanForDate(SqliteConnection c, Tenant t, DateOnly d, string? gridIdOverride = null)
    {
        var choice = GridFor(c, t, d, gridIdOverride);
        if (choice.Grid is not null)
        {
            var hourMap = HourMapOf(c, t, choice.Grid, d);
            if (hourMap.Count > 0)
            {
                var main = hourMap.Values.GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => hourMap.First(kv => kv.Value == g.Key).Key).First().Key;
                return new ClockPlan(main, hourMap, choice);
            }
        }
        var clock = Db.QueryOne<Clock>(c, "SELECT * FROM clocks WHERE station_id = @s ORDER BY rowid LIMIT 1", new { s = t.StationId });
        return new ClockPlan(clock?.Id, new Dictionary<int, string>(), new GridChoice(null, null, false));
    }

    /// <summary>The grid's clock for each hour of the date's weekday, leaving out empty hours and clocks the station does not have.</summary>
    private static Dictionary<int, string> HourMapOf(SqliteConnection c, Tenant t, WeekGrid grid, DateOnly d)
    {
        var hourMap = new Dictionary<int, string>();
        if (grid.Slots.Count != 168) return hourMap;
        int dayIdx = RuleChecks.Weekday(d.ToDateTime(TimeOnly.MinValue));
        for (int h = 0; h < 24; h++)
        {
            var cid = grid.Slots[dayIdx * 24 + h];
            if (!string.IsNullOrEmpty(cid)) hourMap[h] = cid;
        }
        if (hourMap.Count == 0) return hourMap;
        var known = Db.QueryIn<Clock>(c, "SELECT id FROM clocks WHERE station_id = @s AND id IN ({IN})", hourMap.Values.Distinct(), new { s = t.StationId }).Select(x => x.Id).ToHashSet();
        return hourMap.Where(kv => known.Contains(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    // ── Generation ────────────────────────────────────────────────────────────

    public sealed class GenerateRequest
    {
        public DateOnly ScheduleDate { get; set; }
        public TimeOnly StartTime { get; set; } = new(0, 0);
        public DateOnly? EndDate { get; set; }
        public TimeOnly EndTime { get; set; } = new(23, 59);
        public string ClockId { get; set; } = "";
        /// <summary>A one-off choice of week grid for every day of this run (empty = automatic: the grid assigned to each date, else the default). A ClockId, when given, still wins.</summary>
        public string GridId { get; set; } = "";
        /// <summary>Only create a log for a day that has none: a day that already has one is skipped and never extended or re-exported (used by automatic scheduling).</summary>
        public bool CreateOnly { get; set; }
        /// <summary>After generating, fill every position the rules left empty with the song that fits best (fewest broken rules), before exporting.</summary>
        public bool FillBestFit { get; set; }
    }

    public sealed class DayResult
    {
        public DateOnly Date { get; init; }
        public string Status { get; init; } = "";   // created | skipped | error
        public string? LogId { get; init; }
        public string Message { get; init; } = "";
        public string? Error { get; init; }
        public List<(string Time, string Title, string Artist, string Category)> Songs { get; init; } = new();
        public List<ExportOutcome> Exports { get; init; } = new();
        /// <summary>Music positions of the log that no song could be found for.</summary>
        public int Unscheduled { get; init; }
        /// <summary>Positions filled by best fit, and how many of those still break a rule.</summary>
        public int BestFit { get; init; }
        public int BestFitBroken { get; init; }
        /// <summary>The rules audit's verdict on the finished day (null if the audit itself failed, which never fails the day).</summary>
        public AuditSummary? Audit { get; init; }
    }

    public sealed record ExportOutcome(string Format, bool Ok, string FileName, string? Error);

    /// <summary>Generate one day at a time. Each finished day is reported through onDay.</summary>
    public async Task<List<DayResult>> GenerateAsync(Tenant t, GenerateRequest req, Action<DayResult>? onDay, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        StationService.RequireLicensed(_db, t.StationId);
        var end = req.EndDate ?? req.ScheduleDate;
        if (end < req.ScheduleDate) throw new DomainException("End date must be on or after the start date");
        if (!string.IsNullOrEmpty(req.ClockId))
        {
            using var c0 = _db.Open();
            if (Db.Scalar(c0, "SELECT 1 FROM clocks WHERE id = @id AND station_id = @s", new { id = req.ClockId, s = t.StationId }) is null)
                throw new NotFoundException("Clock not found");
        }
        if (!string.IsNullOrEmpty(req.GridId))
        {
            using var c1 = _db.Open();
            if (Db.Scalar(c1, "SELECT 1 FROM week_grids WHERE id = @id AND station_id = @s", new { id = req.GridId, s = t.StationId }) is null)
                throw new NotFoundException("Grid not found");
        }
        var rangeStart = req.ScheduleDate.ToDateTime(req.StartTime);
        var rangeEnd = end.ToDateTime(req.EndTime).AddMinutes(1);   // end time covers its whole minute; the engine's end is exclusive
        int total = end.DayNumber - req.ScheduleDate.DayNumber + 1;
        var results = new List<DayResult>();
        int done = 0;
        for (var d = req.ScheduleDate; d <= end; d = d.AddDays(1))
        {
            ct.ThrowIfCancellationRequested();
            var day = d;
            var result = await Task.Run(() => GenerateOneDay(t, day, req.ClockId, rangeStart, rangeEnd, req.CreateOnly, req.FillBestFit, req.GridId), ct);
            results.Add(result);
            done++;
            onDay?.Invoke(result);
            progress?.Report((done, total));
        }
        return results;
    }

    private DayResult GenerateOneDay(Tenant t, DateOnly d, string clockIdOverride, DateTime rangeStart, DateTime rangeEnd, bool createOnly = false, bool fillBestFit = false, string? gridId = null)
    {
        try
        {
            if (createOnly)
            {
                // looked at again right before generating: a log that appeared since the caller last looked is a person's, and is left alone
                using var cc = _db.Open();
                if (Db.Scalar(cc, "SELECT 1 FROM schedule_logs WHERE station_id = @s AND schedule_date = @d", new { s = t.StationId, d = Db.FormatDate(d) }) is not null)
                    return new DayResult { Date = d, Status = "skipped", Message = "already scheduled" };
            }
            string? clockId; Dictionary<int, string> hourMap; var gridNote = "";
            if (!string.IsNullOrEmpty(clockIdOverride)) { clockId = clockIdOverride; hourMap = new(); }
            else
            {
                using var c = _db.Open();
                Schema.EnsureScheduleLogUniqueIndex(c);
                var plan = ClockPlanForDate(c, t, d, gridId);
                (clockId, hourMap, gridNote) = (plan.MainClockId, plan.HourMap, plan.Choice.Note);
            }
            if (clockId is null)
                return new DayResult { Date = d, Status = "error", Error = "No clocks exist — create a Format Clock first" };
            var (log, info) = Engine.GenerateDay(_db, t, d, clockId, rangeStart, rangeEnd, hourMap);
            if (info.Status == "skipped" || (createOnly && info.Status == "extended"))
                return new DayResult { Date = d, Status = "skipped", LogId = log?.Id, Message = info.Message };   // an existing log is never exported here
            int bestFit = 0, bestFitBroken = 0;
            if (fillBestFit) { try { (bestFit, bestFitBroken) = FillBestFit(t, log!.Id); } catch { /* the log is made: leave any gaps and still export it */ } }
            var exports = AutoExport(t, log!.Id);
            var songs = new List<(string, string, string, string)>();
            var view = GetLog(t, log.Id);
            foreach (var ev in view.Entries.Where(x => x.Entry.SongId is not null))
            {
                var e = ev.Entry;
                songs.Add((e.ScheduledTime?.ToString("HH:mm") ?? "", e.Song?.Title ?? "", e.Song?.Artist?.Name ?? "", e.Category?.ShortCode ?? ""));
            }
            int empty = view.Entries.Count(x => x.Entry.SongId is null && x.IsMusic);
            AuditSummary? audit = null;
            try   // advisory: whatever goes wrong in the audit, the day is made and exported
            {
                using var ac = _db.Open();
                audit = Scheduler.Audit.TrySummary(ac, t, ScopedLog(ac, t, log.Id), (rangeStart, rangeEnd), line => System.Diagnostics.Trace.TraceWarning(line));
            }
            catch (Exception ae) { System.Diagnostics.Trace.TraceWarning("Rules audit failed: " + ae.Message); }
            return new DayResult { Date = d, Status = "created", LogId = log.Id, Message = gridNote.Length > 0 ? info.Message + " " + gridNote : info.Message, Songs = songs, Exports = exports, Unscheduled = empty, BestFit = bestFit, BestFitBroken = bestFitBroken, Audit = audit };
        }
        catch (DomainException e) { return new DayResult { Date = d, Status = "error", Error = e.Message }; }
        catch (Exception e) { return new DayResult { Date = d, Status = "error", Error = "Schedule generation failed: " + e.Message }; }
    }

    // ── Entry edits ───────────────────────────────────────────────────────────

    private static Song ValidateManualSong(SqliteConnection c, Tenant t, ScheduleEntry entry, string songId, SqliteTransaction? tx)
    {
        var song = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId }, tx) ?? throw new NotFoundException("Song not found");
        if (!song.IsActive || song.IsHoldback) throw new DomainException("Song is inactive or held back");
        var cats = Db.QueryIn<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND id IN ({IN})", new[] { entry.CategoryId ?? "", song.CategoryId }.Where(x => x.Length > 0), new { g = t.GroupId }, tx).ToDictionary(x => x.Id);
        if (!Engine.IsMusicEntry(entry, cats)) throw new DomainException("Only music slots can take a song by hand");
        return song;
    }

    public void ReplaceEntry(Tenant t, string logId, string entryId, string songId)
    {
        StationService.RequireLicensed(_db, t.StationId);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var entry = ScopedEntry(c, t, logId, entryId);
        if (songId != entry.SongId) ValidateManualSong(c, t, entry, songId, tx);
        else if (Db.Scalar(c, "SELECT 1 FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId }, tx) is null) throw new NotFoundException("Song not found");
        var oldSongId = entry.SongId;
        entry.SongId = songId; entry.WasManual = true; entry.RotationScore = null; entry.RuleViolations = new JsonArray(); if (songId != oldSongId) entry.ClearAir();
        Db.Update(c, entry, tx);
        if (oldSongId is not null && oldSongId != songId) Engine.RecomputeSongHistory(c, new[] { oldSongId }, tx: tx);
        Engine.RecomputeSongHistory(c, new[] { songId }, keepLaterLast: true, tx: tx);
        tx.Commit();
    }

    public void SetLocked(Tenant t, string logId, string entryId, bool locked)
    {
        StationService.RequireLicensed(_db, t.StationId);
        using var c = _db.Open();
        var entry = ScopedEntry(c, t, logId, entryId);
        entry.IsLocked = locked;
        Db.Update(c, entry);
    }

    public string UnscheduleEntry(Tenant t, string logId, string entryId)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var entry = ScopedEntry(c, t, logId, entryId);
        if (entry.SongId is null) throw new DomainException("Entry has no song to unschedule");
        var songId = entry.SongId;
        entry.SongId = null; entry.WasManual = false; entry.RotationScore = null; entry.RuleViolations = new JsonArray(); entry.ClearAir();
        Db.Update(c, entry, tx);
        Engine.RecomputeSongHistory(c, new[] { songId }, tx: tx);
        tx.Commit();
        return songId;
    }

    private static List<ScheduleEntry> MusicEntriesIn(SqliteConnection c, Tenant t, List<string> logIds, DateTime? start, DateTime? end, HashSet<string>? categoryIds, SqliteTransaction? tx)
    {
        if (logIds.Count == 0) return new();
        var rows = Db.QueryIn<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id IN ({IN}) AND song_id IS NOT NULL", logIds, tx: tx);
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }, tx).ToDictionary(x => x.Id);
        var outList = new List<ScheduleEntry>();
        foreach (var e in rows)
        {
            if (!Engine.IsMusicEntry(e, cats)) continue;
            if (start is not null || end is not null)
            {
                if (e.ScheduledTime is null) continue;
                if (start is not null && e.ScheduledTime < start) continue;
                if (end is not null && e.ScheduledTime > end) continue;
            }
            if (categoryIds is not null && (e.CategoryId is null || !categoryIds.Contains(e.CategoryId))) continue;
            outList.Add(e);
        }
        return outList;
    }

    /// <summary>Clear music (never spots, liners or notes) from one log, optionally in a time window / category set.</summary>
    public int UnscheduleMusic(Tenant t, string logId, DateTime? start = null, DateTime? end = null, IEnumerable<string>? categoryIds = null)
        => UnscheduleMusicDays(t, logId, start, end, categoryIds).Cleared;

    /// <summary>As <see cref="UnscheduleMusic"/>, and reports the days cleared: this day plus every later one (the window and categories apply to this day;
    /// the later days get the categories fully, or are removed completely when no categories are named).</summary>
    public (int Cleared, List<DateOnly> Days) UnscheduleMusicDays(Tenant t, string logId, DateTime? start = null, DateTime? end = null, IEnumerable<string>? categoryIds = null)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var log = ScopedLog(c, t, logId);
        var catSet = categoryIds?.ToHashSet();
        if (catSet is { Count: 0 }) catSet = null;
        var entries = MusicEntriesIn(c, t, new List<string> { logId }, start, end, catSet, tx);
        var songIds = entries.Select(e => e.SongId!).Distinct().ToList();   // before the ids are cleared
        foreach (var e in entries)
        {
            e.SongId = null; e.WasManual = false; e.RotationScore = null; e.RuleViolations = new JsonArray(); e.ClearAir();
            Db.Update(c, e, tx);
        }
        var later = CascadeLater(c, tx, t, log.ScheduleDate, catSet, songIds);
        Engine.RecomputeSongHistory(c, songIds.Distinct().ToList(), tx: tx);
        tx.Commit();
        return (entries.Count, new List<DateOnly> { log.ScheduleDate }.Concat(later).ToList());
    }

    public sealed record ClearedSong(string Title, string Artist, string Time, string Date);

    /// <summary>The station's logs dated on or after <paramref name="from"/>, oldest first.</summary>
    public List<ScheduleLog> LogsFrom(Tenant t, DateOnly from) => ListLogs(t).Where(l => l.ScheduleDate >= from).OrderBy(l => l.ScheduleDate).ToList();

    /// <summary>Unschedule a day and every day after it: a schedule is a run of days, so a day in the middle is never taken out alone (the next day's rotation was built on it).
    /// The newest day goes first, so a failure part-way still leaves an unbroken run. With <paramref name="categoryIds"/> only those categories are cleared and the logs stay;
    /// otherwise each log is removed completely. Returns the dates that were done.</summary>
    public List<DateOnly> UnscheduleFrom(Tenant t, DateOnly from, IEnumerable<string>? categoryIds = null, bool wholeDay = true, bool delete = false)
    {
        var done = new List<DateOnly>();
        var cats = categoryIds?.ToList();
        foreach (var l in LogsFrom(t, from).OrderByDescending(x => x.ScheduleDate))
        {
            if (delete) DeleteLog(t, l.Id);
            else UnscheduleRange(t, l.ScheduleDate.ToDateTime(new TimeOnly(0, 0, 0)), l.ScheduleDate.ToDateTime(new TimeOnly(23, 59, 59)), cats, wholeDay);
            done.Add(l.ScheduleDate);
        }
        return done;
    }

    /// <summary>Clear music across a datetime range for the station; logs left with no songs are deleted.
    /// With wholeDay (and a range that covers each day completely) the logs are removed outright, spots and notes included,
    /// and the history of every song in them is recomputed: as if the day had never been generated.</summary>
    public (int Cleared, List<ClearedSong> Songs, List<DateOnly> Days) UnscheduleRange(Tenant t, DateTime start, DateTime end, IEnumerable<string>? categoryIds = null, bool wholeDay = false)
    {
        if (end < start) throw new DomainException("End must be on or after start");
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var logs = Db.Query<ScheduleLog>(c, "SELECT * FROM schedule_logs WHERE station_id = @s AND schedule_date >= @a AND schedule_date <= @b",
            new { s = t.StationId, a = Db.FormatDate(DateOnly.FromDateTime(start)), b = Db.FormatDate(DateOnly.FromDateTime(end)) }, tx);
        var catSet = categoryIds?.ToHashSet();
        if (catSet is { Count: 0 }) catSet = null;
        var entries = MusicEntriesIn(c, t, logs.Select(l => l.Id).ToList(), start, end, catSet, tx);
        var songIds = entries.Select(e => e.SongId!).Distinct().ToList();
        var songs = songIds.Count == 0 ? new Dictionary<string, Song>() : Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", songIds, tx: tx).ToDictionary(s => s.Id);
        var artists = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }, tx).ToDictionary(a => a.Id);
        var cleared = new List<ClearedSong>();
        foreach (var e in entries)
        {
            if (songs.TryGetValue(e.SongId!, out var s))
                cleared.Add(new ClearedSong(s.Title, artists.GetValueOrDefault(s.ArtistId)?.Name ?? "", e.ScheduledTime?.ToString("HH:mm") ?? "", e.ScheduledTime?.ToString("yyyy-MM-dd") ?? ""));
            e.SongId = null; e.WasManual = false; e.RotationScore = null; e.RuleViolations = new JsonArray(); e.ClearAir();
            Db.Update(c, e, tx);
        }
        // whole-day removal is only ever for every category: with a category list the logs, and the other categories' songs, stay
        bool covers = wholeDay && catSet is null && start.TimeOfDay == TimeSpan.Zero && end.TimeOfDay >= new TimeSpan(23, 59, 0);
        var historySongs = songIds.ToList();
        foreach (var log in logs)
        {
            if (covers)
                historySongs.AddRange(Db.Rows(c, "SELECT DISTINCT song_id FROM schedule_entries WHERE log_id = @l AND song_id IS NOT NULL", new { l = log.Id }, tx).Select(r => r[0]!.ToString()!));
            var remaining = covers ? 0 : Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries WHERE log_id = @l AND song_id IS NOT NULL", new { l = log.Id }, tx);
            if (remaining == 0)
            {
                Db.Execute(c, "DELETE FROM schedule_entries WHERE log_id = @l", new { l = log.Id }, tx);
                Db.Execute(c, "DELETE FROM schedule_logs WHERE id = @l", new { l = log.Id }, tx);
            }
        }
        // every later day goes too, whatever the chosen range: the chosen categories fully (no categories: the logs completely)
        var later = CascadeLater(c, tx, t, DateOnly.FromDateTime(end), catSet, historySongs);
        Engine.RecomputeSongHistory(c, historySongs.Distinct().ToList(), tx: tx);
        tx.Commit();
        return (entries.Count, cleared, logs.Select(l => l.ScheduleDate).Concat(later).Distinct().OrderBy(d => d).ToList());
    }

    /// <summary>For every empty music position, in order, take the best song that breaks NO hard rule (the fewest soft rules, then the best rotation
    /// score). A hard rule is never broken: when no song passes, the slot stays empty. First-pass slots only have a song's own daypart and max-plays limits, so best fit may fill them too.
    /// One context is built for the whole log and each fill is added to its history, so the next sees it and the cost does not grow with the
    /// number of empty slots. Returns how many were filled; the second number is always 0 (nothing placed here breaks a hard rule).</summary>
    public (int Filled, int Broken) FillBestFit(Tenant t, string logId)
    {
        StationService.RequireLicensed(_db, t.StationId);
        var plan = new List<(string EntryId, Song Song, double Score, List<Violation> Violations)>();
        using (var c = _db.Open())
        {
            var log = ScopedLog(c, t, logId);
            var view = BuildView(c, t, log);
            var ctx = Engine.BuildLogContext(c, t, log);
            foreach (var ev in view.Entries.OrderBy(x => x.Entry.Position))
            {
                var e = ev.Entry;
                if (e.SongId is not null || !ev.IsMusic || string.IsNullOrEmpty(e.CategoryId)) continue;
                var cat = ctx.Cats.GetValueOrDefault(e.CategoryId);
                var when = e.ScheduledTime ?? log.ScheduleDate.ToDateTime(TimeOnly.MinValue).AddHours(e.Hour);
                var best = Engine.EvaluateEntry(ctx, e)
                    .Where(x => x.Violations.All(v => !v.IsHard))
                    .OrderBy(x => x.Violations.Count).ThenByDescending(x => x.Score)
                    .FirstOrDefault();       // EvaluateEntry already includes what the song after the slot would newly break
                if (best is null) continue;
                ctx.Hist.Add(when, e.Position, best.Song, e.CategoryId, ctx.AdjRulesFor(e));
                plan.Add((e.Id, best.Song, best.Score, best.Violations));
            }
        }
        if (plan.Count == 0) return (0, 0);
        using (var c = _db.Open())
        using (var tx = c.BeginTransaction())
        {
            foreach (var p in plan)
            {
                var entry = ScopedEntry(c, t, logId, p.EntryId);
                if (entry.SongId is not null) continue;
                entry.SongId = p.Song.Id; entry.WasManual = false; entry.RotationScore = RuleChecks.ScoreString(p.Score);
                entry.RuleViolations = new JsonArray(p.Violations.Select(v => (JsonNode)v.ToJson()).ToArray());
                Db.Update(c, entry, tx);
            }
            Engine.RecomputeSongHistory(c, plan.Select(p => p.Song.Id).Distinct().ToList(), keepLaterLast: true, tx: tx);
            tx.Commit();
        }
        return (plan.Count, 0);
    }

    /// <summary>Fill every empty music slot in the log.</summary>
    public (int Filled, List<ExportOutcome> Exports) ScheduleMusic(Tenant t, string logId)
    {
        StationService.RequireLicensed(_db, t.StationId);
        ScheduleLog log;
        using (var c = _db.Open()) log = ScopedLog(c, t, logId);
        var filled = Engine.FillMusicSlots(_db, t, log);
        return (filled, AutoExport(t, logId));
    }

    /// <summary>Save a new entry order (full ordered id list). Times and hours stay as they were.</summary>
    public void Reorder(Tenant t, string logId, IReadOnlyList<string> entryIds)
    {
        StationService.RequireLicensed(_db, t.StationId);
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        ScopedLog(c, t, logId);
        var existing = Db.Rows(c, "SELECT id FROM schedule_entries WHERE log_id = @l", new { l = logId }, tx).Select(r => r[0]!.ToString()!).ToHashSet();
        for (int pos = 0; pos < entryIds.Count; pos++)
            if (existing.Contains(entryIds[pos]))
                Db.Execute(c, "UPDATE schedule_entries SET position = @p WHERE id = @id", new { p = pos, id = entryIds[pos] }, tx);
        tx.Commit();
    }

    // ── Candidates / diagnosis ────────────────────────────────────────────────

    public sealed class Candidate
    {
        public Song Song { get; init; } = null!;
        public double RotationScore { get; init; }
        public DateTime? LastScheduledAt { get; init; }
        public List<Violation> Violations { get; init; } = new();
        public bool PassesHard => Violations.All(v => !v.IsHard);
        public bool PassesAll => Violations.Count == 0;
    }

    /// <summary>Ranked candidates for a music position, evaluated as the engine would.</summary>
    public List<Candidate> Candidates(Tenant t, string logId, string entryId)
    {
        using var c = _db.Open();
        var entry = ScopedEntry(c, t, logId, entryId);
        var log = ScopedLog(c, t, logId);
        var ctx = Engine.BuildLogContext(c, t, log, excludeEntryId: entry.Id);
        var evaluated = Engine.EvaluateEntry(ctx, entry);
        var artists = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id);
        var list = new List<Candidate>();
        foreach (var ev in evaluated)
        {
            ev.Song.Artist = artists.GetValueOrDefault(ev.Song.ArtistId);
            list.Add(new Candidate
            {
                Song = ev.Song, RotationScore = ev.Score, Violations = ev.Violations,
                LastScheduledAt = ctx.StationLast.TryGetValue(ev.Song.Id, out var last) ? last : null,
            });
        }
        return list.OrderBy(x => x.PassesHard ? 0 : 1).ThenByDescending(x => x.RotationScore).ToList();
    }

    // ── Rules audit / why this song ───────────────────────────────────────────

    /// <summary>The full audit of one day (the report a scheduler can save and send).</summary>
    public AuditReport AuditLog(Tenant t, string logId)
    {
        using var c = _db.Open();
        return Scheduler.Audit.Build(c, t, ScopedLog(c, t, logId));
    }

    /// <summary>The one-line verdict on a day, for the badge. Null when the audit fails (it never throws into the caller).</summary>
    public AuditSummary? AuditSummaryOf(Tenant t, string logId)
    {
        try
        {
            using var c = _db.Open();
            return Scheduler.Audit.TrySummary(c, t, ScopedLog(c, t, logId), null, line => System.Diagnostics.Trace.TraceWarning(line));
        }
        catch (Exception e) { System.Diagnostics.Trace.TraceWarning("Rules audit failed: " + e.Message); return null; }
    }

    public ExplainResult ExplainEntry(Tenant t, string logId, string entryId)
    {
        using var c = _db.Open();
        var entry = ScopedEntry(c, t, logId, entryId);
        var log = ScopedLog(c, t, logId);
        var artists = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id);
        return Scheduler.Audit.Explain(c, t, log, entry, s => artists.TryGetValue(s.ArtistId, out var a) ? a.Name : null);
    }

    /// <summary>The clocks a log was built from: the log's own clock, and for each entry the clock its position belongs to (hours can run different clocks).</summary>
    public (Dictionary<string, string> NameById, Dictionary<string, string> ClockByEntryId, string? MainClockId) LogClocks(Tenant t, string logId)
    {
        using var c = _db.Open();
        var log = ScopedLog(c, t, logId);
        var names = new Dictionary<string, string>(); var byEntry = new Dictionary<string, string>();
        foreach (var r in Db.Rows(c, "SELECT e.id, cp.clock_id, k.name FROM schedule_entries e JOIN clock_positions cp ON cp.id = e.clock_position_id JOIN clocks k ON k.id = cp.clock_id WHERE e.log_id = @l AND k.station_id = @s", new { l = logId, s = t.StationId }))
        { var cid = r[1]!.ToString()!; byEntry[r[0]!.ToString()!] = cid; names[cid] = r[2]?.ToString() ?? ""; }
        if (!string.IsNullOrEmpty(log.ClockId) && !names.ContainsKey(log.ClockId))
            if (Db.Scalar(c, "SELECT name FROM clocks WHERE id = @id AND station_id = @s", new { id = log.ClockId, s = t.StationId }) is string n) names[log.ClockId] = n;
        return (names, byEntry, log.ClockId);
    }

    public sealed record UnscheduledPosition(string Id, int Position, int Hour, string ScheduledTime, string CategoryCode, string CategoryName, string Reason);

    /// <summary>Empty music positions in the log, each with a diagnosed reason.</summary>
    public List<UnscheduledPosition> Unscheduled(Tenant t, string logId)
    {
        using var c = _db.Open();
        var log = ScopedLog(c, t, logId);
        var view = BuildView(c, t, log);
        Engine.Context? ctx = null;
        var result = new List<UnscheduledPosition>();
        foreach (var ev in view.Entries.OrderBy(x => x.Entry.Position))
        {
            var e = ev.Entry;
            if (e.SongId is not null || !ev.IsMusic) continue;
            ctx ??= Engine.BuildLogContext(c, t, log);
            var reason = Diagnose(ctx, e);
            result.Add(new UnscheduledPosition(e.Id, e.Position, e.Hour, e.ScheduledTime?.ToString("HH:mm") ?? "", e.Category?.ShortCode ?? "", e.Category?.Name ?? "", reason));
        }
        return result;
    }

    private static readonly Dictionary<string, string> ReasonLabels = new()
    {
        ["title_separation"] = "rest period not met", ["artist_separation"] = "artist played too recently", ["daypart"] = "daypart restrictions",
        ["daypart_restriction"] = "daypart restrictions", ["max_plays_per_day"] = "max plays per day reached", ["run_limit"] = "run-limit reached",
        ["gender"] = "gender rule conflict", ["tempo"] = "tempo rule conflict", ["energy"] = "energy rule conflict", ["sound_code"] = "sound-code rule conflict",
        ["keyword"] = "keyword rule conflict", ["keyword_separation"] = "keyword rule conflict", ["yesterday_hour"] = "played same hour yesterday",
        ["value_run"] = "too many of the same kind in a row", ["no_segue"] = "may not follow or precede the song next to it", ["value_sep"] = "too close to another song with the same value", ["value_per_hour"] = "too many of its kind this hour",
        ["yesterday_window"] = "played about this time yesterday or tomorrow", ["artist_yesterday"] = "artist played about this time yesterday or tomorrow",
    };

    private static string Diagnose(Engine.Context ctx, ScheduleEntry entry)
    {
        if (string.IsNullOrEmpty(entry.CategoryId)) return "No category assigned to this position";
        var evaluated = Engine.EvaluateEntry(ctx, entry);
        if (evaluated.Count == 0) return "No active songs in this category";
        var counts = new Dictionary<string, int>();
        int passes = 0;
        foreach (var ev in evaluated)
        {
            var hard = ev.Violations.Where(v => v.IsHard).ToList();
            if (hard.Count == 0) passes++;
            else foreach (var v in hard) counts[v.RuleName] = counts.GetValueOrDefault(v.RuleName) + 1;
        }
        if (passes > 0) return $"{passes} of {evaluated.Count} songs eligible (scheduling logic excluded them)";
        if (counts.Count == 0) return $"All {evaluated.Count} songs failed checks (reason unknown)";
        return string.Join("; ", counts.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value}/{evaluated.Count} songs: {ReasonLabels.GetValueOrDefault(kv.Key.Split(':')[0], kv.Key.Split(':')[0].Replace('_', ' '))}"));
    }

    public sealed record GridPlay(DateTime ScheduledTime, DateOnly LogDate, string Station);

    /// <summary>Recent past plays and upcoming appearances of a song in the station's logs.</summary>
    public (List<GridPlay> Past, List<GridPlay> Future) SongScheduleGrid(Tenant t, string songId)
    {
        using var c = _db.Open();
        var rows = Db.Rows(c, "SELECT COALESCE(e.played_at, e.scheduled_time), l.schedule_date, l.station_name FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id = @song AND e.scheduled_time IS NOT NULL AND COALESCE(e.air_status, '') <> 'missed' ORDER BY COALESCE(e.played_at, e.scheduled_time) DESC LIMIT 40",
            new { s = t.StationId, song = songId });
        rows.AddRange(Db.Rows(c, "SELECT played_at, played_at, 'unscheduled play' FROM air_extras WHERE station_id = @s AND song_id = @song ORDER BY played_at DESC LIMIT 40", new { s = t.StationId, song = songId }));
        rows = rows.OrderByDescending(r => Db.ParseDateTime(r[0])).ToList();
        var now = DateTime.Now;
        var past = new List<GridPlay>(); var future = new List<GridPlay>();
        foreach (var r in rows)
        {
            var st = Db.ParseDateTime(r[0]);
            if (st is null) continue;
            var item = new GridPlay(st.Value, Db.ParseDate(r[1]) ?? default, r[2]?.ToString() ?? "");
            if (st <= now) past.Add(item); else future.Add(item);
        }
        future.Reverse();
        return (past.Take(12).ToList(), future.Take(8).ToList());
    }

    /// <summary>Scheduled plays of the artist's OTHER songs on this station (for the candidate map:
    /// "when did this artist last play"). Same window as SongScheduleGrid.</summary>
    public (List<GridPlay> Past, List<GridPlay> Future) ArtistScheduleGrid(Tenant t, string artistId, string? excludeSongId)
    {
        using var c = _db.Open();
        var rows = Db.Rows(c, "SELECT COALESCE(e.played_at, e.scheduled_time), l.schedule_date, l.station_name FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id JOIN songs s ON s.id = e.song_id WHERE l.station_id = @st AND s.artist_id = @a AND e.song_id != @x AND e.scheduled_time IS NOT NULL AND COALESCE(e.air_status, '') <> 'missed' ORDER BY COALESCE(e.played_at, e.scheduled_time) DESC LIMIT 80",
            new { st = t.StationId, a = artistId, x = excludeSongId ?? "" });
        rows.AddRange(Db.Rows(c, "SELECT x.played_at, x.played_at, 'unscheduled play' FROM air_extras x JOIN songs s ON s.id = x.song_id WHERE x.station_id = @st AND s.artist_id = @a AND x.song_id != @x ORDER BY x.played_at DESC LIMIT 80",
            new { st = t.StationId, a = artistId, x = excludeSongId ?? "" }));
        rows = rows.OrderByDescending(r => Db.ParseDateTime(r[0])).ToList();
        var now = DateTime.Now;
        var past = new List<GridPlay>(); var future = new List<GridPlay>();
        foreach (var r in rows)
        {
            var stp = Db.ParseDateTime(r[0]);
            if (stp is null) continue;
            var item = new GridPlay(stp.Value, Db.ParseDate(r[1]) ?? default, r[2]?.ToString() ?? "");
            if (stp <= now) past.Add(item); else future.Add(item);
        }
        future.Reverse();
        return (past.Take(24).ToList(), future.Take(16).ToList());
    }

    // ── Export ────────────────────────────────────────────────────────────────

    /// <summary>The Scott sync mark of a song or element from its own Sync choice (* soft, # hard, . reset the hour clock to this time) (a clock time sync is a line of its own with its own mark).</summary>
    private static string Mark(string? own) => own == "hard" ? "#" : own == "soft" ? "*" : own == "reset" ? "." : "";

    public static List<ExportEntry> BuildExportEntries(LogView view, bool includeBreaknotes = false, bool namelessBreaknotes = false, bool includeSpotBreaks = false)
    {
        var list = new List<ExportEntry>();
        foreach (var ev in view.Entries.OrderBy(x => x.Entry.Position))
        {
            var e = ev.Entry;
            if (e.Song is null)
            {
                // a FAAI position has no song: its breaknote goes into the FAAI log as a placeholder line
                if (includeBreaknotes && ev.PositionType == "timesync")
                    list.Add(new ExportEntry { ScheduledTime = e.ScheduledTime?.ToString("HH:mm:ss") ?? "", Position = e.Position, Hour = e.Hour, TimeMarker = true, HardMarker = ev.HardSync, TargetSeconds = Math.Max(0, ev.OffsetSeconds) });   // no target set on the clock line: 0m0s
                else if (includeBreaknotes && ev.PositionType == "faai" && (ev.EventTitle.Length > 0 || namelessBreaknotes))
                {
                    // one with no event chosen yet is still a line in the log, named plainly
                    list.Add(new ExportEntry { ScheduledTime = e.ScheduledTime?.ToString("HH:mm:ss") ?? "", Title = string.IsNullOrWhiteSpace(ev.EventTitle) ? "Breaknote" : ev.EventTitle.Trim(), CutId = ev.EventId, DurationSec = ev.BreakDurationMs / 1000, Position = e.Position, Hour = e.Hour, Breaknote = true, NamelessBreaknote = string.IsNullOrWhiteSpace(ev.EventTitle), SyncMark = Mark(ev.EventSync), Ending = ev.EventEnd });
                }
                else if (includeSpotBreaks && ev.PositionType == "spot_break")
                {
                    // where the break starts in the hour: the clock position's offset, else (a break that follows its element) the element's own start, else the top of the hour
                    var start = Math.Clamp(ev.OffsetSeconds > 0 ? ev.OffsetSeconds : ev.EventStartsAtSeconds ?? 0, 0, 3599);
                    list.Add(new ExportEntry { ScheduledTime = e.ScheduledTime is { } st ? st.Date.AddHours(e.Hour).AddSeconds(start).ToString("HH:mm:ss") : "", Title = ev.EventTitle, DurationSec = ev.BreakDurationMs / 1000, Position = e.Position, Hour = e.Hour, SpotBreak = true, StartSeconds = start, SyncMark = Mark(ev.EventSync), Ending = ev.EventEnd });
                }
                continue;
            }
            var cat = e.Category ?? e.Song.Category;
            list.Add(new ExportEntry
            {
                ScheduledTime = e.ScheduledTime?.ToString("HH:mm:ss") ?? "",
                CutId = e.Song.CutId ?? "", Title = e.Song.Title ?? "", Artist = e.Song.Artist?.Name ?? "",
                DurationSec = e.Song.DurationMs / 1000, CategoryCode = cat?.ShortCode ?? "", CategoryName = cat?.Name ?? "",
                Bpm = e.Song.Bpm > 0 ? e.Song.Bpm : null, Key = e.Song.Key ?? "", FilePath = e.Song.FilePath ?? "", Position = e.Position, Hour = e.Hour,
                SyncMark = Mark(e.Song.SyncStyle), IntroSec = (e.Song.IntroDurationMs ?? 0) / 1000, Year = e.Song.ReleaseYear, AutomationCategory = e.Song.AutomationCategory ?? "", Ending = e.Song.EndStyle ?? "",
            });
        }
        return list;
    }

    /// <summary>Every position of the log in order, for the printed copy: songs as in the exports, and the lines that have no song (spot breaks, news, liners, jingles,
    /// sweepers, promos, FAAI breaknotes, timesyncs, notes) with their label and planned length, and an unfilled music slot as "— unscheduled —" so the hole shows.</summary>
    public static List<ExportEntry> BuildPrintEntries(LogView view)
    {
        var list = new List<ExportEntry>();
        foreach (var ev in view.Entries.OrderBy(x => x.Entry.Position))
        {
            var e = ev.Entry;
            var time = e.ScheduledTime?.ToString("HH:mm:ss") ?? "";
            if (e.Song is not null)
            {
                var cat = e.Category ?? e.Song.Category;
                list.Add(new ExportEntry
                {
                    ScheduledTime = time, CutId = e.Song.CutId ?? "", Title = e.Song.Title ?? "", Artist = e.Song.Artist?.Name ?? "",
                    DurationSec = e.Song.DurationMs / 1000, CategoryCode = cat?.ShortCode ?? "", CategoryName = cat?.Name ?? "",
                    Bpm = e.Song.Bpm > 0 ? e.Song.Bpm : null, Key = e.Song.Key ?? "", FilePath = e.Song.FilePath ?? "", Position = e.Position, Hour = e.Hour, Ending = e.Song.EndStyle ?? "",
                });
                continue;
            }
            var ecat = e.Category;
            string Label(string fallback) => ev.EventTitle.Length > 0 ? ev.EventTitle : fallback;
            string kind, title;
            switch (ev.PositionType)
            {
                case "spot_break": kind = ExportKind.SpotBreak; title = ev.EventTitle.Length > 0 ? "Spot Break — " + ev.EventTitle : "Spot Break"; break;
                case "news": kind = ExportKind.News; title = Label("News"); break;
                case "liner": kind = ExportKind.Liner; title = Label("Liner"); break;
                case "jingle": kind = ExportKind.Jingle; title = Label("Jingle"); break;
                case "sweeper": kind = ExportKind.Sweeper; title = Label("Sweeper"); break;
                case "promo": kind = ExportKind.Promo; title = Label("Promo"); break;
                case "faai": kind = ExportKind.Faai; title = ev.EventTitle.Length > 0 ? ev.EventTitle : "Breaknote"; break;   // the breaknote's own title, as it is (e.g. [GPT]Weather)
                case "timesync":
                    kind = ExportKind.Timesync;
                    var off = Math.Max(0, ev.OffsetSeconds);
                    title = $"Time sync :{off / 60:00}:{off % 60:00} ({(ev.HardSync ? "hard" : "soft")})";
                    break;
                case "note": kind = ExportKind.Note; title = ev.Notes.Length > 0 ? ev.Notes : Label("Note"); break;
                case "" or "music": kind = ExportKind.Empty; title = "— unscheduled —"; break;
                default: kind = ExportKind.Note; title = ev.Notes.Length > 0 ? ev.Notes : Label(ev.PositionType); break;   // a position type this build does not know: still shown
            }
            bool timed = kind is not (ExportKind.Note or ExportKind.Timesync or ExportKind.Empty);
            list.Add(new ExportEntry
            {
                ScheduledTime = time, Title = title, DurationSec = timed ? ev.BreakDurationMs / 1000 : 0, Kind = kind,
                CategoryCode = ecat?.ShortCode ?? "", CategoryName = ecat?.Name ?? "", Position = e.Position, Hour = e.Hour, Ending = ev.EventEnd,
            });
        }
        return list;
    }

    /// <summary>Where this station's exports go: a configured folder gets one subfolder per station
    /// (named after its short code); a configured file is used as is.</summary>
    private string StationOutputPath(string outputPath, Tenant t)
    {
        if (!ExportPaths.LooksLikeDirectory(outputPath)) return outputPath;
        using var c = _db.Open();
        var station = Db.QueryOne<Station>(c, "SELECT * FROM stations WHERE id = @id", new { id = t.StationId });
        var code = ExportPaths.FolderNameForStation(station?.ShortCode);
        if (code.Length == 0) code = ExportPaths.FolderNameForStation(t.StationId);
        else
        {
            var others = Db.Rows(c, "SELECT short_code FROM stations WHERE id != @id", new { id = t.StationId }).Select(r => ExportPaths.FolderNameForStation(r[0]?.ToString()));
            if (others.Any(o => o == code)) code = $"{code}-{t.StationId[..Math.Min(8, t.StationId.Length)]}";
        }
        var target = Path.Combine(outputPath, code) + Path.DirectorySeparatorChar;
        if (ExportPaths.ExportPathProblem(outputPath, _db.Path) is null)
        {
            try { Directory.CreateDirectory(target); } catch { }
        }
        return target;
    }

    private ExportOutcome? WriteExport(Tenant t, string logId, string fmt, string outputPath, JsonNode? customFields, AppSettings s, string filePattern = "")
    {
        if (string.IsNullOrEmpty(outputPath) || !ExportEngines.FormatTypes.ContainsKey(fmt)) return null;
        string fileName = "";
        try
        {
            var view = GetLog(t, logId);
            var entries = fmt == "print_html" ? BuildPrintEntries(view) : BuildExportEntries(view, includeBreaknotes: fmt is "faai" or "scott" or "wideorbit_log", namelessBreaknotes: fmt is "scott" or "wideorbit_log", includeSpotBreaks: fmt is "scott" or "wideorbit_log");   // the human-readable log lists every line; automation formats stay songs only
            var result = ExportEngines.Generate(entries, view.Log.ScheduleDate, view.Log.StationName ?? "", fmt, customFields,
                printHeader: s.PrintHeader ?? "", printColumns: s.PrintColumns, printPageNumbers: s.PrintPageNumbersBool, printEntriesPerPage: s.PrintEntriesPerPageInt,
                audioId: s.ExportAudioId ?? "cart", musicFolder: s.MusicFolder ?? "", fullLog: fmt == "print_html", filePattern: filePattern);
            fileName = result.FileName;
            var full = ExportPaths.ResolveExportTarget(StationOutputPath(outputPath, t), result.FileName, _db.Path);
            ExportPaths.AtomicWriteText(full, result.Content, ExportEngines.EncodingFor(fmt));
            return new ExportOutcome(fmt, true, fileName, null);
        }
        catch (ExportException e) { return new ExportOutcome(fmt, false, fileName, e.Message); }
        catch (Exception e) { return new ExportOutcome(fmt, false, fileName, "Could not write export file: " + e.Message); }
    }

    /// <summary>Fire both configured export outputs after scheduling; failures are reported, never thrown.</summary>
    public List<ExportOutcome> AutoExport(Tenant t, string logId)
    {
        var s = _settings.Get();
        if (!StationService.IsStationLicensed(_db, t.StationId))   // reported like any other export failure, never thrown
            return new[] { ((s.ExportFormat ?? "csv").Trim(), (s.ExportOutputPath ?? "").Trim()), ((s.Export2Format ?? "print_html").Trim(), (s.Export2OutputPath ?? "").Trim()) }
                .Where(x => x.Item2.Length > 0 && ExportEngines.FormatTypes.ContainsKey(x.Item1)).Select(x => new ExportOutcome(x.Item1, false, "", StationService.NotLicensedMessage)).ToList();
        var results = new List<ExportOutcome?>
        {
            WriteExport(t, logId, (s.ExportFormat ?? "csv").Trim(), (s.ExportOutputPath ?? "").Trim(), s.ExportCustomFields, s, s.ExportFilePattern ?? ""),
            WriteExport(t, logId, (s.Export2Format ?? "print_html").Trim(), (s.Export2OutputPath ?? "").Trim(), null, s, s.Export2FilePattern ?? ""),
        };
        return results.Where(r => r is not null).Select(r => r!).ToList();
    }

    /// <summary>Export Output 1 for a log on demand. Returns the file written.</summary>
    public string ExportLog(Tenant t, string logId)
    {
        StationService.RequireLicensed(_db, t.StationId);
        var s = _settings.Get();
        var fmt = (s.ExportFormat ?? "csv").Trim();
        var outputPath = (s.ExportOutputPath ?? "").Trim();
        if (outputPath.Length == 0) throw new DomainException("Export output path not configured in Settings.");
        if (!ExportEngines.FormatTypes.ContainsKey(fmt)) throw new DomainException($"Unknown export format '{fmt}'.");
        var view = GetLog(t, logId);
        var entries = fmt == "print_html" ? BuildPrintEntries(view) : BuildExportEntries(view, includeBreaknotes: fmt is "faai" or "scott" or "wideorbit_log", namelessBreaknotes: fmt is "scott" or "wideorbit_log", includeSpotBreaks: fmt is "scott" or "wideorbit_log");
        var result = ExportEngines.Generate(entries, view.Log.ScheduleDate, view.Log.StationName ?? "", fmt, s.ExportCustomFields,
            printHeader: s.PrintHeader ?? "", printColumns: s.PrintColumns, printPageNumbers: s.PrintPageNumbersBool, printEntriesPerPage: s.PrintEntriesPerPageInt,
            audioId: s.ExportAudioId ?? "cart", musicFolder: s.MusicFolder ?? "", fullLog: fmt == "print_html", filePattern: s.ExportFilePattern ?? "");
        var full = ExportPaths.ResolveExportTarget(StationOutputPath(outputPath, t), result.FileName, _db.Path);
        try { ExportPaths.AtomicWriteText(full, result.Content, ExportEngines.EncodingFor(fmt)); }
        catch (IOException e) { throw new DomainException("Export failed: could not write the file (" + e.Message + ")."); }
        catch (UnauthorizedAccessException e) { throw new DomainException("Export failed: could not write the file (" + e.Message + ")."); }
        return full;
    }

    /// <summary>The log as print-formatted HTML using the configured print settings.</summary>
    /// <summary>Several logs as one printable document, each starting on a new page (the first log's page set-up is used).</summary>
    public string PrintHtmlMany(Tenant t, IReadOnlyList<string> logIds)
    {
        StationService.RequireLicensed(_db, t.StationId);
        if (logIds.Count == 0) throw new DomainException("No logs to print");
        var docs = logIds.Select(id => PrintHtml(t, id)).ToList();
        if (docs.Count == 1) return docs[0];
        static string Body(string d) { var a = d.IndexOf("<body>", StringComparison.Ordinal); var b = d.LastIndexOf("</body>", StringComparison.Ordinal); return a < 0 || b < a ? d : d[(a + 6)..b]; }
        var first = docs[0]; var cut = first.IndexOf("<body>", StringComparison.Ordinal);
        if (cut < 0) return string.Join(Environment.NewLine, docs);
        var sb = new System.Text.StringBuilder(first[..(cut + 6)]);
        for (int i = 0; i < docs.Count; i++) sb.Append(i == 0 ? "<div>" : "<div style=\"page-break-before: always; break-before: page;\">").Append(Body(docs[i])).Append("</div>");
        return sb.Append("</body></html>").ToString();
    }

    public string PrintHtml(Tenant t, string logId)
    {
        StationService.RequireLicensed(_db, t.StationId);
        var s = _settings.Get();
        var view = GetLog(t, logId);
        return ExportEngines.EnginePrintHtml(BuildPrintEntries(view), view.Log.ScheduleDate, view.Log.StationName ?? "",
            s.PrintHeader ?? "", s.PrintColumns, s.PrintPageNumbersBool, s.PrintEntriesPerPageInt, fullLog: true);
    }

    /// <summary>The logs as the printer prints them (every line of each log, in the given order) with the configured print settings.</summary>
    public PrintJob BuildPrintJob(Tenant t, IReadOnlyList<string> logIds)
    {
        StationService.RequireLicensed(_db, t.StationId);
        if (logIds.Count == 0) throw new DomainException("No logs to print");
        var s = _settings.Get();
        var cols = ExportEngines.NormalizeFieldList(s.PrintColumns, keepWidth: true, print: true);
        if (cols.Count == 0) cols = ExportEngines.DefaultPrintColumns.ToList();
        var logs = logIds.Select(id => { var v = GetLog(t, id); return new PrintLog(v.Log.ScheduleDate, v.Log.StationName ?? "", BuildPrintEntries(v)); }).ToList();
        return new PrintJob(s.PrintHeader ?? "", cols, s.PrintPageNumbersBool, s.PrintEntriesPerPageInt, logs);
    }
}
