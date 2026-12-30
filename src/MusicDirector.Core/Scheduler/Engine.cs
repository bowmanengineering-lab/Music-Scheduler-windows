using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Scheduler;

/// <summary>
/// Music Director scheduling engine (port of the web app's scheduler/engine.py).
///
/// Rules are lists of rule objects; every rule is hard or soft with a priority. Soft rules are
/// relaxed progressively (lowest priority first); a position stays unscheduled only when the
/// remaining hard rules cannot be met. Categories with scheduling_order &gt; 0 fill first.
/// Separation checks run against one time-sorted history that covers the whole log (before and
/// after the slot) plus the station's previous and next day, so it holds across midnight.
/// Rotation uses the station's own last plays, so stations sharing a library rotate independently.
/// </summary>
public static class Engine
{
    private static readonly object DayLocksGuard = new();
    private static readonly Dictionary<(string, DateOnly), object> DayLocks = new();

    private static object DayLock(string stationId, DateOnly d)
    {
        lock (DayLocksGuard)
        {
            if (!DayLocks.TryGetValue((stationId, d), out var o)) DayLocks[(stationId, d)] = o = new object();
            return o;
        }
    }

    // ── Adjacency: the neighbouring slot ──────────────────────────────────────

    /// <summary>Rules about the song next to a slot (key mixing, min run and mood average look only at the songs before it; BPM change and run limit at both
    /// sides). They compare neighbouring SLOTS: a slot that is still empty is a gap, not a neighbour.</summary>
    private static readonly string[] AdjacencyTypes = { "key_mix", "min_run", "mood_avg", "bpm_change", "run_limit", "value_run", "no_segue", "value_sep" };

    /// <summary>The enabled hard adjacency rules of a rule list: what a placed song asks of the song placed next to it.</summary>
    public static List<Rule> HardAdjacency(List<Rule> rules) => rules.Where(r => r.Enabled && r.IsHard && AdjacencyTypes.Contains(r.Type)).ToList();

    private static readonly string[] TwoSidedTypes = { "bpm_change", "run_limit", "value_run", "no_segue", "value_sep" };   // look at both neighbours; the others only at the songs before

    /// <summary>Hard violations the songs in the NEIGHBOURING slots would get if <paramref name="song"/> were placed here. Passes fill out of time order, so a
    /// song can be put next to one placed earlier; that song has a new neighbour nobody validated. The song after the slot is checked with all of its own hard
    /// adjacency rules, the song before it with those of its rules that also look forward (BPM change, run limit). Only what <paramref name="song"/> newly causes
    /// is reported. An empty neighbouring slot has nothing to check. <paramref name="cache"/> holds the baselines for one slot (the history does not change
    /// between its candidates).</summary>
    public static List<Violation> NeighbourViolations(Song song, History hist, DateTime t, int? seq, string? categoryId = null,
                                                      Dictionary<(Placed, string), Dictionary<string, Violation>>? cache = null)
    {
        int sq = seq ?? History.SeqEnd;
        var nxt = hist.After(t, sq).FirstOrDefault();
        var prv = hist.Before(t, sq).FirstOrDefault();
        var checks = new List<(Placed Nb, List<Rule> Rules, string Suffix, string Label)>();
        if (nxt?.AdjRules is { Count: > 0 } nr) checks.Add((nxt, nr, "next", "song after"));
        if (prv?.AdjRules is { Count: > 0 } pr)
        {
            var two = pr.Where(r => TwoSidedTypes.Contains(r.Type)).ToList();
            if (two.Count > 0) checks.Add((prv, two, "prev", "song before"));
        }
        // songs further away that ask for a separation of that many slots: the candidate may sit inside their window without being their neighbour
        foreach (var (nb, dist, after) in hist.SeparationNeighbours(t, sq, 40))
        {
            var sep = nb.AdjRules!.Where(r => r.Type == "value_sep" && r.Min >= dist).ToList();
            checks.Add((nb, sep, after ? "next" + dist : "prev" + dist, after ? "song after" : "song before"));
        }
        if (checks.Count == 0) return new List<Violation>();

        Dictionary<string, Violation> HardOf(Placed nb, List<Rule> rules)
        {
            var others = rules.Where(r => r.Type != "key_mix").ToList();
            var v = others.Count > 0 ? RuleChecks.CheckConfigurableRules(nb.Song, hist, nb.Time, others, null, null, nb.Seq) : new List<Violation>();
            var km = RuleChecks.KeyMixViolation(nb.Song, hist, nb.Time, nb.Seq, rules);
            if (km is not null) v.Add(km);
            return v.Where(x => x.IsHard).GroupBy(x => x.RuleName).ToDictionary(g => g.Key, g => g.First());
        }

        var bases = new List<Dictionary<string, Violation>>();
        foreach (var (nb, rules, suffix, _) in checks)
        {
            Dictionary<string, Violation>? bs = null;
            if (cache is null || !cache.TryGetValue((nb, suffix), out bs))
            {
                bs = HardOf(nb, rules);
                if (cache is not null) cache[(nb, suffix)] = bs;
            }
            bases.Add(bs!);
        }
        bool known = hist.HasSlot(t, sq);
        hist.Add(t, sq, song, categoryId);
        var withs = new List<Dictionary<string, Violation>>();
        try { foreach (var (nb, rules, _, _) in checks) withs.Add(HardOf(nb, rules)); }
        finally { hist.Remove(t, sq, song, keepSlot: known); }
        var outList = new List<Violation>();
        for (int i = 0; i < checks.Count; i++)
        {
            var (nb, _, suffix, label) = checks[i];
            foreach (var (name, v) in withs[i])
            {
                if (bases[i].ContainsKey(name)) continue;
                var nv = new Violation { RuleName = name + "_" + suffix, Label = (v.Label.Length > 0 ? v.Label : name) + " (" + label + ")", Severity = "hard", Color = v.Color };
                foreach (var (k, val) in v.Extra) nv.Extra[k] = val;
                nv.Extra[suffix + "_title"] = nb.Song.Title;
                outList.Add(nv);
            }
        }
        return outList;
    }

    // ── Candidate selection ───────────────────────────────────────────────────

    /// <summary>Key-mix cascade + progressive soft-rule relaxation. Returns the song and the soft
    /// rules it breaks (those had to be relaxed), or (null, []) when hard rules cannot be met.</summary>
    public static (Song? Song, List<Violation> Violations) SelectCandidate(
        List<Song> candidates, DateTime contextDt, History hist, List<Rule> ruleList,
        Dictionary<int, HashSet<(string, int)>>? sameHourByDate, int? seq, bool firstPass = false)
    {
        if (candidates.Count == 0) return (null, new List<Violation>());
        int sq = seq ?? History.SeqEnd;
        var scored = candidates.OrderByDescending(s => RuleChecks.RotationScore(s, contextDt, hist)).ToList();

        var keyMixRule = ruleList.FirstOrDefault(r => r.Type == "key_mix" && r.Enabled);
        var otherRules = ruleList.Where(r => r.Type != "key_mix").ToList();
        var softLevels = RuleLists.ActiveSoftPriorities(otherRules);
        int never = softLevels.Count + 1;
        var needCache = new Dictionary<string, int>();
        var nbCache = new Dictionary<(Placed, string), Dictionary<string, Violation>>();   // neighbour baselines for this slot

        int Need(Song candidate)
        {
            if (needCache.TryGetValue(candidate.Id, out var k)) return k;
            var viols = RuleChecks.CheckConfigurableRules(candidate, hist, contextDt, otherRules, null, sameHourByDate, sq, withPriority: true);
            if (viols.Count == 0) k = 0;
            else if (viols.Any(v => v.IsHard)) k = never;
            else
            {
                var top = viols.Max(v => v.RelaxPriority ?? 99);
                int i = softLevels.FindIndex(p => p >= top);
                if (i < 0) i = softLevels.Count;
                k = i < softLevels.Count ? i + 1 : never;
            }
            if (!firstPass && k != never && NeighbourViolations(candidate, hist, contextDt, sq, null, nbCache).Count > 0) k = never;   // it would break a hard rule of a song placed next to this slot
            needCache[candidate.Id] = k;
            return k;
        }

        bool Beats(Song candidate, int bestK)
        {
            if (needCache.TryGetValue(candidate.Id, out var k)) return k < bestK;
            int step = bestK - 1;
            int? thr = step == 0 ? null : softLevels[step - 1];
            return RuleChecks.CheckConfigurableRules(candidate, hist, contextDt, otherRules, thr, sameHourByDate, sq, firstOnly: true).Count == 0;
        }

        Song? TryPool(IEnumerable<Song> filtered)
        {
            Song? best = null; int bestK = never + 1;
            foreach (var candidate in filtered)
            {
                if (best is not null && !Beats(candidate, bestK)) continue;
                var k = Need(candidate);
                if (k < bestK)
                {
                    best = candidate; bestK = k;
                    if (k == 0) break;
                }
            }
            return bestK < never ? best : null;
        }

        Song? chosen = null;
        if (keyMixRule is not null)
        {
            var prev = hist.Before(contextDt, sq).FirstOrDefault();
            if (prev is not null && !string.IsNullOrEmpty(prev.Song.Key))
            {
                var prevKey = prev.Song.Key;
                foreach (var tier in new[] { "same", "harmonic", "overtone" })
                {
                    chosen = TryPool(scored.Where(c => string.IsNullOrEmpty(c.Key) || KeyMixing.RelationshipOk(c.Key, prevKey, tier)));
                    if (chosen is not null) break;
                }
                // All key tiers exhausted: a soft key_mix falls through to unconstrained selection; a hard one leaves the slot empty.
                if (chosen is null && keyMixRule.IsHard) return (null, new List<Violation>());
            }
        }
        chosen ??= TryPool(scored);
        if (chosen is null) return (null, new List<Violation>());

        var violations = RuleChecks.CheckConfigurableRules(chosen, hist, contextDt, otherRules, null, sameHourByDate, sq);
        var km = RuleChecks.KeyMixViolation(chosen, hist, contextDt, sq, ruleList);
        if (km is not null) violations.Add(km);
        return (chosen, violations);
    }

    public static string UnscheduledReason(List<Song> candidates, DateTime contextDt, History hist, List<Rule> activeRules,
        Dictionary<int, HashSet<(string, int)>>? sameHourByDate, int? seq, int limited = 0)
    {
        if (candidates.Count == 0) return limited > 0 ? "All songs at max plays per day" : "No songs in category";
        var top = candidates.MaxBy(s => RuleChecks.RotationScore(s, contextDt, hist))!;
        var viols = RuleChecks.CheckConfigurableRules(top, hist, contextDt, activeRules, null, sameHourByDate, seq);
        var hard = viols.Where(v => v.IsHard).ToList();
        if (hard.Count > 0) viols = hard;
        if (viols.Count == 0) return "No candidates available";
        var labels = viols.Select(v => v.Label.Length > 0 ? v.Label : v.RuleName).Distinct().OrderBy(x => x, StringComparer.Ordinal);
        return string.Join(", ", labels);
    }

    public static double PassRank(Category? cat)
    {
        var order = cat?.SchedulingOrder ?? 0;
        return order > 0 ? order : double.PositiveInfinity;
    }

    // ── Non-music helpers ─────────────────────────────────────────────────────

    public static double NonMusicRotationScore(Song song, DateTime now, Dictionary<string, DateTime> lastAt, Dictionary<string, DateTime>? stationLast)
    {
        DateTime? last = stationLast is not null ? (stationLast.TryGetValue(song.Id, out var sl) ? sl : null) : song.LastScheduledAt;
        if (lastAt.TryGetValue(song.Id, out var placed) && (last is null || placed > last)) last = placed;
        if (last is null) return double.PositiveInfinity;
        var minutesSince = (now - last.Value).TotalSeconds / 60.0;
        var rawRest = song.MinRestMinutes > 0 ? song.MinRestMinutes : (song.Category?.RestPeriodMinutes ?? 60);
        return minutesSince / Math.Max(rawRest, 30);
    }

    // ── Shared context ────────────────────────────────────────────────────────

    public static bool IsMusicEntry(ScheduleEntry e, IReadOnlyDictionary<string, Category> cats)
    {
        Category? cat = e.CategoryId is not null && cats.TryGetValue(e.CategoryId, out var c) ? c : null;
        if (!string.IsNullOrEmpty(e.ClockPositionType))
            return e.ClockPositionType == "music" && (cat is null || cat.IsMusic);
        return cat is not null && cat.IsMusic;
    }

    public static Dictionary<int, HashSet<(string, int)>> SameHourHistory(SqliteConnection c, string stationId, DateOnly scheduleDate)
    {
        var result = new Dictionary<int, HashSet<(string, int)>>();
        // plays that aired without being scheduled count in the hour they aired
        foreach (var r in Db.Rows(c, "SELECT song_id, played_at FROM air_extras WHERE station_id = @s AND played_at >= @from AND played_at < @to",
                     new { s = stationId, from = scheduleDate.AddDays(-30).ToDateTime(TimeOnly.MinValue), to = scheduleDate.ToDateTime(TimeOnly.MinValue) }))
        {
            var t = Db.ParseDateTime(r[1]); if (t is null) continue;
            var days = scheduleDate.DayNumber - DateOnly.FromDateTime(t.Value).DayNumber;
            if (!result.TryGetValue(days, out var set)) result[days] = set = new HashSet<(string, int)>();
            set.Add((r[0]!.ToString()!, t.Value.Hour));
        }
        var logs = Db.Rows(c, "SELECT id, schedule_date FROM schedule_logs WHERE station_id = @s AND schedule_date >= @from AND schedule_date < @to",
            new { s = stationId, from = Db.FormatDate(scheduleDate.AddDays(-30)), to = Db.FormatDate(scheduleDate) });
        if (logs.Count == 0) return result;
        var logDates = logs.ToDictionary(r => r[0]!.ToString()!, r => Db.ParseDate(r[1])!.Value);
        foreach (var chunk in logDates.Keys.Chunk(500))
        {
            using var cmd = Db.Cmd(c, "");
            cmd.CommandText = $"SELECT song_id, hour, log_id FROM schedule_entries WHERE log_id IN ({Db.InList(cmd, chunk)}) AND song_id IS NOT NULL AND hour IS NOT NULL AND COALESCE(air_status, '') <> 'missed'";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var days = scheduleDate.DayNumber - logDates[r.GetString(2)].DayNumber;
                if (!result.TryGetValue(days, out var set)) result[days] = set = new HashSet<(string, int)>();
                set.Add((r.GetString(0), r.GetInt32(1)));
            }
        }
        return result;
    }

    /// <summary>An entry of a neighbouring day as it really aired, in memory only (never save the result): one that did not air loses its song (the slot stays),
    /// one that aired at another time takes that time.</summary>
    public static void AsAired(ScheduleEntry e)
    {
        if (e.AirStatus == "missed") e.SongId = null;
        else if (e.PlayedAt is not null) e.ScheduledTime = e.PlayedAt;
    }

    /// <summary>The artist cards' protection links for a group, two-way.</summary>
    public static Dictionary<string, HashSet<string>> LoadArtistLinks(SqliteConnection c, string? groupId)
    {
        var rows = Db.Rows(c, "SELECT id, linked_artist_ids FROM artists WHERE group_id = @g AND linked_artist_ids IS NOT NULL AND linked_artist_ids NOT IN ('', '[]', 'null')", new { g = groupId });
        var list = new List<(string, IEnumerable<string>)>();
        foreach (var r in rows)
        {
            try { list.Add((r[0]!.ToString()!, System.Text.Json.JsonSerializer.Deserialize<List<string>>(r[1]!.ToString()!) ?? new())); }
            catch { /* an unreadable list protects nothing */ }
        }
        return History.ArtistLinkMap(list);
    }

    public static Dictionary<string, DateTime> StationLastPlays(SqliteConnection c, string stationId)
    {
        var d = new Dictionary<string, DateTime>();
        foreach (var row in Db.Rows(c, "SELECT e.song_id, MAX(COALESCE(e.played_at, e.scheduled_time)) FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id IS NOT NULL AND COALESCE(e.air_status, '') <> 'missed' GROUP BY e.song_id", new { s = stationId }))
        {
            var t = Db.ParseDateTime(row[1]);
            if (t is not null) d[row[0]!.ToString()!] = t.Value;
        }
        MergeExtras(d, Db.Rows(c, "SELECT song_id, MAX(played_at) FROM air_extras WHERE station_id = @s GROUP BY song_id", new { s = stationId }));
        return d;
    }

    /// <summary>Plays that aired without being scheduled count as plays: the later of the two wins.</summary>
    private static void MergeExtras(Dictionary<string, DateTime> d, List<object?[]> rows)
    {
        foreach (var row in rows)
        {
            var t = Db.ParseDateTime(row[1]);
            if (t is null) continue;
            var id = row[0]!.ToString()!;
            if (!d.TryGetValue(id, out var cur) || t.Value > cur) d[id] = t.Value;
        }
    }

    /// <summary>Rotation "as of one slot": each song's last play strictly before <paramref name="before"/>, never the entry's own play
    /// or a later one (which would give a zero or negative rest score when the song airs again later in the day).</summary>
    public static Dictionary<string, DateTime> StationLastPlaysBefore(SqliteConnection c, string stationId, DateTime before, string excludeEntryId)
    {
        var d = new Dictionary<string, DateTime>();
        foreach (var row in Db.Rows(c, "SELECT e.song_id, MAX(COALESCE(e.played_at, e.scheduled_time)) FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id IS NOT NULL AND COALESCE(e.air_status, '') <> 'missed' AND e.id <> @x AND COALESCE(e.played_at, e.scheduled_time) < @b GROUP BY e.song_id",
                     new { s = stationId, x = excludeEntryId, b = before }))
        {
            var t = Db.ParseDateTime(row[1]);
            if (t is not null) d[row[0]!.ToString()!] = t.Value;
        }
        MergeExtras(d, Db.Rows(c, "SELECT song_id, MAX(played_at) FROM air_extras WHERE station_id = @s AND played_at < @b GROUP BY song_id", new { s = stationId, b = before }));
        return d;
    }

    /// <summary>Everything one day's scheduling decisions need, loaded up front.</summary>
    public sealed class Context
    {
        public SqliteConnection Conn { get; }
        public Tenant Station { get; }
        public DateOnly ScheduleDate { get; }
        public StationRules? StationRules { get; }
        public Dictionary<string, Category> Cats { get; }
        /// <summary>The lowest pass order among music categories (null when none has one). That pass fills onto an empty log, so it breaks no rule at all.</summary>
        public int? FirstPassOrder { get; }
        public Dictionary<string, Song> SongById { get; }
        public Dictionary<string, List<Song>> MusicByCat { get; } = new();
        public Dictionary<string, List<Song>> NonMusicByCat { get; } = new();
        public Dictionary<int, HashSet<(string, int)>> SameHourByDate { get; }
        public Dictionary<string, DateTime> StationLast { get; }
        public History Hist { get; set; }
        /// <summary>Plays of non-music audio (liners, news, promos), kept apart from the music history: only the category's own clock rules use it.</summary>
        public History NmHist { get; set; }
        /// <summary>Artist cards' "protected with" links, two-way (see History.ArtistLinkMap).</summary>
        public Dictionary<string, HashSet<string>> ArtistLinks { get; } = new();
        public List<ScheduleEntry> LogEntries { get; } = new();
        /// <summary>Plays that aired without being scheduled, from the day before to the day after the one being built: they count in the history, as no slot.</summary>
        public List<(DateTime Time, Song Song)> Extras { get; } = new();
        /// <summary>Songs fetched one by one while this context was built (inactive ones, ones the day before used): each is read once.</summary>
        public Dictionary<string, Song?> LoadedSongs { get; } = new();
        public void AddExtrasTo(History h) { foreach (var (t, s) in Extras) h.AddExtra(t, s); }
        public Dictionary<string, ClockPosition> CpById { get; } = new();
        public string? DefaultClockId { get; }
        /// <summary>The clock of each neighbouring day's log: that day's songs follow its clock's rules.</summary>
        public Dictionary<string, string?> AdjLogClock { get; } = new();
        private readonly Dictionary<string, Clock> _clocks = new();
        private readonly Dictionary<(string?, string), List<Rule>> _ruleCache = new();

        public Context(SqliteConnection c, Tenant station, DateOnly scheduleDate, ScheduleLog? log = null, string? excludeEntryId = null)
        {
            Conn = c; Station = station; ScheduleDate = scheduleDate;
            StationRules = Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = station.StationId });
            Cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = station.GroupId }).ToDictionary(x => x.Id);
            var songs = Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND is_active = 1 AND is_holdback = 0 ORDER BY rowid", new { g = station.GroupId });
            foreach (var s in songs) s.Category = Cats.GetValueOrDefault(s.CategoryId);
            SongById = songs.ToDictionary(s => s.Id);
            foreach (var s in songs)
            {
                var cat = Cats.GetValueOrDefault(s.CategoryId);
                var dict = cat is not null && !cat.IsMusic ? NonMusicByCat : MusicByCat;
                if (!dict.TryGetValue(s.CategoryId, out var l)) dict[s.CategoryId] = l = new List<Song>();
                l.Add(s);
            }
            // The first pass is the lowest pass order among active music categories that this station's clocks use (as a position's
            // category or as one of its alternates) and that have songs to schedule: their own or, for a position's own category,
            // ones its alternates supply. An empty or unused category must not leave the pass that really fills first unprotected.
            var primaries = new HashSet<string>(); var used = new HashSet<string>();
            foreach (var cp in Db.Query<ClockPosition>(c, "SELECT cp.* FROM clock_positions cp JOIN clocks k ON k.id = cp.clock_id WHERE k.station_id = @s", new { s = station.StationId }))
            {
                var alts = (cp.AlternateCategoryIds ?? new()).Where(a => !string.IsNullOrEmpty(a)).ToList();
                if (!string.IsNullOrEmpty(cp.CategoryId))
                {
                    used.Add(cp.CategoryId);
                    if (MusicByCat.TryGetValue(cp.CategoryId, out var own) && own.Count > 0 || alts.Any(a => MusicByCat.TryGetValue(a, out var l) && l.Count > 0)) primaries.Add(cp.CategoryId);
                }
                used.UnionWith(alts);
            }
            var passes = Cats.Values.Where(x => x.SchedulingOrder > 0 && x.IsActive && x.IsMusic && used.Contains(x.Id)
                                                && (primaries.Contains(x.Id) || (MusicByCat.TryGetValue(x.Id, out var inCat) && inCat.Count > 0)))
                                    .Select(x => x.SchedulingOrder).ToList();
            FirstPassOrder = passes.Count > 0 ? passes.Min() : null;
            SameHourByDate = SameHourHistory(c, station.StationId, scheduleDate);
            var asOf = excludeEntryId is null ? null : Db.ParseDateTime(Db.Scalar(c, "SELECT scheduled_time FROM schedule_entries WHERE id = @id", new { id = excludeEntryId }));
            StationLast = asOf is DateTime slotTime ? StationLastPlaysBefore(c, station.StationId, slotTime, excludeEntryId!) : StationLastPlays(c, station.StationId);
            foreach (var kv in LoadArtistLinks(c, station.GroupId)) ArtistLinks[kv.Key] = kv.Value;
            Hist = new History(StationLast, ArtistLinks);
            NmHist = new History(StationLast, ArtistLinks);

            var adjRows = Db.Rows(c, "SELECT id, clock_id FROM schedule_logs WHERE station_id = @s AND schedule_date IN (@a, @b)",
                new { s = station.StationId, a = Db.FormatDate(scheduleDate.AddDays(-1)), b = Db.FormatDate(scheduleDate.AddDays(1)) });
            var adjIds = adjRows.Select(r => r[0]!.ToString()!).ToList();
            foreach (var r in adjRows) AdjLogClock[r[0]!.ToString()!] = r[1]?.ToString();
            if (log is not null)
                LogEntries = Db.Query<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id = @l ORDER BY position", new { l = log.Id });
            var adjEntries = adjIds.Count > 0
                ? Db.QueryIn<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id IN ({IN})", adjIds)
                : new List<ScheduleEntry>();
            // What really aired on the neighbouring days is what the rules look back (or ahead) at: a song that did not air leaves its slot empty, and a
            // song that aired at another time counts at that time. In memory only: these entries are never saved.
            foreach (var e in adjEntries) AsAired(e);
            foreach (var e in LogEntries.Concat(adjEntries))     // every music slot of the day and of its neighbours, empty ones too
                if (e.ScheduledTime is not null && IsMusicEntry(e, Cats)) Hist.RegisterSlot(e.ScheduledTime.Value, e.Position);
            var placed = LogEntries.Concat(adjEntries)
                .Where(e => e.SongId is not null && e.ScheduledTime is not null && e.Id != excludeEntryId && IsMusicEntry(e, Cats)).ToList();
            var placedNm = LogEntries.Concat(adjEntries)
                .Where(e => e.SongId is not null && e.ScheduledTime is not null && e.Id != excludeEntryId && !IsMusicEntry(e, Cats)).ToList();
            var missing = placed.Concat(placedNm).Select(e => e.SongId!).Where(id => !SongById.ContainsKey(id)).Distinct().ToList();
            var extra = new Dictionary<string, Song>();
            if (missing.Count > 0)
            {
                foreach (var s in Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND id IN ({IN})", missing, new { g = station.GroupId }))
                {
                    s.Category = Cats.GetValueOrDefault(s.CategoryId);
                    extra[s.Id] = s;
                }
            }
            foreach (var e in placed)
            {
                var song = SongById.GetValueOrDefault(e.SongId!) ?? extra.GetValueOrDefault(e.SongId!);
                if (song is not null) Hist.Add(e.ScheduledTime!.Value, e.Position, song, e.CategoryId);
            }
            foreach (var e in placedNm)
            {
                var song = SongById.GetValueOrDefault(e.SongId!) ?? extra.GetValueOrDefault(e.SongId!);
                if (song is not null) NmHist.Add(e.ScheduledTime!.Value, e.Position, song, e.CategoryId);
            }

            foreach (var r in Db.Rows(c, "SELECT song_id, played_at FROM air_extras WHERE station_id = @s AND played_at >= @a AND played_at < @b",
                         new { s = station.StationId, a = scheduleDate.AddDays(-1).ToDateTime(TimeOnly.MinValue), b = scheduleDate.AddDays(2).ToDateTime(TimeOnly.MinValue) }))
            {
                var sid = r[0]!.ToString()!; var at = Db.ParseDateTime(r[1]);
                var xs = SongById.GetValueOrDefault(sid) ?? extra.GetValueOrDefault(sid) ?? LoadSong(c, sid, this);
                if (xs is null || at is null) continue;
                Extras.Add((at.Value, xs));
            }
            AddExtrasTo(Hist);

            var cpIds = LogEntries.Concat(adjEntries).Where(e => e.ClockPositionId is not null).Select(e => e.ClockPositionId!).Distinct().ToList();
            if (cpIds.Count > 0)
            {
                foreach (var cp in Db.QueryIn<ClockPosition>(c, "SELECT cp.* FROM clock_positions cp JOIN clocks k ON k.id = cp.clock_id WHERE k.station_id = @s AND cp.id IN ({IN})", cpIds, new { s = station.StationId }))
                    CpById[cp.Id] = cp;
            }
            DefaultClockId = log?.ClockId;
            LoadClocks(CpById.Values.Select(cp => cp.ClockId).Append(DefaultClockId).Concat(AdjLogClock.Values));

            // What each song already in this log, and in the neighbouring days' logs, asks of the song next to it
            var byKey = new Dictionary<(DateTime, int, string), Placed>();
            foreach (var p in Hist.Items) byKey[(p.Time, p.Seq, p.Song.Id)] = p;
            foreach (var e in placed)
                if (byKey.TryGetValue((e.ScheduledTime!.Value, e.Position, e.SongId!), out var pl)) pl.AdjRules = AdjRulesFor(e);
        }

        public void LoadClocks(IEnumerable<string?> ids)
        {
            var want = ids.Where(i => !string.IsNullOrEmpty(i) && !_clocks.ContainsKey(i!)).Select(i => i!).Distinct().ToList();
            if (want.Count == 0) return;
            foreach (var cl in ClockService.LoadClocks(Conn, Station.StationId, want))
            {
                _clocks[cl.Id] = cl;
                foreach (var p in cl.Positions) CpById.TryAdd(p.Id, p);
            }
        }

        public Clock? Clock(string? clockId) => clockId is not null && _clocks.TryGetValue(clockId, out var c) ? c : null;

        public (ClockPosition? Position, Clock? Clock) EntryPosition(ScheduleEntry e)
        {
            var cp = e.ClockPositionId is not null ? CpById.GetValueOrDefault(e.ClockPositionId) : null;
            var clock = cp is not null ? Clock(cp.ClockId) : null;
            return (cp, clock ?? Clock(AdjLogClock.GetValueOrDefault(e.LogId) ?? DefaultClockId));
        }

        /// <summary>The rules a clock sets for one non-music category (its own Rules tab entry), or null when it sets none: station and clock-wide rules describe the music flow and do not apply to liners, news and promos.</summary>
        public List<Rule>? NonMusicRulesFor(Clock? clock, string catId)
        {
            if (clock?.CategoryRules is { } cr && cr[catId] is JsonArray { Count: > 0 } arr) return Rule.ListFromJson(arr);   // exactly what the user set: no hidden separation defaults, which would blank slots of a small category
            return null;
        }

        public List<Rule> RulesFor(Clock? clock, string catId)
        {
            var key = (clock?.Id, catId);
            if (_ruleCache.TryGetValue(key, out var cached)) return cached;
            var baseRules = RuleLists.Build(StationRules, clock?.Rules, clock?.CategoryRules ?? new JsonObject(), catId);
            var cat = Cats.GetValueOrDefault(catId);
            // Pass order only decides when a category is filled. Every later category keeps its rules as configured and a hard
            // rule is never broken: a slot with no legal song stays empty. The first pass fills an empty log: its only rule is
            // Yesterday's Song (plus a song's own daypart and max plays per day).
            var result = cat is not null && FirstPassOrder is int fp && cat.SchedulingOrder == fp ? RuleLists.FirstPass(baseRules) : baseRules;
            _ruleCache[key] = result;
            return result;
        }

        /// <summary>Songs from the slot's category and its alternates; inactive and non-music categories skipped.</summary>
        public List<Song> CandidatesFor(string catId, IEnumerable<string>? altIds)
        {
            var outList = new List<Song>();
            var seen = new HashSet<string>();
            foreach (var cid in new[] { catId }.Concat(altIds ?? Array.Empty<string>()))
            {
                if (string.IsNullOrEmpty(cid) || !seen.Add(cid)) continue;
                var cat = Cats.GetValueOrDefault(cid);
                if (cat is null || !cat.IsActive || !cat.IsMusic) continue;
                if (MusicByCat.TryGetValue(cid, out var l)) outList.AddRange(l);
            }
            return outList;
        }

        /// <summary>Every violation (hard and soft) for song at this slot, as the engine would see it.</summary>
        public bool IsFirstPass(string? catId) =>
            catId is not null && FirstPassOrder is int fp && Cats.GetValueOrDefault(catId) is { } c && c.SchedulingOrder == fp;

        public List<Violation> Evaluate(Song song, DateTime contextDt, int seq, List<Rule> rules, Dictionary<(Placed, string), Dictionary<string, Violation>>? cache = null, bool firstPass = false)
        {
            var viols = RuleChecks.CheckConfigurableRules(song, Hist, contextDt, rules, null, SameHourByDate, seq);
            var km = RuleChecks.KeyMixViolation(song, Hist, contextDt, seq, rules);
            if (km is not null) viols.Add(km);
            if (RuleChecks.AtDailyLimit(song, Hist, contextDt))
                viols.Add(new Violation { RuleName = "max_plays_per_day", Label = "Max Plays Per Day", Severity = "hard", Color = "#dc3545", Extra = { ["limit"] = song.MaxPlaysPerDay } });
            if (!firstPass) viols.AddRange(NeighbourViolations(song, Hist, contextDt, seq, null, cache));   // the first pass has no rules, whatever already sits next to its slots
            return viols;
        }

        /// <summary>The hard adjacency rules of an existing entry's own slot.</summary>
        public List<Rule> AdjRulesFor(ScheduleEntry e)
        {
            if (string.IsNullOrEmpty(e.CategoryId)) return new List<Rule>();
            var (_, clock) = EntryPosition(e);
            return HardAdjacency(RulesFor(clock, e.CategoryId!));
        }
    }

    public sealed class Target
    {
        public DateTime Time; public int Seq; public string CategoryId; public List<string> AltIds; public Clock? Clock;
        public Song? Song; public List<Violation> Violations = new(); public string? Score;
        public Target(DateTime time, int seq, string categoryId, IEnumerable<string>? altIds, Clock? clock)
        { Time = time; Seq = seq; CategoryId = categoryId; AltIds = altIds?.ToList() ?? new(); Clock = clock; }
    }

    /// <summary>Choose songs for music targets in pass order; results stay in memory.</summary>
    public static void FillTargets(Context ctx, List<Target> targets)
    {
        var order = targets.OrderBy(t => PassRank(ctx.Cats.GetValueOrDefault(t.CategoryId))).ThenBy(t => t.Time).ThenBy(t => t.Seq).ToList();
        foreach (var tg in targets) ctx.Hist.RegisterSlot(tg.Time, tg.Seq);   // every slot being filled is a slot, placed yet or not: known before the first pass starts
        foreach (var tg in order)
        {
            var cat = ctx.Cats.GetValueOrDefault(tg.CategoryId);
            var candidates = ctx.CandidatesFor(tg.CategoryId, tg.AltIds);
            var pool = candidates.Where(s => !RuleChecks.AtDailyLimit(s, ctx.Hist, tg.Time)).ToList();
            var rules = ctx.RulesFor(tg.Clock, tg.CategoryId);
            var (selected, violations) = SelectCandidate(pool, tg.Time, ctx.Hist, rules, ctx.SameHourByDate, tg.Seq, ctx.IsFirstPass(tg.CategoryId));
            if (selected is not null)
            {
                tg.Song = selected;
                tg.Score = RuleChecks.ScoreString(RuleChecks.RotationScore(selected, tg.Time, ctx.Hist));
                tg.Violations = violations;
                ctx.Hist.Add(tg.Time, tg.Seq, selected, tg.CategoryId, HardAdjacency(rules));
            }
            else
            {
                var reason = cat is not null && !cat.IsActive && candidates.Count == 0
                    ? "Category is inactive"
                    : UnscheduledReason(pool, tg.Time, ctx.Hist, rules, ctx.SameHourByDate, tg.Seq, candidates.Count - pool.Count);
                tg.Violations = new List<Violation> { Violation.Unscheduled(reason) };
            }
        }
    }

    // ── Play history on songs ─────────────────────────────────────────────────

    /// <summary>Recompute play_count_total and last_scheduled_at from the entries. keepLaterLast
    /// never moves last_scheduled_at backwards (after adding plays).</summary>
    public static void RecomputeSongHistory(SqliteConnection c, IEnumerable<string?> songIds, bool keepLaterLast = false, SqliteTransaction? tx = null)
    {
        var ids = songIds.Where(i => !string.IsNullOrEmpty(i)).Select(i => i!).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return;
        foreach (var chunk in ids.Chunk(500))
        {
            var stats = new Dictionary<string, (long Count, DateTime? Last)>();
            using (var cmd = Db.Cmd(c, "", null, tx))
            {
                cmd.CommandText = $"SELECT song_id, COUNT(id), MAX(COALESCE(played_at, scheduled_time)) FROM schedule_entries WHERE song_id IN ({Db.InList(cmd, chunk)}) AND COALESCE(air_status, '') <> 'missed' GROUP BY song_id";
                using var r = cmd.ExecuteReader();
                while (r.Read()) stats[r.GetString(0)] = (r.GetInt64(1), r.IsDBNull(2) ? null : Db.ParseDateTime(r.GetValue(2)));
            }
            using (var cmd = Db.Cmd(c, "", null, tx))   // plays that aired without being scheduled count too
            {
                cmd.CommandText = $"SELECT song_id, COUNT(id), MAX(played_at) FROM air_extras WHERE song_id IN ({Db.InList(cmd, chunk)}) GROUP BY song_id";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var (n0, l0) = stats.GetValueOrDefault(r.GetString(0), (0, null));
                    var l1 = r.IsDBNull(2) ? null : Db.ParseDateTime(r.GetValue(2));
                    stats[r.GetString(0)] = (n0 + r.GetInt64(1), l0 is null ? l1 : l1 is null ? l0 : (l1 > l0 ? l1 : l0));
                }
            }
            foreach (var song in Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", chunk, tx: tx))
            {
                var (cnt, last) = stats.GetValueOrDefault(song.Id, (0, null));
                var newLast = song.LastScheduledAt;
                if (!(keepLaterLast && song.LastScheduledAt is not null && (last is null || song.LastScheduledAt > last))) newLast = last;
                Db.Execute(c, "UPDATE songs SET play_count_total = @n, last_scheduled_at = @l WHERE id = @id",
                    new { n = cnt, l = newLast, id = song.Id }, tx);
            }
        }
    }

    // ── Main scheduler ────────────────────────────────────────────────────────

    public sealed record GenerateInfo(string Status, int Added, int Filled, string Message);

    /// <summary>
    /// Build (or complete) the log for one station/day. filterStart is inclusive and filterEnd
    /// EXCLUSIVE. hourClockMap {hour: clockId} picks the clock per hour; missing hours use clockId.
    /// An existing log is completed: positions in range it lacks are added and empty music slots
    /// in range are filled. Status is "created", "extended" or "skipped".
    /// </summary>
    public static (ScheduleLog? Log, GenerateInfo Info) GenerateDay(Db db, Tenant station, DateOnly scheduleDate, string clockId,
        DateTime? filterStart = null, DateTime? filterEnd = null, Dictionary<int, string>? hourClockMap = null)
    {
        if (string.IsNullOrEmpty(station.StationId) || string.IsNullOrEmpty(station.GroupId))
            throw new ArgumentException("GenerateDay needs a station with an id and a group");
        StationService.RequireLicensed(db, station.StationId);
        lock (DayLock(station.StationId, scheduleDate))
        {
            using var c = db.Open();
            return GenerateDayLocked(c, station, scheduleDate, clockId, filterStart, filterEnd, hourClockMap ?? new());
        }
    }

    private static (ScheduleLog?, GenerateInfo) GenerateDayLocked(SqliteConnection c, Tenant station, DateOnly scheduleDate, string clockId,
        DateTime? filterStart, DateTime? filterEnd, Dictionary<int, string> hourClockMap)
    {
        ScheduleLog? FindExisting() => Db.QueryOne<ScheduleLog>(c,
            "SELECT * FROM schedule_logs WHERE station_id = @s AND schedule_date = @d ORDER BY created_at, id LIMIT 1",
            new { s = station.StationId, d = Db.FormatDate(scheduleDate) });

        var existing = FindExisting();
        var ctx = new Context(c, station, scheduleDate, existing);
        ctx.LoadClocks(new[] { clockId }.Concat(hourClockMap.Values));
        var mainClock = ctx.Clock(clockId) ?? throw new DomainException($"Clock {clockId} not found");

        bool InRange(DateTime t) => !(filterStart is not null && t < filterStart) && !(filterEnd is not null && t >= filterEnd);

        var haveIds = ctx.LogEntries.Where(e => e.ClockPositionId is not null && e.ScheduledTime is not null).Select(e => (e.ClockPositionId!, e.ScheduledTime!.Value)).ToHashSet();
        var haveShape = new Dictionary<(DateTime, string?, string?), int>();
        var hourSpan = new Dictionary<int, (DateTime Lo, DateTime Hi)>();
        foreach (var e in ctx.LogEntries)
        {
            if (e.ScheduledTime is null) continue;
            var k = (e.ScheduledTime.Value, e.ClockPositionType, e.CategoryId);
            haveShape[k] = haveShape.GetValueOrDefault(k) + 1;
            var (lo, hi) = hourSpan.TryGetValue(e.Hour, out var sp) ? sp : (e.ScheduledTime.Value, e.ScheduledTime.Value);
            hourSpan[e.Hour] = (lo < e.ScheduledTime.Value ? lo : e.ScheduledTime.Value, hi > e.ScheduledTime.Value ? hi : e.ScheduledTime.Value);
        }
        bool AlreadyHave(ClockPosition pos, DateTime t, int hour)
        {
            var k = (t, (string?)pos.PositionType, pos.CategoryId);
            if (haveIds.Contains((pos.Id, t)) || haveShape.GetValueOrDefault(k) > 0)
            {
                if (haveShape.GetValueOrDefault(k) > 0) haveShape[k]--;
                return true;
            }
            return hourSpan.TryGetValue(hour, out var span) && span.Lo <= t && t <= span.Hi;
        }

        // Lay out new slots from the clock(s)
        var baseDt = scheduleDate.ToDateTime(TimeOnly.MinValue);
        var newSlots = new List<Slot>();
        for (int hour = 0; hour < 24; hour++)
        {
            var clock = (hourClockMap.TryGetValue(hour, out var cid) ? ctx.Clock(cid) : null) ?? mainClock;
            var hourDt = baseDt.AddHours(hour);
            foreach (var pos in clock.Positions)
            {
                var t = hourDt.AddSeconds(pos.OffsetSeconds);
                if (!InRange(t) || AlreadyHave(pos, t, hour)) continue;
                newSlots.Add(new Slot(t, pos.OrderIndex, hour, clock, pos));
            }
        }

        // Positions: append for a new log; merge by time into an existing one
        var existingOrder = ctx.LogEntries.ToList();
        var seqOfExisting = new Dictionary<string, int>();
        if (existing is not null)
        {
            var merged = new List<(bool IsNew, Slot? Slot, ScheduleEntry? Entry)>();
            int ni = 0;
            foreach (var e in existingOrder)
            {
                while (ni < newSlots.Count && e.ScheduledTime is not null && newSlots[ni].Time < e.ScheduledTime) merged.Add((true, newSlots[ni++], null));
                merged.Add((false, null, e));
            }
            for (; ni < newSlots.Count; ni++) merged.Add((true, newSlots[ni], null));
            for (int seq = 0; seq < merged.Count; seq++)
            {
                var (isNew, slot, entry) = merged[seq];
                if (isNew) slot!.Seq = seq; else seqOfExisting[entry!.Id] = seq;
            }
        }
        else for (int seq = 0; seq < newSlots.Count; seq++) newSlots[seq].Seq = seq;

        // Existing entries keep their stored time but may move position; re-key history
        if (seqOfExisting.Count > 0 && existingOrder.Any(e => seqOfExisting[e.Id] != e.Position))
        {
            ctx.Hist = new History(ctx.StationLast, ctx.ArtistLinks);
            ctx.AddExtrasTo(ctx.Hist);
            foreach (var e in existingOrder)
            {
                if (e.ScheduledTime is not null && IsMusicEntry(e, ctx.Cats)) ctx.Hist.RegisterSlot(e.ScheduledTime.Value, seqOfExisting[e.Id]);
                if (e.SongId is not null && e.ScheduledTime is not null && IsMusicEntry(e, ctx.Cats))
                {
                    var song = ctx.SongById.GetValueOrDefault(e.SongId) ?? LoadSong(c, e.SongId, ctx);
                    if (song is not null) ctx.Hist.Add(e.ScheduledTime.Value, seqOfExisting[e.Id], song, e.CategoryId, ctx.AdjRulesFor(e));
                }
            }
            ReloadAdjacent(ctx);
        }

        // Non-music positions pick inline, in time order
        var nmLastByCat = new Dictionary<string, string>();
        var nmLastAt = new Dictionary<string, DateTime>();
        var targets = new List<Target>();
        var rows = new List<(Slot Slot, Target? Target, Song? NonMusic)>();
        var nmViolations = new Dictionary<Slot, List<Violation>>();
        foreach (var slot in newSlots)
        {
            var pos = slot.Position;
            var posCat = pos.CategoryId is not null ? ctx.Cats.GetValueOrDefault(pos.CategoryId) : null;
            if (pos.PositionType == "music" && pos.CategoryId is not null && posCat is not null && posCat.IsMusic)
            {
                var tg = new Target(slot.Time, slot.Seq, pos.CategoryId, pos.AlternateCategoryIds, slot.Clock);
                targets.Add(tg);
                rows.Add((slot, tg, null));
            }
            else if (pos.PositionType != "music" && pos.CategoryId is not null && posCat is not null && !posCat.IsMusic)
            {
                Song? pick = null;
                var cands = new List<Song>();
                var seen = new HashSet<string>();
                foreach (var cid in new[] { pos.CategoryId }.Concat(pos.AlternateCategoryIds))
                {
                    var cc = ctx.Cats.GetValueOrDefault(cid);
                    if (!seen.Add(cid) || cc is null || !cc.IsActive) continue;
                    if (ctx.NonMusicByCat.TryGetValue(cid, out var l)) cands.AddRange(l);
                }
                var nmRules = ctx.NonMusicRulesFor(slot.Clock, pos.CategoryId);
                if (cands.Count > 0 && nmRules is not null)
                {
                    // this clock sets rules for the category: the same selection the music slots use, against the non-music history
                    var pool = cands.Where(x => !RuleChecks.AtDailyLimit(x, ctx.NmHist, slot.Time)).ToList();
                    var lastSame = nmLastByCat.GetValueOrDefault(pos.CategoryId);
                    if (pool.Any(x => x.Id != lastSame)) pool = pool.Where(x => x.Id != lastSame).ToList();   // never the same one twice running when there is a choice
                    var (sel, viols) = SelectCandidate(pool, slot.Time, ctx.NmHist, nmRules, null, slot.Seq);
                    if (sel is not null) { pick = sel; nmViolations[slot] = viols; ctx.NmHist.Add(slot.Time, slot.Seq, sel, pos.CategoryId); nmLastByCat[pos.CategoryId] = sel.Id; nmLastAt[sel.Id] = slot.Time; }
                    else nmViolations[slot] = new List<Violation> { Violation.Unscheduled(UnscheduledReason(pool, slot.Time, ctx.NmHist, nmRules, null, slot.Seq, cands.Count - pool.Count)) };
                }
                else if (cands.Count > 0)
                {
                    var scored = cands.OrderByDescending(s => NonMusicRotationScore(s, slot.Time, nmLastAt, ctx.StationLast)).ToList();
                    var lastSame = nmLastByCat.GetValueOrDefault(pos.CategoryId);
                    pick = scored.FirstOrDefault(x => x.Id != lastSame) ?? scored[0];
                    nmLastByCat[pos.CategoryId] = pick.Id;
                    nmLastAt[pick.Id] = slot.Time;
                }
                rows.Add((slot, null, pick));
            }
            else
            {
                if (pos.PositionType == "music" && (posCat is null || posCat.IsMusic)) ctx.Hist.RegisterSlot(slot.Time, slot.Seq);   // no usable category: it stays empty, a permanent gap, as it does afterwards
                rows.Add((slot, null, null));
            }
        }

        // Empty music slots already in an existing log (within range) get filled too
        var oldTargets = new List<(ScheduleEntry Entry, Target Target)>();
        foreach (var e in existingOrder)
        {
            if (e.SongId is not null || e.ScheduledTime is null || !InRange(e.ScheduledTime.Value)) continue;
            if (string.IsNullOrEmpty(e.CategoryId) || !IsMusicEntry(e, ctx.Cats)) continue;
            var (cp, clock) = ctx.EntryPosition(e);
            var tg = new Target(e.ScheduledTime.Value, seqOfExisting.GetValueOrDefault(e.Id, e.Position), e.CategoryId, cp?.AlternateCategoryIds, clock);
            oldTargets.Add((e, tg));
            targets.Add(tg);
        }

        if (existing is not null && newSlots.Count == 0 && oldTargets.Count == 0)
            return (existing, new GenerateInfo("skipped", 0, 0, "Log already exists and has no missing positions in this range"));

        FillTargets(ctx, targets);

        if (existing is not null && newSlots.Count == 0 && !oldTargets.Any(x => x.Target.Song is not null))
            return (existing, new GenerateInfo("skipped", 0, 0, "Log already exists; no missing positions and no empty music slot in this range could be filled"));

        // Write phase: one short transaction
        ScheduleLog log;
        var affected = new HashSet<string>();
        int newCount = 0;
        using (var tx = c.BeginTransaction())
        {
            if (existing is not null)
            {
                var nowCount = Db.ScalarLong(c, "SELECT COUNT(*) FROM schedule_entries WHERE log_id = @l", new { l = existing.Id }, tx);
                if (nowCount != existingOrder.Count)
                {
                    tx.Rollback();
                    return (existing, new GenerateInfo("skipped", 0, 0, "Log changed while generating; run it again"));
                }
                var stillEmpty = StillEmpty(c, oldTargets.Select(x => x.Entry.Id), tx);
                oldTargets = oldTargets.Where(x => stillEmpty.Contains(x.Entry.Id)).ToList();
                log = existing;
                foreach (var e in existingOrder)
                    Db.Execute(c, "UPDATE schedule_entries SET position = @p WHERE id = @id", new { p = seqOfExisting[e.Id], id = e.Id }, tx);
            }
            else
            {
                if (FindExisting() is { } found)
                {
                    tx.Rollback();
                    return (found, new GenerateInfo("skipped", 0, 0, "Log already exists"));
                }
                log = new ScheduleLog
                {
                    StationId = station.StationId, StationName = station.StationName, ScheduleDate = scheduleDate, ClockId = clockId,
                    Status = "generated", GeneratedAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow,
                };
                try { Db.Insert(c, log, tx); }
                catch (SqliteException)
                {
                    tx.Rollback();
                    return (FindExisting(), new GenerateInfo("skipped", 0, 0, "Log already exists"));
                }
            }

            foreach (var (slot, tg, nmSong) in rows)
            {
                var entry = new ScheduleEntry
                {
                    LogId = log.Id, Position = slot.Seq, Hour = slot.Hour, ScheduledTime = slot.Time,
                    CategoryId = slot.Position.CategoryId is not null && ctx.Cats.ContainsKey(slot.Position.CategoryId) ? slot.Position.CategoryId : null,
                    ClockPositionId = slot.Position.Id, ClockPositionType = slot.Position.PositionType,
                };
                if (tg is not null)
                {
                    entry.RuleViolations = Violation.ToJsonArray(tg.Violations);
                    if (tg.Song is not null) { entry.SongId = tg.Song.Id; entry.RotationScore = tg.Score; affected.Add(tg.Song.Id); }
                }
                else if (nmSong is not null) { entry.SongId = nmSong.Id; affected.Add(nmSong.Id); }
                if (tg is null && nmViolations.TryGetValue(slot, out var nv)) entry.RuleViolations = Violation.ToJsonArray(nv);
                Db.Insert(c, entry, tx);
                newCount++;
            }
            RefreshAirFields(c, oldTargets.Select(x => x.Item1), tx);
            foreach (var (e, tg) in oldTargets)
            {
                e.RuleViolations = Violation.ToJsonArray(tg.Violations);
                if (tg.Song is not null) { e.SongId = tg.Song.Id; e.RotationScore = tg.Score; affected.Add(tg.Song.Id); }
                e.Position = seqOfExisting.GetValueOrDefault(e.Id, e.Position);
                Db.Update(c, e, tx);
            }
            RecomputeSongHistory(c, affected, keepLaterLast: true, tx);
            tx.Commit();
        }

        var placed = targets.Count(t => t.Song is not null);
        if (existing is null) return (log, new GenerateInfo("created", newCount, placed, ""));
        return (log, new GenerateInfo("extended", newCount, placed, $"Added {newCount} positions and filled {placed} music slots in the existing log"));
    }

    private sealed class Slot
    {
        public DateTime Time; public int OrderIndex; public int Hour; public Clock Clock; public ClockPosition Position; public int Seq;
        public Slot(DateTime time, int orderIndex, int hour, Clock clock, ClockPosition position)
        { Time = time; OrderIndex = orderIndex; Hour = hour; Clock = clock; Position = position; }
    }

    private static Song? LoadSong(SqliteConnection c, string songId, Context ctx)
    {
        if (ctx.LoadedSongs.TryGetValue(songId, out var cached)) return cached;
        var s = Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = ctx.Station.GroupId });
        if (s is not null) s.Category = ctx.Cats.GetValueOrDefault(s.CategoryId);
        return ctx.LoadedSongs[songId] = s;
    }

    private static void ReloadAdjacent(Context ctx)
    {
        var c = ctx.Conn;
        var adjIds = Db.Rows(c, "SELECT id FROM schedule_logs WHERE station_id = @s AND schedule_date IN (@a, @b)",
            new { s = ctx.Station.StationId, a = Db.FormatDate(ctx.ScheduleDate.AddDays(-1)), b = Db.FormatDate(ctx.ScheduleDate.AddDays(1)) }).Select(r => r[0]!.ToString()!).ToList();
        if (adjIds.Count == 0) return;
        foreach (var e in Db.QueryIn<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE log_id IN ({IN})", adjIds))
        {
            AsAired(e);
            if (e.ScheduledTime is null || !IsMusicEntry(e, ctx.Cats)) continue;
            ctx.Hist.RegisterSlot(e.ScheduledTime.Value, e.Position);
            if (e.SongId is null) continue;
            var song = ctx.SongById.GetValueOrDefault(e.SongId!) ?? LoadSong(c, e.SongId!, ctx);
            if (song is not null) ctx.Hist.Add(e.ScheduledTime.Value, e.Position, song, e.CategoryId, ctx.AdjRulesFor(e));
        }
    }

    /// <summary>An entry loaded earlier is written back whole (Db.Update); what aired may have been reconciled in between (the as-played pass, a person's call),
    /// so its three air columns are re-read from the database first and the write puts the same values back.</summary>
    public static void RefreshAirFields(SqliteConnection c, IEnumerable<ScheduleEntry> entries, SqliteTransaction? tx)
    {
        var byId = entries.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var chunk in byId.Keys.Chunk(500))
        {
            using var cmd = Db.Cmd(c, "", null, tx);
            cmd.CommandText = $"SELECT id, played_at, air_status, air_manual FROM schedule_entries WHERE id IN ({Db.InList(cmd, chunk)})";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                foreach (var e in byId[r.GetString(0)])
                {
                    e.PlayedAt = r.IsDBNull(1) ? null : Db.ParseDateTime(r.GetValue(1));
                    e.AirStatus = r.IsDBNull(2) ? null : r.GetString(2);
                    e.AirManual = !r.IsDBNull(3) && r.GetInt64(3) != 0;
                }
        }
    }

    private static HashSet<string> StillEmpty(SqliteConnection c, IEnumerable<string> entryIds, SqliteTransaction? tx)
    {
        var result = new HashSet<string>();
        foreach (var chunk in entryIds.Chunk(500))
        {
            using var cmd = Db.Cmd(c, "", null, tx);
            cmd.CommandText = $"SELECT id FROM schedule_entries WHERE id IN ({Db.InList(cmd, chunk)}) AND song_id IS NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read()) result.Add(r.GetString(0));
        }
        return result;
    }

    // ── Fill music slots in an existing log ───────────────────────────────────

    /// <summary>Fill every empty music slot in the log, judged from the entries' own fields so it
    /// still works after the clock changed.</summary>
    public static int FillMusicSlots(Db db, Tenant station, ScheduleLog log)
    {
        if (log.StationId != station.StationId) throw new DomainException("Log belongs to another station");
        StationService.RequireLicensed(db, station.StationId);
        lock (DayLock(station.StationId, log.ScheduleDate))
        {
            using var c = db.Open();
            var ctx = new Context(c, station, log.ScheduleDate, log);
            var pairs = new List<(ScheduleEntry, Target)>();
            foreach (var e in ctx.LogEntries)
            {
                if (e.SongId is not null || !IsMusicEntry(e, ctx.Cats) || string.IsNullOrEmpty(e.CategoryId)) continue;
                var (cp, clock) = ctx.EntryPosition(e);
                var t = e.ScheduledTime ?? log.ScheduleDate.ToDateTime(TimeOnly.MinValue).AddHours(e.Hour);
                pairs.Add((e, new Target(t, e.Position, e.CategoryId, cp?.AlternateCategoryIds, clock)));
            }
            FillTargets(ctx, pairs.Select(p => p.Item2).ToList());
            using var tx = c.BeginTransaction();
            var stillEmpty = StillEmpty(c, pairs.Select(p => p.Item1.Id), tx);
            int filled = 0;
            var affected = new HashSet<string>();
            RefreshAirFields(c, pairs.Select(p => p.Item1), tx);
            foreach (var (e, tg) in pairs)
            {
                if (!stillEmpty.Contains(e.Id)) continue;
                e.RuleViolations = Violation.ToJsonArray(tg.Violations);
                if (tg.Song is not null) { e.SongId = tg.Song.Id; e.RotationScore = tg.Score; affected.Add(tg.Song.Id); filled++; }
                Db.Update(c, e, tx);
            }
            RecomputeSongHistory(c, affected, keepLaterLast: true, tx);
            tx.Commit();
            return filled;
        }
    }

    // ── Evaluation for the candidates / diagnose features ─────────────────────

    public static Context BuildLogContext(SqliteConnection c, Tenant station, ScheduleLog log, string? excludeEntryId = null)
    {
        if (log.StationId != station.StationId) throw new DomainException("Log belongs to another station");
        return new Context(c, station, log.ScheduleDate, log, excludeEntryId);
    }

    public sealed record Evaluated(Song Song, double Score, List<Violation> Violations);

    /// <summary>Every song that could go in the entry, with its rotation score and violations.</summary>
    public static List<Evaluated> EvaluateEntry(Context ctx, ScheduleEntry entry)
    {
        var (cp, clock) = ctx.EntryPosition(entry);
        if (string.IsNullOrEmpty(entry.CategoryId)) return new List<Evaluated>();
        var rules = ctx.RulesFor(clock, entry.CategoryId);
        var t = entry.ScheduledTime ?? ctx.ScheduleDate.ToDateTime(TimeOnly.MinValue).AddHours(entry.Hour);
        var list = new List<Evaluated>();
        var cache = new Dictionary<(Placed, string), Dictionary<string, Violation>>();   // the neighbours' baselines are the same for every candidate of this slot
        foreach (var song in ctx.CandidatesFor(entry.CategoryId, cp?.AlternateCategoryIds))
            list.Add(new Evaluated(song, RuleChecks.RotationScore(song, t, ctx.Hist), ctx.Evaluate(song, t, entry.Position, rules, cache, ctx.IsFirstPass(entry.CategoryId))));
        return list;
    }
}
