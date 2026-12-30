using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Scheduler;

public sealed record AuditSong(string Id, string Title, string? Artist, string Key, int Bpm, string Tempo, string Mood, int Energy, string Gender);

public sealed class AuditSlot
{
    public string EntryId { get; init; } = "";
    public int Position { get; init; }
    public string Time { get; init; } = "";
    public string? Category { get; init; }
    public string? CategoryName { get; init; }
    public bool Manual { get; init; }
    public bool Locked { get; init; }
    public string Status { get; set; } = "";
    public string Reason { get; set; } = "";
    public AuditSong? Song { get; set; }
    public string? RotationScore { get; set; }
    public List<Violation> Violations { get; set; } = new();
    public List<string> ViolationText { get; set; } = new();
}

public sealed class AuditRuleSet
{
    public string? Clock { get; init; }
    public string? Category { get; init; }
    public string Source { get; init; } = "";
    public bool PriorityCategory { get; init; }
    public int Slots { get; set; }
    public List<string> Rules { get; init; } = new();
}

public sealed class AuditCapacity
{
    public string Category { get; init; } = "";
    public string Name { get; init; } = "";
    public int Slots { get; init; }
    public int Songs { get; init; }
    public int Artists { get; init; }
    public int Alternates { get; init; }
    public int MaxBySongRules { get; init; }
    public int? MaxByArtistRules { get; init; }
    public int Capacity { get; init; }
    public bool Priority { get; init; }
    public bool Short { get; init; }
}

public sealed class AuditUnscheduled
{
    public string Time { get; init; } = "";
    public string? Category { get; init; }
    public string Reason { get; init; } = "";
    public int Pool { get; init; }
    public int PassingHardNow { get; init; }
    public List<(string Rule, int Songs)> BlockedBy { get; init; } = new();
}

public sealed class AuditDisagreement
{
    public string Time { get; init; } = "";
    public string Song { get; init; } = "";
    public string Rule { get; init; } = "";
    public string Says { get; init; } = "";
    public string Evidence { get; init; } = "";
}

public sealed record AuditRuleCount(string Rule, string Severity, bool Manual, int Slots);

public sealed class AuditReport
{
    public const int Version = 1;
    public string Station { get; init; } = "";
    public DateOnly Date { get; init; }
    public string LogStatus { get; init; } = "";
    public DateTime? LogGeneratedAt { get; init; }
    public DateTime AuditedAt { get; init; }
    public int MusicSlots { get; set; }
    public int Filled => Slots.Count(s => s.Song is not null);
    public Dictionary<string, int> Status { get; } = new();
    public List<AuditRuleCount> RuleSummary { get; } = new();
    public List<AuditRuleSet> RuleSets { get; } = new();
    public List<AuditCapacity> Capacity { get; } = new();
    public List<AuditUnscheduled> Unscheduled { get; } = new();
    public List<AuditDisagreement> Disagreements { get; } = new();
    public List<AuditSlot> Slots { get; } = new();
    public int Count(string status) => Status.GetValueOrDefault(status);
}

public sealed class AuditSummary
{
    /// <summary>ok | warn | error. Error is something the engine should never do (a hard-rule break, or its checker and the independent check disagreeing).</summary>
    public string Level { get; init; } = "ok";
    public int Hard { get; init; }
    public int Disagreements { get; init; }
    public int Missing { get; init; }
    public int Relaxed { get; init; }
    public int Unscheduled { get; init; }
    public int AffectedByManual { get; init; }
    public int ManualBreaks { get; init; }
    public int BestFitBreaks { get; init; }
    public List<string> ShortCategories { get; init; } = new();
    public string Headline { get; init; } = "";
}

public sealed class ExplainAlternative
{
    public Song Song { get; init; } = null!;
    public string? Artist { get; init; }
    public double RotationScore { get; init; }
    public List<Violation> Violations { get; init; } = new();
    public string WhyNot { get; init; } = "";
}

public sealed class ExplainResult
{
    public string EntryId { get; init; } = "";
    public string? Category { get; init; }
    public Song? Chosen { get; init; }
    public string? ChosenArtist { get; init; }
    public double? ChosenScore { get; init; }
    public List<Violation> ChosenViolations { get; init; } = new();
    public int PoolSize { get; init; }
    public int PoolPassingAll { get; init; }
    public int PoolPassingHard { get; init; }
    public List<string> Notes { get; init; } = new();
    public List<ExplainAlternative> Alternatives { get; init; } = new();
}

/// <summary>
/// Rules audit: what the scheduler did to one day's log and whether the rules held (port of the web app's scheduler/audit.py).
/// Every placed song is re-checked against the rules in effect for its slot, with the whole day and the neighbouring days as
/// history and the slot's own song taken out; separation, daily limit and daypart are also checked by a separate brute-force
/// calculation, so a bug in the engine's own checker shows up as a disagreement instead of passing unnoticed.
/// Read-only: nothing here writes to the database.
/// </summary>
public static class Audit
{
    public const double NeverPlayedScore = 9999;

    // ── helpers ───────────────────────────────────────────────────────────────

    private static History CopyHistory(Engine.Context ctx, HashSet<(DateTime, int, string)>? skip = null)
    {
        var h = new History(ctx.StationLast, ctx.ArtistLinks);
        h.CopySlotsFrom(ctx.Hist);          // every slot stays known, so a skipped placement is a gap, as in the engine
        foreach (var (t, song) in ctx.Hist.Extras) h.AddExtra(t, song);   // plays that aired without being scheduled count, as they did when the day was generated
        foreach (var p in ctx.Hist.Items)
        {
            if (skip is not null && skip.Contains((p.Time, p.Seq, p.Song.Id))) continue;
            h.Add(p.Time, p.Seq, p.Song, p.CategoryId);
        }
        return h;
    }

    private static List<Violation> EvaluateAt(Engine.Context ctx, History h, Song song, DateTime t, int seq, List<Rule> rules)
    {
        var viols = RuleChecks.CheckConfigurableRules(song, h, t, rules, null, ctx.SameHourByDate, seq);
        var km = RuleChecks.KeyMixViolation(song, h, t, seq, rules);
        if (km is not null) viols.Add(km);
        if (RuleChecks.AtDailyLimit(song, h, t))
            viols.Add(new Violation { RuleName = "max_plays_per_day", Label = "Max Plays Per Day", Severity = "hard", Color = "#dc3545", Extra = { ["limit"] = song.MaxPlaysPerDay } });
        return viols;
    }

    // Rules that look only BACKWARD in time (at the songs before the slot). The engine checks them when a slot is filled, but a later
    // pass or a gap fill can put a song in front of an already placed one, so they are also checked against everything in the final
    // log: a break in the log must always be reported.
    private static readonly string[] BackwardTypes = { "min_run", "mood_avg", "key_mix", "bpm_change", "run_limit", "value_run", "no_segue", "value_sep" };
    private static bool IsValueKind(Violation v) => v.RuleName.StartsWith("value_run:", StringComparison.Ordinal) || v.RuleName.StartsWith("no_segue:", StringComparison.Ordinal) || v.RuleName.StartsWith("value_sep:", StringComparison.Ordinal);
    internal static bool IsBackwardViolation(Violation v) => v.RuleName.EndsWith("_run", StringComparison.Ordinal) || v.RuleName is "mood_avg" or "key_mix" or "bpm_change" || IsValueKind(v);
    // BPM change and run limit look at both neighbours and are judged where each song was placed: here only a HARD break of theirs in the finished log is
    // added (a soft one next to a later song is that song's own relaxation, counted on that song).
    private static bool IsTwoSided(Violation v) => v.RuleName is "bpm_change" || IsValueKind(v) || (v.RuleName.EndsWith("_run", StringComparison.Ordinal) && !v.RuleName.EndsWith("_min_run", StringComparison.Ordinal));

    private static List<Violation> BackwardViolations(Engine.Context ctx, History full, Song song, DateTime t, int seq, List<Rule> rules)
    {
        var subset = rules.Where(r => BackwardTypes.Contains(r.Type)).ToList();
        return subset.Count == 0 ? new() : EvaluateAt(ctx, full, song, t, seq, subset).Where(v => IsBackwardViolation(v) && (v.IsHard || !IsTwoSided(v))).ToList();
    }

    private static Rule? Active(List<Rule> rules, string type) => rules.FirstOrDefault(r => r.Type == type && r.Enabled);

    // The audit's own arithmetic for the separation windows (deliberately not RuleChecks.DefaultTitleSep).
    private static int TitleRequired(Song song, Rule? rule)
    {
        if (rule is { Minutes: > 0 }) return rule.Minutes;
        var raw = song.MinRestMinutes > 0 ? song.MinRestMinutes : (song.Category?.RestPeriodMinutes ?? 240);
        return Math.Max(raw, 60);
    }

    private static int ArtistRequired(Song song, Rule? rule)
    {
        if (rule is { Minutes: > 0 }) return rule.Minutes;
        return Math.Max((int)(TitleRequired(song, null) * 0.75), 30);
    }

    private sealed record Raw(int? Required, double? Actual, string? OtherTime, string? OtherTitle, int? Limit, int? Plays);

    /// <summary>Independent brute-force check of title/artist separation, daily limit and daypart. Artist separation follows the
    /// desktop's rules: a play by any artist on the song (main or secondary), or by one protected with them, counts against it.</summary>
    private static Dictionary<string, Raw> RawChecks(Engine.Context ctx, IReadOnlyList<Placed> others, Song song, DateTime t, List<Rule> rules, IReadOnlyList<(DateTime T, Song Song)>? extras = null)
    {
        var o = new Dictionary<string, Raw>();
        // the time-based per-value rules, by plain arithmetic on every play of the day and its neighbours (plays that aired unscheduled included)
        List<(DateTime T, Song Song)>? plays = null;
        foreach (var r in rules.Where(r => r.Enabled && r.Type is "value_per_hour" or "yesterday_window" or "artist_yesterday"))
        {
            plays ??= others.Select(p => (T: p.Time, p.Song)).Concat(extras ?? Array.Empty<(DateTime, Song)>()).ToList();
            if (r.Type == "value_per_hour" && r.Max > 0 && song.HasAttributeValue(r.Attr, r.Value))
            {
                var n = plays.Count(p => p.T.Date == t.Date && p.T.Hour == t.Hour && p.Song.HasAttributeValue(r.Attr, r.Value));
                if (n >= r.Max) o[RuleChecks.Name(r)] = new Raw(null, null, null, null, r.Max, n + 1);
            }
            else if (r.Type == "yesterday_window" && r.Minutes > 0)
            {
                // |gap - 24h| < minutes, for a play of this very song
                var hit = plays.FirstOrDefault(p => p.Song.Id == song.Id && Math.Abs(Math.Abs((t - p.T).TotalMinutes) - 1440) < r.Minutes);
                if (hit.Song is not null) o[RuleChecks.Name(r)] = new Raw(r.Minutes, Math.Round(Math.Abs(Math.Abs((t - hit.T).TotalMinutes) - 1440), 1), hit.T.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), hit.Song.Title, null, null);
            }
            else if (r.Type == "artist_yesterday" && r.Minutes > 0 && song.AllArtistIds().Any())
            {
                var protectedIds = new HashSet<string>(song.AllArtistIds());
                foreach (var a in song.AllArtistIds()) if (ctx.ArtistLinks.TryGetValue(a, out var linked)) protectedIds.UnionWith(linked);
                var hit = plays.FirstOrDefault(p => p.Song.AllArtistIds().Any(protectedIds.Contains) && Math.Abs(Math.Abs((t - p.T).TotalMinutes) - 1440) < r.Minutes);
                if (hit.Song is not null) o[RuleChecks.Name(r)] = new Raw(r.Minutes, Math.Round(Math.Abs(Math.Abs((t - hit.T).TotalMinutes) - 1440), 1), hit.T.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), hit.Song.Title, null, null);
            }
        }
        var tr = Active(rules, "title_sep");
        if (tr is not null)
        {
            var need = TitleRequired(song, tr);
            Placed? near = null; double gapMin = 0;
            foreach (var p in others)
            {
                if (p.Song.Id != song.Id) continue;
                var gap = Math.Abs((t - p.Time).TotalMinutes);
                if (gap < need && (near is null || gap < gapMin)) { near = p; gapMin = gap; }
            }
            if (near is not null) o["title_separation"] = new Raw(need, Math.Round(gapMin, 1), near.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), near.Song.Title, null, null);
        }
        var ar = Active(rules, "artist_sep");
        var mine = song.AllArtistIds().ToList();
        if (ar is not null && mine.Count > 0)
        {
            var need = ArtistRequired(song, ar);
            var protectedIds = new HashSet<string>(mine);
            foreach (var a in mine) if (ctx.ArtistLinks.TryGetValue(a, out var linked)) protectedIds.UnionWith(linked);
            Placed? near = null; double gapMin = 0;
            foreach (var p in others)
            {
                if (p.Song.Id == song.Id || !p.Song.AllArtistIds().Any(protectedIds.Contains)) continue;
                var gap = Math.Abs((t - p.Time).TotalMinutes);
                if (gap < need && (near is null || gap < gapMin)) { near = p; gapMin = gap; }
            }
            if (near is not null) o["artist_separation"] = new Raw(need, Math.Round(gapMin, 1), near.Time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), near.Song.Title, null, null);
        }
        if (song.MaxPlaysPerDay > 0)
        {
            var sameDay = others.Count(p => p.Song.Id == song.Id && DateOnly.FromDateTime(p.Time) == DateOnly.FromDateTime(t));
            if (sameDay + 1 > song.MaxPlaysPerDay) o["max_plays_per_day"] = new Raw(null, null, null, null, song.MaxPlaysPerDay, sameDay + 1);
        }
        if (Active(rules, "daypart") is not null && song.DaypartRestrictions.Count > 0
            && song.DaypartRestrictions.Any(r => r.Day == RuleChecks.Weekday(t) && r.Hour == t.Hour))
            o["daypart"] = new Raw(null, null, null, null, null, null);
        return o;
    }

    private static string RuleSource(Engine.Context ctx, Clock? clock, string catId)
    {
        if (clock?.CategoryRules is { } cr && cr[catId] is JsonArray { Count: > 0 }) return "clock, this category's own rules";
        if (clock?.Rules is { Count: > 0 }) return "clock-wide rules";
        var sr = ctx.StationRules;
        if (sr is not null && sr.Rules is JsonArray { Count: > 0 }) return "station rules";
        if (sr is not null) return "station rules (legacy columns)";
        return "built-in defaults only";
    }

    private static string FormatRule(Rule r)
    {
        var bits = new List<string>();
        if (r.Max > 0) bits.Add($"max={r.Max}");
        if (r.Min > 0) bits.Add($"min={r.Min}");
        if (r.MaxPct > 0) bits.Add($"max_pct={r.MaxPct}");
        if (r.Minutes > 0 || r.Type is "title_sep" or "artist_sep") bits.Add($"minutes={r.Minutes}" + (r.Minutes == 0 && r.Type is "title_sep" or "artist_sep" ? " (0 = category default)" : ""));
        if (r.Window > 0) bits.Add($"window={r.Window}");
        if (r.Type is "run_limit" or "min_run" or "value_run" or "value_sep" or "value_per_hour" or "no_segue" && r.Attr.Length > 0) bits.Add($"attr={r.Attr}");
        if (r.Value.Length > 0) bits.Add($"value={r.Value}");
        if (r.To.Length > 0) bits.Add($"to={r.To}");
        if (r.Type == "mood_avg") bits.Add($"mood={r.Mood}");
        if (r.Type == "key_mix") bits.Add($"mode={r.Mode}");
        var kind = r.IsHard ? "HARD" : $"soft p{r.Priority}";
        return $"[{kind}] {(r.Label.Length > 0 ? r.Label : r.Type)} ({r.Type}){(r.Enabled ? "" : " (DISABLED)")}{(bits.Count > 0 ? " " + string.Join(", ", bits) : "")}";
    }

    private static string Inv(double d) => d.ToString("0.#", CultureInfo.InvariantCulture);

    private static string ViolationText(Violation v, Dictionary<string, Raw>? raw)
    {
        var ev = new List<string>();
        foreach (var k in new[] { "minutes_ago", "pct", "limit", "value", "to", "next", "prev", "avg", "mood", "keywords", "run_len", "min" })
        {
            if (!v.Extra.TryGetValue(k, out var val) || val is null) continue;
            ev.Add($"{k}={(val is IEnumerable<string> l ? string.Join("|", l) : Convert.ToString(val, CultureInfo.InvariantCulture))}");
        }
        if (raw is not null && raw.TryGetValue(v.RuleName, out var r) && r.Required is not null)
            ev = new List<string> { $"needs {r.Required} min, was {Inv(r.Actual ?? 0)} min from '{r.OtherTitle}' at {r.OtherTime}" };
        var name = v.Label.Length > 0 ? v.Label : v.RuleName;
        return $"{name} [{v.Severity}]" + (ev.Count > 0 ? $" ({string.Join("; ", ev)})" : "");
    }

    private static AuditSong ToAuditSong(Song s, string? artist) => new(s.Id, s.Title, artist, s.Key, s.Bpm, s.Tempo, s.Mood, s.Energy, s.Gender);

    private static double Display(double score) => double.IsPositiveInfinity(score) ? NeverPlayedScore : Math.Round(score, 3);

    // ── the audit ─────────────────────────────────────────────────────────────

    /// <param name="window">Only empty slots inside it count as unscheduled (a range generation leaves the rest alone on purpose); end exclusive.</param>
    /// <param name="detail">False skips the artist names and the blocking analysis of empty slots (the badge and generate results do not need them).</param>
    public static AuditReport Build(SqliteConnection c, Tenant station, ScheduleLog log, (DateTime Start, DateTime End)? window = null, bool detail = true)
    {
        var ctx = Engine.BuildLogContext(c, station, log);
        var ents = ctx.LogEntries.Where(e => Engine.IsMusicEntry(e, ctx.Cats)).ToList();
        var rep = new AuditReport
        {
            Station = log.StationName.Length > 0 ? log.StationName : station.StationName,
            Date = log.ScheduleDate, LogStatus = log.Status, LogGeneratedAt = log.GeneratedAt, AuditedAt = DateTime.UtcNow,
            MusicSlots = ents.Count,
        };
        var artists = detail
            ? Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = station.GroupId }).ToDictionary(a => a.Id)
            : new Dictionary<string, Artist>();
        string? ArtistName(Song s) => artists.TryGetValue(s.ArtistId, out var a) ? a.Name : null;

        var placedByKey = new Dictionary<(DateTime, int), Placed>();
        foreach (var p in ctx.Hist.Items) placedByKey[(p.Time, p.Seq)] = p;

        // Each slot is judged against what the scheduler had placed when it chose that song: the neighbouring days, every earlier
        // pass, and the same pass up to this slot (passes fill in pass order, then time). A later pass that legitimately relaxed a
        // soft rule next to a first-pass song is then reported on the later song, never as a break by the first-pass one.
        // Entries put there on purpose (hand-picked, or filled by best fit, which records the hard rule it had to break) came after
        // the run: they see everything and nothing before them saw them.
        static bool HasStoredHard(ScheduleEntry e) => e.RuleViolations.OfType<JsonObject>().Any(v => Rule.Str(v, "severity") == "hard");
        var thisLog = ents.Where(e => e.SongId is not null && e.ScheduledTime is not null).Select(e => (e.ScheduledTime!.Value, e.Position, e.SongId!)).ToHashSet();
        var hist = CopyHistory(ctx, thisLog);
        var full = CopyHistory(ctx);       // the final log as it stands, for the rules that only look backward
        (int, double, DateTime, int) ViewKey(ScheduleEntry e)
        {
            var when = e.ScheduledTime ?? log.ScheduleDate.ToDateTime(TimeOnly.MinValue).AddHours(e.Hour);
            var rank = Engine.PassRank(e.CategoryId is not null ? ctx.Cats.GetValueOrDefault(e.CategoryId) : null);
            return e.WasManual || HasStoredHard(e) ? (1, 0, when, e.Position) : (0, rank, when, e.Position);
        }
        var viewOrder = ents.OrderBy(ViewKey).ToList();
        var slotOf = new Dictionary<string, AuditSlot>();
        var perRule = new Dictionary<(string, string, bool), int>();
        var ruleSets = new Dictionary<(string?, string?), AuditRuleSet>();

        void Count(string status) => rep.Status[status] = rep.Status.GetValueOrDefault(status) + 1;

        foreach (var e in viewOrder)
        {
            var cat = e.CategoryId is not null ? ctx.Cats.GetValueOrDefault(e.CategoryId) : null;
            var t = e.ScheduledTime ?? log.ScheduleDate.ToDateTime(TimeOnly.MinValue).AddHours(e.Hour);
            var slot = new AuditSlot
            {
                EntryId = e.Id, Position = e.Position, Time = t.ToString("HH:mm", CultureInfo.InvariantCulture),
                Category = cat?.ShortCode, CategoryName = cat?.Name, Manual = e.WasManual, Locked = e.IsLocked,
            };
            slotOf[e.Id] = slot;

            if (e.SongId is null)
            {
                if (window is { } w && !(w.Start <= t && t < w.End))
                {
                    slot.Status = "OUTSIDE-RANGE"; slot.Reason = "outside the generated time range"; Count(slot.Status);
                    continue;
                }
                slot.Status = "UNSCHEDULED";
                slot.Reason = e.RuleViolations.OfType<JsonObject>().Where(v => Rule.Str(v, "rule") == "no_candidate").Select(v => Rule.Str(v, "reason")).FirstOrDefault(r => r.Length > 0) ?? "no reason recorded";
                Count(slot.Status);
                continue;
            }

            var song = (e.ScheduledTime is not null && placedByKey.TryGetValue((e.ScheduledTime.Value, e.Position), out var pl) && pl.Song.Id == e.SongId ? pl.Song : null)
                       ?? ctx.SongById.GetValueOrDefault(e.SongId)
                       ?? Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE id = @id AND group_id = @g", new { id = e.SongId, g = station.GroupId });
            if (song is null) { slot.Status = "MISSING-SONG"; Count(slot.Status); continue; }
            if (song.Category is null && song.CategoryId.Length > 0) song.Category = ctx.Cats.GetValueOrDefault(song.CategoryId);
            slot.Song = ToAuditSong(song, detail ? ArtistName(song) : null);
            slot.RotationScore = e.RotationScore;

            if (cat is null || e.CategoryId is null) { slot.Status = "NO-CATEGORY"; Count(slot.Status); continue; }

            var (_, clock) = ctx.EntryPosition(e);
            var rules = ctx.RulesFor(clock, e.CategoryId);
            var rsKey = (clock?.Id, e.CategoryId);
            if (!ruleSets.TryGetValue(rsKey, out var rs))
                ruleSets[rsKey] = rs = new AuditRuleSet
                {
                    Clock = clock?.Name, Category = cat.Name, Source = RuleSource(ctx, clock, e.CategoryId),
                    PriorityCategory = ctx.FirstPassOrder is int fpo && cat.SchedulingOrder == fpo, Rules = rules.Select(FormatRule).ToList(),
                };
            rs.Slots++;

            var viols = EvaluateAt(ctx, hist, song, t, e.Position, rules);
            var raw = RawChecks(ctx, hist.Items, song, t, rules, hist.Extras);
            hist.Add(t, e.Position, song, e.CategoryId);     // the slots after this one see it
            bool inFull = full.Remove(t, e.Position, song);
            try
            {
                var have = viols.Select(v => v.RuleName).ToHashSet();
                viols.AddRange(BackwardViolations(ctx, full, song, t, e.Position, rules).Where(v => !have.Contains(v.RuleName)));
            }
            finally { if (inFull) full.Add(t, e.Position, song, e.CategoryId); }

            var engNames = viols.Select(v => v.RuleName).ToHashSet();
            foreach (var (name, ev) in raw)
                if (!engNames.Contains(name))
                    rep.Disagreements.Add(new AuditDisagreement { Time = slot.Time, Song = song.Title, Rule = name, Says = "independent check finds a violation the engine does not", Evidence = ViolationText(new Violation { RuleName = name, Label = name, Severity = "hard" }, raw) });
            foreach (var name in engNames.Where(n => n is "title_separation" or "artist_separation" or "max_plays_per_day" or "daypart"
                         || n.StartsWith("value_per_hour:", StringComparison.Ordinal) || n.StartsWith("yesterday_window:", StringComparison.Ordinal) || n.StartsWith("artist_yesterday:", StringComparison.Ordinal)))
                if (!raw.ContainsKey(name))
                    rep.Disagreements.Add(new AuditDisagreement { Time = slot.Time, Song = song.Title, Rule = name, Says = "engine reports a violation the independent check does not" });

            var hard = viols.Where(v => v.IsHard).ToList();
            var storedHard = e.RuleViolations.OfType<JsonObject>().Where(v => Rule.Str(v, "severity") == "hard").Select(v => Rule.Str(v, "rule")).ToHashSet();
            string status;
            if (e.WasManual) status = viols.Count > 0 ? "MANUAL-BREAKS" : "MANUAL-OK";
            else if (viols.Count == 0) status = "OK";
            else if (hard.Count > 0 && hard.All(v => storedHard.Contains(v.RuleName))) status = "BEST-FIT-BREAKS";   // filled on purpose with the fewest broken rules, and recorded then
            else status = hard.Count > 0 ? "HARD-VIOLATION" : "RELAXED";
            slot.Status = status; Count(status);
            foreach (var v in viols)
            {
                var k = (v.Label.Length > 0 ? v.Label : v.RuleName, v.Severity, e.WasManual);
                perRule[k] = perRule.GetValueOrDefault(k) + 1;
            }
            slot.Violations = viols;
            slot.ViolationText = viols.Select(v => ViolationText(v, raw)).ToList();
        }

        rep.Slots.AddRange(ents.Select(e => slotOf[e.Id]));
        foreach (var ((rule, sev, man), n) in perRule.OrderByDescending(kv => kv.Value)) rep.RuleSummary.Add(new AuditRuleCount(rule, sev, man, n));
        rep.RuleSets.AddRange(ruleSets.Values);

        // Why empty slots stayed empty: how many candidates each hard rule blocked
        if (detail)
        {
            var slotById = rep.Slots.ToDictionary(s => s.EntryId);
            foreach (var e in ents.Where(e => e.SongId is null && slotById[e.Id].Status == "UNSCHEDULED").Take(60))
            {
                var slot = slotById[e.Id];
                var ev = Engine.EvaluateEntry(ctx, e);
                var blocked = new Dictionary<string, int>();
                int passing = 0;
                foreach (var item in ev)
                {
                    var hs = item.Violations.Where(v => v.IsHard).Select(v => v.Label.Length > 0 ? v.Label : v.RuleName).ToHashSet();
                    if (hs.Count == 0) passing++;
                    foreach (var h in hs) blocked[h] = blocked.GetValueOrDefault(h) + 1;
                }
                rep.Unscheduled.Add(new AuditUnscheduled { Time = slot.Time, Category = slot.Category, Reason = slot.Reason, Pool = ev.Count, PassingHardNow = passing, BlockedBy = blocked.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList() });
            }
        }

        // Pool capacity per category (an upper bound: it ignores other categories sharing artists and artist links)
        foreach (var grp in ents.Where(e => e.CategoryId is not null).GroupBy(e => e.CategoryId!))
        {
            var cat = ctx.Cats.GetValueOrDefault(grp.Key);
            var alt = new HashSet<string>();
            foreach (var e in grp) { var (cp, _) = ctx.EntryPosition(e); if (cp is not null) alt.UnionWith(cp.AlternateCategoryIds); }
            alt.Remove(grp.Key);
            var pool = new List<Song>(ctx.MusicByCat.GetValueOrDefault(grp.Key) ?? new());
            foreach (var a in alt) pool.AddRange(ctx.MusicByCat.GetValueOrDefault(a) ?? new());
            var rulesForCat = ctx.RulesFor(ctx.EntryPosition(grp.First()).Clock, grp.Key);
            var tr = Active(rulesForCat, "title_sep"); var ar = Active(rulesForCat, "artist_sep");
            int songCap = 0, songCapUncapped = 0; var artCap = new Dictionary<string, int>();
            bool firstPass = cat is not null && ctx.FirstPassOrder is int fpx && cat.SchedulingOrder == fpx;
            foreach (var s in pool)
            {
                // the first pass has no separation: a song can fill any number of its slots, up to its own max plays per day
                int n = firstPass ? grp.Count() : 1440 / Math.Max(TitleRequired(s, tr), 1);
                songCapUncapped += n;
                if (s.MaxPlaysPerDay > 0) n = Math.Min(n, s.MaxPlaysPerDay);
                songCap += n;
                if (s.ArtistId.Length > 0 && !firstPass) artCap[s.ArtistId] = Math.Max(artCap.GetValueOrDefault(s.ArtistId), 1440 / Math.Max(ArtistRequired(s, ar), 1));
            }
            bool yhShort = false;
            if (firstPass && Active(rulesForCat, "yesterday_hour") is { IsHard: true })
            {
                // hard Yesterday's Song: an hour whose every song of the pool played in that hour yesterday cannot be filled
                var poolIds = pool.Select(x => x.Id).ToHashSet();
                var yest = ctx.SameHourByDate.GetValueOrDefault(1) ?? new HashSet<(string, int)>();
                foreach (var hour in grp.Select(e => (e.ScheduledTime?.Hour ?? e.Hour)).Distinct())
                    if (poolIds.Count > 0 && !poolIds.Except(yest.Where(y => y.Item2 == hour).Select(y => y.Item1)).Any()) yhShort = true;
            }
            int? artTotal = artCap.Count > 0 ? artCap.Values.Sum() : null;
            int cap = artTotal is int at ? Math.Min(songCap, at) : songCap;
            var limiting = firstPass ? null : artTotal is int lat && lat < songCap ? ar : tr;   // the rule that sets the ceiling
            bool priority = cat is not null && ctx.FirstPassOrder is int fpc && cat.SchedulingOrder == fpc;
            rep.Capacity.Add(new AuditCapacity
            {
                Category = cat?.ShortCode ?? grp.Key, Name = cat?.Name ?? grp.Key, Slots = grp.Count(), Songs = pool.Count, Artists = artCap.Count,
                Alternates = alt.Count, MaxBySongRules = songCap, MaxByArtistRules = artTotal, Capacity = cap, Priority = priority,
                // a shortfall only matters where the separation that sets the ceiling is enforced (hard): a later pass that
                // fills by relaxing a soft separation is working as configured
                // max plays per day is always hard: a shortfall it causes is flagged even when the title rule is soft
                Short = (cap < grp.Count() && (limiting is { IsHard: true } || (cap == songCap && songCap < songCapUncapped))) || yhShort,
            });
        }
        return rep;
    }

    // ── verdict ───────────────────────────────────────────────────────────────

    public static AuditSummary Summarize(AuditReport rep)
    {
        int hard = rep.Count("HARD-VIOLATION"), dis = rep.Disagreements.Count, unsched = rep.Count("UNSCHEDULED"), relaxed = rep.Count("RELAXED");
        int missing = rep.Count("MISSING-SONG") + rep.Count("NO-CATEGORY");
        var shortCats = rep.Capacity.Where(c => c.Short).Select(c => c.Category).ToList();
        int bestFit = rep.Count("BEST-FIT-BREAKS");
        var level = hard > 0 || dis > 0 ? "error" : missing + unsched + relaxed + bestFit + shortCats.Count > 0 ? "warn" : "ok";
        var bits = new List<string>();
        if (hard > 0) bits.Add($"{hard} hard-rule break{(hard != 1 ? "s" : "")}");
        if (dis > 0) bits.Add($"{dis} checker disagreement{(dis != 1 ? "s" : "")}");
        if (missing > 0) bits.Add($"{missing} slot{(missing != 1 ? "s" : "")} with a missing song or category");
        if (bestFit > 0) bits.Add($"{bestFit} best-fit slot{(bestFit != 1 ? "s" : "")} break hard rules");
        if (relaxed > 0) bits.Add($"{relaxed} relaxed");
        if (unsched > 0) bits.Add($"{unsched} unscheduled");
        if (shortCats.Count > 0) bits.Add("pool too small: " + string.Join(", ", shortCats));
        return new AuditSummary
        {
            Level = level, Hard = hard, Disagreements = dis, Missing = missing, Relaxed = relaxed, Unscheduled = unsched,
            AffectedByManual = rep.Count("AFFECTED-BY-MANUAL"), ManualBreaks = rep.Count("MANUAL-BREAKS"), BestFitBreaks = rep.Count("BEST-FIT-BREAKS"),
            ShortCategories = shortCats, Headline = level == "ok" ? "Rules followed" : string.Join(", ", bits),
        };
    }

    /// <summary>The summary, or null when the audit itself fails: the overseer must never break scheduling. Problems go to <paramref name="log"/>.</summary>
    public static AuditSummary? TrySummary(SqliteConnection c, Tenant station, ScheduleLog log, (DateTime Start, DateTime End)? window = null, Action<string>? logLine = null)
    {
        try
        {
            var rep = Build(c, station, log, window, detail: false);
            var sm = Summarize(rep);
            if (sm.Level != "ok") logLine?.Invoke($"Rules audit {rep.Station} {rep.Date:yyyy-MM-dd}: {sm.Headline}");
            return sm;
        }
        catch (Exception e) { logLine?.Invoke($"Rules audit failed for log {log.Id}: {e.Message}"); return null; }
    }

    // ── plain-text report ─────────────────────────────────────────────────────

    public static List<string> Findings(AuditReport rep)
    {
        var f = new List<string>();
        if (rep.Count("HARD-VIOLATION") > 0)
            f.Add($"{rep.Count("HARD-VIOLATION")} scheduler-placed songs break a HARD rule. The engine should never do this: look at the HARD-VIOLATION rows below for the rule and the evidence.");
        if (rep.Count("BEST-FIT-BREAKS") > 0)
            f.Add($"{rep.Count("BEST-FIT-BREAKS")} positions were filled by best fit and still break a hard rule (recorded when filled): no song met every rule there.");
        if (rep.Disagreements.Count > 0)
            f.Add($"{rep.Disagreements.Count} disagreements between the engine's checker and the independent check: one of them has a bug. See the Disagreements section.");
        if (rep.Count("UNSCHEDULED") > 0)
            f.Add($"{rep.Count("UNSCHEDULED")} music slots are empty. See Unscheduled slots for what blocked each.");
        foreach (var r in rep.RuleSummary.Where(r => r.Severity == "soft" && !r.Manual).Take(5))
            f.Add($"Soft rule '{r.Rule}' was relaxed in {r.Slots} slots (the pool could not satisfy it).");
        foreach (var cp in rep.Capacity.Where(c => c.Short))
            f.Add($"Category {cp.Category}: {cp.Slots} slots/day but the rules allow at most about {cp.Capacity} plays from {cp.Songs} songs / {cp.Artists} artists. Fix: add songs or artists, shorten the separation, or reduce the slots.");
        if (rep.Count("MISSING-SONG") + rep.Count("NO-CATEGORY") > 0)
            f.Add("Some slots reference a deleted song or have no category, so they could not be checked.");
        if (f.Count == 0) f.Add("No problems found: every placed song satisfies the rules in effect for its slot.");
        return f;
    }

    public static string Render(AuditReport rep)
    {
        var L = new List<string>
        {
            "# Music Director rules audit",
            $"Station: {rep.Station}   Date: {rep.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}   Log status: {rep.LogStatus}",
            $"Log generated: {(rep.LogGeneratedAt is { } g ? g.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "unknown")}   Audited: {rep.AuditedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC   (report v{AuditReport.Version}, desktop)",
            "",
            "How it was checked: every placed song was re-checked against the rules in effect for its slot, with the whole day and the neighbouring days as history and the slot's own song taken out. Title/artist separation (including artist protection links and secondary artists), daily limit and daypart were also checked by a separate calculation.",
            "",
            "## Summary",
            $"Music slots {rep.MusicSlots}, filled {rep.Filled}, unscheduled {rep.Count("UNSCHEDULED")}.",
            "Slot status: " + string.Join(", ", rep.Status.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key} {kv.Value}")),
            "(OK = no rule broken; RELAXED = soft rule(s) broken to fill the slot; HARD-VIOLATION = hard rule broken by the scheduler; BEST-FIT-BREAKS = filled by best fit with a hard rule broken, recorded then; MANUAL-* = hand-picked song (checked against everything the scheduler placed); OUTSIDE-RANGE = empty slot outside the generated range.)",
            "", "## Findings",
        };
        L.AddRange(Findings(rep).Select(x => "- " + x));
        if (rep.RuleSummary.Count > 0)
        {
            L.Add(""); L.Add("## Rules broken, by rule"); L.Add("rule | severity | slots | hand-picked?");
            L.AddRange(rep.RuleSummary.Select(r => $"{r.Rule} | {r.Severity} | {r.Slots} | {(r.Manual ? "yes" : "no")}"));
        }
        L.Add(""); L.Add("## Rules in effect");
        foreach (var rs in rep.RuleSets)
        {
            L.Add($"Category {rs.Category} on clock '{rs.Clock}' ({rs.Slots} slots), from {rs.Source}" + (rs.PriorityCategory ? ". FIRST PASS: only Yesterday's Song applies (the same song is not played in the same hour as yesterday), plus the song's own daypart and max plays per day; the log is empty, so nothing else can conflict; songs are chosen by rotation (most rested first)." : ""));
            L.AddRange(rs.Rules.Select(x => "  " + x));
        }
        L.Add(""); L.Add("## Notes");
        L.Add("- Rules about the song next to a slot (Key Mixing, BPM change, runs, mood) compare neighbouring slots: an empty slot is a gap, not a neighbour. When a later pass fills a slot, the songs next to it are re-checked with their own hard rules (the one after it with all of them, the one before it with the BPM and run rules), and this report checks the finished log again as a safety net.");
        L.Add("- Per-value rules (a value's max in a row, no segue from one value to another, separation in songs, max per hour, prior-day separation) are checked like the others; the per-hour and prior-day ones are also checked by the separate calculation.");
        L.Add("- Logs generated before this change are judged by the current rules, so an older log can read red.");
        L.Add("- Removing a middle day on the web can break a hard same-hour rule on the next day; the desktop app always unschedules from a day forward.");
        L.Add(""); L.Add("## Pool capacity (upper bound per category)");
        L.Add("category | slots | songs | artists | max plays (song rules) | max plays (artist rules) | enough?");
        L.AddRange(rep.Capacity.Select(c => $"{c.Category} | {c.Slots} | {c.Songs} | {c.Artists} | {c.MaxBySongRules} | {(c.MaxByArtistRules?.ToString() ?? "-")} | {(c.Short ? "NO" : "yes")}"));
        if (rep.Unscheduled.Count > 0)
        {
            L.Add(""); L.Add("## Unscheduled slots");
            foreach (var u in rep.Unscheduled)
                L.Add($"{u.Time} {u.Category}: {u.Reason}. Pool {u.Pool}, {u.PassingHardNow} pass hard rules now. Blocked by: {(u.BlockedBy.Count == 0 ? "nothing" : string.Join(", ", u.BlockedBy.Select(b => $"{b.Rule} ({b.Songs})")))}");
        }
        if (rep.Disagreements.Count > 0)
        {
            L.Add(""); L.Add("## Disagreements (engine vs independent check)");
            L.AddRange(rep.Disagreements.Select(d => $"{d.Time} {d.Song}: {d.Rule}: {d.Says} {d.Evidence}".TrimEnd()));
        }
        L.Add(""); L.Add("## Slot by slot"); L.Add("time | cat | status | song | artist | key | bpm | score | rules broken");
        foreach (var s in rep.Slots)
        {
            var tag = s.Status + (s.Locked ? " (locked)" : "");
            if (s.Song is { } so)
                L.Add($"{s.Time} | {s.Category} | {tag} | {so.Title} | {so.Artist ?? ""} | {so.Key} | {(so.Bpm > 0 ? so.Bpm.ToString() : "")} | {s.RotationScore} | {(s.ViolationText.Count > 0 ? string.Join("; ", s.ViolationText) : "-")}");
            else L.Add($"{s.Time} | {s.Category} | {tag} | {s.Reason}");
        }
        return string.Join("\n", L) + "\n";
    }

    /// <summary>A file name that is safe on any file system and plain ASCII.</summary>
    public static string SuggestedFileName(AuditReport rep) => SuggestedFileName(rep.Station, rep.Date);

    public static string SuggestedFileName(string station, DateOnly date)
    {
        var st = new string((station.Length > 0 ? station : "station").Select(ch => ch < 128 && (char.IsLetterOrDigit(ch) || ch is '-' or '_') ? ch : ch == ' ' ? '_' : '\0').Where(ch => ch != '\0').ToArray());
        if (st.Length == 0) st = "station";
        return $"rules-audit-{st}-{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.txt";
    }

    // ── why this song ─────────────────────────────────────────────────────────

    /// <summary>Why the slot holds the song it does: the rules the pick relaxed, and the best other candidates with the reason each lost.
    /// Re-evaluated against the day as it stands now with the entry itself taken out.</summary>
    public static ExplainResult Explain(SqliteConnection c, Tenant station, ScheduleLog log, ScheduleEntry entry, Func<Song, string?> artistName)
    {
        var ctx = Engine.BuildLogContext(c, station, log, excludeEntryId: entry.Id);
        var rows = Engine.EvaluateEntry(ctx, entry);
        int SoftCount(Engine.Evaluated r) => r.Violations.Count(v => !v.IsHard);
        bool PassesHard(Engine.Evaluated r) => r.Violations.All(v => !v.IsHard);
        double Score(Engine.Evaluated r) => Display(r.Score);
        var ranked = rows.OrderBy(r => PassesHard(r) ? 0 : 1).ThenBy(SoftCount).ThenByDescending(Score).ToList();
        var chosen = entry.SongId is null ? null : ranked.FirstOrDefault(r => r.Song.Id == entry.SongId);

        var notes = new List<string>();
        if (entry.IsLocked) notes.Add("Locked: the scheduler will not change this slot.");
        if (entry.WasManual) notes.Add("Picked by hand, not by the scheduler.");
        var storedHard = entry.RuleViolations.OfType<JsonObject>().Where(v => Rule.Str(v, "severity") == "hard").ToList();
        if (!entry.WasManual && storedHard.Count > 0) notes.Add("Filled by best fit: no song met every hard rule here, so the one breaking the fewest was used.");
        if (entry.SongId is not null && chosen is null)
            notes.Add("This song is not in the slot's category pool today (inactive, other category or held back), so it could only have been placed by hand.");
        if (entry.SongId is null)
        {
            var reason = entry.RuleViolations.OfType<JsonObject>().Where(v => Rule.Str(v, "rule") == "no_candidate").Select(v => Rule.Str(v, "reason")).FirstOrDefault(r => r.Length > 0);
            notes.Add("Nothing is scheduled here." + (reason is not null ? $" Reason when generated: {reason}." : ""));
        }

        double? best = chosen is null ? null : Score(chosen);
        var alts = new List<ExplainAlternative>();
        foreach (var r in ranked)
        {
            if (chosen is not null && r.Song.Id == entry.SongId) continue;
            var hard = r.Violations.Where(v => v.IsHard).ToList();
            var soft = r.Violations.Where(v => !v.IsHard).ToList();
            string Names(IEnumerable<Violation> vs) => string.Join(", ", vs.Select(v => v.Label.Length > 0 ? v.Label : v.RuleName).Distinct().OrderBy(x => x, StringComparer.Ordinal));
            string why;
            if (hard.Count > 0) why = "Blocked by " + Names(hard);
            else if (chosen is not null && soft.Count > SoftCount(chosen)) why = "Would break " + Names(soft);
            else if (chosen is not null && soft.Count == SoftCount(chosen) && Score(r) <= best)
            {
                string Sc(double x) => x >= NeverPlayedScore ? "never played" : Inv(x);
                why = Score(r) < best ? $"Equal rules, lower rotation score ({Sc(Score(r))} vs {Sc(best!.Value)})"
                    : $"Equal rules and the same rotation score ({Sc(best!.Value)}): the scheduler took the other song first";
            }
            else if (chosen is null) why = soft.Count == 0 ? "Eligible" : "Would break " + Names(soft);
            else why = "Also fits now; the day looked different when this slot was filled";
            alts.Add(new ExplainAlternative { Song = r.Song, Artist = artistName(r.Song), RotationScore = Score(r), Violations = r.Violations, WhyNot = why });
        }
        var cat = entry.CategoryId is not null ? ctx.Cats.GetValueOrDefault(entry.CategoryId) : null;
        return new ExplainResult
        {
            EntryId = entry.Id, Category = cat?.Name,
            Chosen = chosen?.Song, ChosenArtist = chosen is null ? null : artistName(chosen.Song), ChosenScore = best, ChosenViolations = chosen?.Violations ?? new(),
            PoolSize = rows.Count, PoolPassingAll = rows.Count(r => r.Violations.Count == 0), PoolPassingHard = rows.Count(PassesHard),
            Notes = notes, Alternatives = alts.Take(12).ToList(),
        };
    }
}
