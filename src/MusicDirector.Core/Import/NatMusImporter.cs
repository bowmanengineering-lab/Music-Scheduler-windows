using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Import;

public sealed class NatMusOptions
{
    /// <summary>The new station's name; empty = the station call letters in the backup.</summary>
    public string? StationName { get; set; }
    /// <summary>true (default): the station gets a broadcast group of its own, so its songs, artists and categories are its own library.
    /// false: the station joins the current group and adds its songs, artists and categories to that group's shared library.</summary>
    public bool OwnLibrary { get; set; } = true;
    /// <summary>Plays of the last n days before the newest play in the backup become "unscheduled plays" of the new station (0 = none).</summary>
    public int HistoryDays { get; set; } = 90;
}

public sealed class NatMusPreview
{
    public string StationCall { get; set; } = "";
    public string PlannedStationName { get; set; } = "";
    public bool NameTaken { get; set; }
    public int Categories { get; set; }
    public int Artists { get; set; }
    public int Songs { get; set; }
    public int SongsSkipped { get; set; }
    public int ArtistLinks { get; set; }
    public int SongsWithSecondaryArtists { get; set; }
    public int SongsWithDayparts { get; set; }
    public int Clocks { get; set; }
    public int ClockPositions { get; set; }
    /// <summary>Breaks and news positions that got a planned length from the clock, and how many positions could not (no gap to measure).</summary>
    public int TimedBreaks { get; set; }
    public int TimedNews { get; set; }
    public int UntimedPositions { get; set; }
    /// <summary>Planned length in seconds -> number of positions.</summary>
    public SortedDictionary<int, int> LengthCounts { get; } = new();
    public int WeekGrids { get; set; }
    public int GridSlots { get; set; }
    /// <summary>Grid setups that carry a date range in the backup (they become dated assignments), how many of those ranges are already over, and one line for each.</summary>
    public int GridDates { get; set; }
    public int GridDatesPast { get; set; }
    public List<string> GridDateLines { get; } = new();
    public int RulesMapped { get; set; }
    public int RulesUnmapped { get; set; }
    public int HistoryRowsRead { get; set; }
    public int HistoryRows { get; set; }
    public int HistoryUnmatched { get; set; }
    /// <summary>Things worth a look in the data (placeholders dropped, duplicates, assumptions made).</summary>
    public List<string> Warnings { get; } = new();
    /// <summary>What is not imported, and why.</summary>
    public List<string> Skipped { get; } = new();
    /// <summary>Every rule of the chosen rule set, as mapped or not.</summary>
    public List<string> RuleReport { get; } = new();

    public string Summary()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Station \"{PlannedStationName}\" (call letters {StationCall})" + (NameTaken ? "  - THAT NAME IS ALREADY USED" : ""));
        sb.AppendLine($"Categories {Categories}, artists {Artists} ({ArtistLinks} linked), songs {Songs} ({SongsSkipped} skipped)");
        sb.AppendLine($"Planned lengths: {TimedBreaks} breaks and {TimedNews} news positions timed" + (UntimedPositions > 0 ? $", {UntimedPositions} without a gap to measure" : "") + (LengthCounts.Count > 0 ? " (" + string.Join(", ", LengthCounts.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key / 60}:{kv.Key % 60:00} x{kv.Value}")) + ")" : ""));
        sb.AppendLine($"Clocks {Clocks} ({ClockPositions} positions), week grids {WeekGrids} (default grid: {GridSlots} of 168 hours set)");
        sb.AppendLine(GridDates == 0 ? "Grid dates: no setup carries a date range" : $"Grid dates: {GridDates} setups carry dates and become assigned dates ({GridDatesPast} of them already over: history, flagged old)");
        foreach (var l in GridDateLines.Take(40)) sb.AppendLine("  " + l);
        sb.AppendLine($"Rules: {RulesMapped} mapped, {RulesUnmapped} not mapped");
        sb.AppendLine($"Play history: {HistoryRows} plays to seed" + (HistoryRowsRead != HistoryRows ? $" ({HistoryRowsRead} read, {HistoryUnmatched} for songs that are not in the library)" : ""));
        return sb.ToString().TrimEnd();
    }
}

public sealed class NatMusResult
{
    public string StationId { get; set; } = "";
    public string StationName { get; set; } = "";
    public string GroupId { get; set; } = "";
    public bool OwnLibrary { get; set; }
    /// <summary>False when the station has no license yet (see <see cref="StationService.IsStationLicensed(SqliteConnection, string)"/>): it cannot be scheduled, printed or exported until it has.</summary>
    public bool Licensed { get; set; }
    public NatMusPreview Counts { get; set; } = new();
    public string Message => $"Created station {StationName}: {Counts.Categories} categories, {Counts.Artists} artists, {Counts.Songs} songs, {Counts.Clocks} clocks, {Counts.WeekGrids} week grids, "
        + $"{Counts.RulesMapped} rules, {Counts.HistoryRows} plays seeded." + (Licensed ? "" : " It cannot be scheduled until it is licensed; a license check was requested.");
}

/// <summary>Builds a new station from a Natural Music backup. The plan is made first, in memory (so a preview is exactly what an import does), and
/// written in one transaction: a failure leaves nothing behind. Existing stations are never touched; with "own library" the new station gets a new
/// broadcast group, so not even the library of another station is.</summary>
public sealed partial class NatMusImporter
{
    /// <summary>The tag an imported rule carries (JSON field "origin"), so an update replaces those and leaves the rules a person added.</summary>
    public const string RuleOrigin = "natural-music-import";

    public const string HistorySource = "natural-music-import";
    private const string UncategorizedMarker = "\u0001uncategorized";

    private readonly Db _db;
    public NatMusImporter(Db db) => _db = db;

    /// <summary>Called after each phase of the write ("group", "categories", ...); a test makes it throw to see the rollback.</summary>
    public Action<string>? Checkpoint { get; set; }

    // ── Plan ──────────────────────────────────────────────────────────────────

    private sealed record GridDate(WeekGrid Grid, DateOnly Start, DateOnly End);

    private sealed class Plan
    {
        public string StationCall = "";
        public string StationName = "";
        public readonly List<Category> Categories = new();
        public readonly List<Artist> Artists = new();
        public readonly List<Song> Songs = new();
        public readonly List<Clock> Clocks = new();
        public readonly List<WeekGrid> Grids = new();
        /// <summary>The dated setups of the backup: the grid made from the setup and the dates it was set for (one-time; the backup never says "every year").</summary>
        public readonly List<GridDate> GridDates = new();
        /// <summary>Setups whose dates were refused (a sentinel, garbage or an absurd span), each with the reason: never assignments.</summary>
        public readonly List<string> GridDateRejects = new();
        public JsonArray Rules = new();
        public readonly List<(string SongId, DateTime At)> History = new();
        public readonly NatMusPreview Report = new();
        public int SongsWithCutId;
        /// <summary>The Natural Music "Other" letter of a song: it becomes a keyword only when an imported rule is about that letter.</summary>
        public readonly Dictionary<Song, string> OtherOf = new();
        // the Natural Music ids behind each planned row, kept in import_keys so a later backup finds the same rows again
        public readonly Dictionary<Category, string> CategoryKey = new();
        public readonly Dictionary<Artist, List<string>> ArtistKeys = new();
        public readonly Dictionary<Song, string> SongKey = new();
        public readonly Dictionary<Clock, string> ClockKey = new();
        public string BackupDate = "";
        public int TimedBreaks, TimedNews, UntimedPositions;
        public readonly SortedDictionary<int, int> LengthCounts = new();
    }

    private static readonly string[] Palette =
    {
        "#e6194b", "#3cb44b", "#4363d8", "#f58231", "#911eb4", "#46a2c6", "#c8b900", "#f032e6", "#7aa800", "#d28fa8", "#008080", "#9a6324",
        "#c0392b", "#16a085", "#8e44ad", "#d35400", "#2c7be5", "#7f8c8d", "#e0a43c", "#27ae60", "#b8386b", "#5b9bd5", "#a0522d", "#4682b4",
    };

    private static readonly string[] Hours = { "12a", "1a", "2a", "3a", "4a", "5a", "6a", "7a", "8a", "9a", "10a", "11a", "12p", "1p", "2p", "3p", "4p", "5p", "6p", "7p", "8p", "9p", "10p", "11p" };

    /// <param name="current">The current station, for "share the current group's library": the preview then shows what the import will really do (renames, reused artists).</param>
    public NatMusPreview Preview(INatMusSource source, NatMusOptions options, Tenant? current = null, CancellationToken ct = default)
    {
        var plan = BuildPlan(source, options, ct);
        using var c = _db.Open();
        var rep = plan.Report;
        rep.NameTaken = Db.Scalar(c, "SELECT 1 FROM stations WHERE name = @n", new { n = plan.StationName }) is not null;
        bool unlicensed = options.OwnLibrary;
        if (!options.OwnLibrary)
        {
            if (current is null) rep.Warnings.Insert(0, "Sharing a library needs a station to be selected first (it names the group).");
            else
            {
                var existing = PrepareShared(c, null, plan, current.GroupId);
                rep.Artists = plan.Artists.Count(a => !existing.ContainsKey(LibraryService.ArtistNameKey(a.Name)));
                var reused = plan.Artists.Count - rep.Artists;
                if (reused > 0) rep.Warnings.Add($"{reused} artists already exist in the shared library and are reused (their links to the new artists are added, nothing else of theirs is changed).");
                var limit = Db.Scalar(c, "SELECT licensed_stations FROM broadcast_groups WHERE id = @g", new { g = current.GroupId });
                if (limit is not null) unlicensed = Db.ScalarLong(c, "SELECT COUNT(*) FROM stations s JOIN markets m ON m.id = s.market_id JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g", new { g = current.GroupId }) >= Convert.ToInt64(limit, Inv);
            }
        }
        if (unlicensed) rep.Warnings.Insert(0, "The station will be created without a license: it cannot be scheduled, printed or exported until a license is entered for its group in Admin.");
        if (rep.NameTaken) rep.Warnings.Insert(0, $"A station named \"{plan.StationName}\" already exists; pick another name.");
        return rep;
    }

    /// <summary>What a shared library needs done to the plan so that nothing of the group's clashes: categories renamed and given free codes, repeated cut numbers cleared.
    /// Returns the group's existing artists by name key (they are reused, not duplicated). Used by the preview and the import alike, so they agree.</summary>
    private static Dictionary<string, Artist> PrepareShared(SqliteConnection c, SqliteTransaction? tx, Plan plan, string groupId)
    {
        var existingArtist = new Dictionary<string, Artist>();
        foreach (var a in Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = groupId }, tx)) existingArtist.TryAdd(LibraryService.ArtistNameKey(a.Name), a);
        var codes = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = groupId }, tx);
        var usedCodes = codes.Select(x => x.ShortCode.ToUpperInvariant()).ToHashSet(); var usedNames = codes.Select(x => x.Name.ToLowerInvariant()).ToHashSet();
        foreach (var cat in plan.Categories)
        {
            if (usedNames.Contains(cat.Name.ToLowerInvariant())) cat.Name += " (" + (plan.StationCall.Length > 0 ? plan.StationCall : "NatMus") + ")";
            usedNames.Add(cat.Name.ToLowerInvariant());
            if (usedCodes.Contains(cat.ShortCode)) cat.ShortCode = FreeCode(usedCodes, cat.ShortCode);
            usedCodes.Add(cat.ShortCode);
        }
        var cuts = Db.Rows(c, "SELECT trim(cut_id) FROM songs WHERE group_id = @g AND trim(cut_id) <> ''", new { g = groupId }, tx).Select(r => r[0]!.ToString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int cleared = 0;
        foreach (var s in plan.Songs.Where(s => s.CutId.Length > 0 && cuts.Contains(s.CutId))) { s.CutId = ""; cleared++; }
        if (cleared > 0) plan.Report.Warnings.Add($"{cleared} songs have a cut number the shared library already uses; they are imported without one.");
        return existingArtist;
    }

    private Plan BuildPlan(INatMusSource source, NatMusOptions options, CancellationToken ct)
    {
        var tables = NatMusTables.Library.ToList();
        if (options.HistoryDays != 0) tables.Add(NatMusTables.History);
        source.Prepare(tables, options.HistoryDays, ct);
        var plan = new Plan();
        var rep = plan.Report;
        foreach (var problem in source.Problems) rep.Warnings.Add(problem);

        var setup = source.Table("StationSetUp").FirstOrDefault();
        plan.StationCall = setup?.S("StationCall") ?? "";
        plan.StationName = (options.StationName ?? "").Trim().Length > 0 ? options.StationName!.Trim() : plan.StationCall.Length > 0 ? plan.StationCall : "Natural Music Import";
        rep.StationCall = plan.StationCall; rep.PlannedStationName = plan.StationName;
        plan.BackupDate = setup?.S("LastBackUpDate") ?? "";

        var catMap = MapCategories(source, plan);
        ct.ThrowIfCancellationRequested();
        var (artistMap, natArtists) = MapArtists(source, plan);
        MapSongs(source, plan, catMap, artistMap, natArtists, out var songMap);
        ct.ThrowIfCancellationRequested();
        MapClocksAndGrids(source, plan, catMap);
        MapRules(source, plan);
        MapHistory(source, plan, options, songMap);

        rep.Categories = plan.Categories.Count; rep.Artists = plan.Artists.Count; rep.Songs = plan.Songs.Count;
        rep.TimedBreaks = plan.TimedBreaks; rep.TimedNews = plan.TimedNews; rep.UntimedPositions = plan.UntimedPositions;
        foreach (var (sec, n) in plan.LengthCounts) rep.LengthCounts[sec] = n;
        rep.Clocks = plan.Clocks.Count; rep.ClockPositions = plan.Clocks.Sum(x => x.Positions.Count); rep.WeekGrids = plan.Grids.Count;
        rep.GridSlots = plan.Grids.FirstOrDefault(g => g.IsDefault)?.Slots.Count(s => s is not null) ?? 0;
        rep.ArtistLinks = plan.Artists.Sum(a => a.LinkedArtistIds.Count);
        rep.SongsWithSecondaryArtists = plan.Songs.Count(s => s.SecondaryArtistIds.Count > 0);
        rep.SongsWithDayparts = plan.Songs.Count(s => s.DaypartRestrictions.Count > 0);
        rep.HistoryRows = plan.History.Count;
        return plan;
    }

    // ── Small parsers ─────────────────────────────────────────────────────────

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static int Int(string s, int fallback = 0) => int.TryParse(s.Trim(), NumberStyles.Integer, Inv, out var n) ? n : fallback;

    private static DateTime? Date(string s) => DateTime.TryParse(s, Inv, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>"h:mm" / "hh:mm" (Natural Music's hours:minutes) as minutes; null when it is not a time.</summary>
    internal static int? HoursMinutes(string s)
    {
        var m = Regex.Match(s.Trim(), @"^(\d{1,3}):(\d{2})$");
        return m.Success ? Int(m.Groups[1].Value) * 60 + Int(m.Groups[2].Value) : null;
    }

    /// <summary>"03:36" (mm:ss) or "1:02:03" (h:mm:ss) in milliseconds; 0 when empty or unreadable.</summary>
    internal static int LengthMs(string s)
    {
        var parts = s.Trim().Split(':');
        if (parts.Length is < 2 or > 3 || parts.Any(p => p.Length == 0 || !p.All(char.IsAsciiDigit))) return 0;
        var n = parts.Select(p => Int(p)).ToArray();
        var seconds = parts.Length == 2 ? n[0] * 60 + n[1] : n[0] * 3600 + n[1] * 60 + n[2];
        return seconds * 1000;
    }

    private static string Key(string s) => new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    // ── Categories ────────────────────────────────────────────────────────────

    private static Dictionary<string, Category> MapCategories(INatMusSource source, Plan plan)
    {
        var map = new Dictionary<string, Category>(StringComparer.Ordinal);
        int i = 0;
        foreach (var r in source.Table("Categories").OrderBy(x => Int(x.S("CategoryRank"), 9999)))
        {
            var code = r.S("CategoryID");
            var name = r.S("CategoryName");
            var rank = Int(r.S("CategoryRank"), 9999);
            if (code.Length == 0)
            {
                plan.Report.Skipped.Add($"Category \"{(name.Length > 0 ? name : "Uncategorized")}\": not created as a category; its songs go to the app's inactive \"??\" Uncategorized category.");
                continue;
            }
            if (map.ContainsKey(code)) { plan.Report.Warnings.Add($"Category code {code} appears twice; the first one is used."); continue; }
            var hold = name.Equals("Hold", StringComparison.OrdinalIgnoreCase);
            var notes = new List<string> { "Imported from Natural Music" };
            var extra = new List<string>();
            foreach (var (k, label) in new[] { ("SearchDepth", "search depth"), ("Shuffle", "shuffle"), ("ArtistSpread", "artist spread"), ("UseRules", "rules"), ("PreferredRest", "preferred rest") })
                if (r.S(k).Length > 0 && !r.S(k).Equals("Normal", StringComparison.OrdinalIgnoreCase) && !(k == "SearchDepth" && r.S(k) == "0")) extra.Add($"{label} {r.S(k)}");
            if (extra.Count > 0) notes.Add("(" + string.Join(", ", extra) + ")");
            var cat = new Category
            {
                Name = name.Length > 0 ? name : code, ShortCode = code.ToUpperInvariant(), Color = Palette[i++ % Palette.Length],
                SchedulingOrder = rank, IsActive = !hold, Notes = string.Join(" ", notes),
            };
            if (HoursMinutes(r.S("MinimumRest")) is { } rest) cat.RestPeriodMinutes = rest;
            if (hold) plan.Report.Warnings.Add($"Category {code} \"{name}\" is imported switched off, with its songs, so nothing from it is scheduled.");
            else if (name.StartsWith("Manual Insert", StringComparison.OrdinalIgnoreCase)) plan.Report.Warnings.Add($"Category {code} \"{name}\" is imported as an ordinary category; no clock uses it (it is for songs placed by hand).");
            if (r.S("UseRules").Equals("CountDown", StringComparison.OrdinalIgnoreCase)) plan.Report.Skipped.Add($"Category {code} \"{name}\": the countdown / specific-order play is not supported (it is imported as a normal category).");
            plan.Categories.Add(cat);
            map[code] = cat; plan.CategoryKey[cat] = code;
        }
        return map;
    }

    // ── Artists ───────────────────────────────────────────────────────────────

    private static (Dictionary<string, Artist> ByNatId, Dictionary<string, NatMusRow> NatArtists) MapArtists(INatMusSource source, Plan plan)
    {
        var byId = new Dictionary<string, Artist>(StringComparer.Ordinal);
        var byKey = new Dictionary<string, Artist>(StringComparer.Ordinal);
        var nat = new Dictionary<string, NatMusRow>(StringComparer.Ordinal);
        var rows = source.Table("Artists");
        var common = rows.Select(r => (r.S("NeverViolate"), r.S("Preferred"))).Where(p => p.Item1.Length > 0 && p.Item2.Length > 0)
            .GroupBy(p => p).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();
        int custom = 0, merged = 0;
        foreach (var r in rows)
        {
            var id = r.S("ArtistID");
            var name = LibraryService.CleanArtistName(r.S("Artist"));
            if (id.Length == 0 || name.Length == 0) continue;
            nat[id] = r;
            var key = LibraryService.ArtistNameKey(name);
            if (byKey.TryGetValue(key, out var same)) { byId[id] = same; plan.ArtistKeys[same].Add(id); merged++; continue; }
            var a = new Artist { Name = name };
            var nv = r.S("NeverViolate"); var pf = r.S("Preferred");
            if ((nv.Length > 0 || pf.Length > 0) && (nv, pf) != common)
            {
                a.Notes = $"Natural Music artist separation: never violate {(nv.Length > 0 ? nv : "-")}, preferred {(pf.Length > 0 ? pf : "-")}" + (r.S("Points").Length > 0 ? $", points {r.S("Points")}." : ".");
                custom++;
            }
            byKey[key] = a; byId[id] = a; plan.Artists.Add(a); plan.ArtistKeys[a] = new List<string> { id };
        }
        if (merged > 0) plan.Report.Warnings.Add($"{merged} artists had the same name as another one (ignoring case and spacing) and were merged.");
        if (common is { } c0)
            plan.Report.Skipped.Add($"Per-artist separation times: the app has one artist separation for the station (from the rule set). {custom} artists differ from the usual {c0.Item1}/{c0.Item2}; their own times are kept in the artist's notes only.");
        return (byId, nat);
    }

    // ── Songs ─────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, string> Tempos = new() { ["1"] = "slow", ["2"] = "medium_slow", ["3"] = "medium", ["4"] = "medium_fast", ["5"] = "fast" };
    private static readonly Dictionary<string, string> Moods = new() { ["1"] = "melancholy", ["2"] = "melancholy", ["3"] = "neutral", ["4"] = "upbeat", ["5"] = "upbeat" };
    private static readonly Dictionary<string, int> Energies = new() { ["1"] = 2, ["2"] = 3, ["3"] = 5, ["4"] = 7, ["5"] = 9 };
    private static readonly Dictionary<string, string> Genders = new() { ["M"] = "male", ["F"] = "female", ["G"] = "group", ["D"] = "duet", ["I"] = "instrumental" };

    private static void MapSongs(INatMusSource source, Plan plan, Dictionary<string, Category> catMap, Dictionary<string, Artist> artistMap, Dictionary<string, NatMusRow> natArtists,
        out Dictionary<string, Song> songMap)
    {
        var rep = plan.Report;
        songMap = new Dictionary<string, Song>(StringComparer.Ordinal);
        var styleNames = source.Table("RuleNames").Where(r => r.S("RuleType").Equals("Style", StringComparison.OrdinalIgnoreCase) && r.S("RuleID").Length > 0)
            .GroupBy(r => r.S("RuleID")).ToDictionary(g => g.Key, g => g.First().S("RuleName"), StringComparer.Ordinal);   // a name listed twice is not an error
        var otherNames = source.Table("RuleNames").Where(r => r.S("RuleType").Equals("Other", StringComparison.OrdinalIgnoreCase) && r.S("RuleID").Length > 0)
            .GroupBy(r => r.S("RuleID")).ToDictionary(g => g.Key, g => g.First().S("RuleName"), StringComparer.Ordinal);
        var dayParts = DayPartRestrictions(source);
        var apGroups = source.Table("AlsoProtect").Where(r => r.S("AlsoProtectID").Length > 0).ToDictionary(r => r.S("AlsoProtectID"), r => r.S("AlsoProtectName"), StringComparer.Ordinal);
        var extraArtists = source.Table("SongArtists").GroupBy(r => r.S("SongID")).ToDictionary(g => g.Key, g => g.Select(r => r.S("ArtistID")).Where(x => x.Length > 0).ToList(), StringComparer.Ordinal);

        var rows = source.Table("Songs").ToList();
        var unknownArtist = new Artist { Name = "Unknown Artist" };
        bool usedUnknown = false;
        // the artist an AlsoProtect group stands for: an artist of that name (before " - ..."), or a new one for a group that is none of them
        var groupArtist = new Dictionary<string, Artist>(StringComparer.Ordinal);
        var artistsByKey = plan.Artists.GroupBy(a => Key(a.Name)).ToDictionary(g => g.Key, g => g.First());
        Artist? GroupArtist(string gid)
        {
            if (groupArtist.TryGetValue(gid, out var ga)) return ga;
            if (!apGroups.TryGetValue(gid, out var gname) || gname.Length == 0) return null;
            var baseName = gname.Split(" - ")[0].Trim();
            if (!artistsByKey.TryGetValue(Key(baseName), out ga))
            {
                // a group only one artist's songs are in (Lady Antebellum's group, whose songs are by "Lady A") is that artist's own: nothing to add
                var owners = rows.Where(r => r.S("AlsoProtect1ID") == gid || r.S("AlsoProtect2ID") == gid).Select(r => artistMap.GetValueOrDefault(r.S("Artist1ID"))).Distinct().ToList();
                if (owners.Count == 1 && owners[0] is { } owner) return groupArtist[gid] = owner;
                ga = new Artist { Name = baseName, Notes = $"Made from the Natural Music protection group \"{gname}\"." };
                plan.Artists.Add(ga); artistsByKey[Key(baseName)] = ga;
                rep.Warnings.Add($"Protection group \"{gname}\" matches no artist; an artist \"{baseName}\" was made for it.");
            }
            groupArtist[gid] = ga;
            return ga;
        }
        // an artist all of whose songs carry the same group is linked to the group's artist; otherwise only those songs count for it
        var songsOfArtist = rows.Where(r => artistMap.ContainsKey(r.S("Artist1ID"))).GroupBy(r => artistMap[r.S("Artist1ID")]).ToDictionary(g => g.Key, g => g.ToList());
        var linkedWhole = new HashSet<(Artist, string)>();
        foreach (var (artist, list) in songsOfArtist)
            foreach (var gid in list.SelectMany(r => new[] { r.S("AlsoProtect1ID"), r.S("AlsoProtect2ID") }).Where(x => x.Length > 0).Distinct())
                if (list.All(r => r.S("AlsoProtect1ID") == gid || r.S("AlsoProtect2ID") == gid) && GroupArtist(gid) is { } ga && ga != artist)
                {
                    linkedWhole.Add((artist, gid));
                    if (!artist.LinkedArtistIds.Contains(ga.Id)) artist.LinkedArtistIds.Add(ga.Id);
                    if (!ga.LinkedArtistIds.Contains(artist.Id)) ga.LinkedArtistIds.Add(artist.Id);
                }
        var goldGroups = new HashSet<string>(StringComparer.Ordinal);

        var cutSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int noTitle = 0, placeholderCut = 0, dupCut = 0, noLength = 0, noArtist = 0, uncategorized = 0, unknownDaypart = 0;
        foreach (var r in rows)
        {
            var id = r.S("SongID");
            var title = r.S("Title");
            if (id.Length == 0 || title.Length == 0) { noTitle++; continue; }
            Artist? artist = artistMap.GetValueOrDefault(r.S("Artist1ID"));
            if (artist is null)
            {
                var nm = LibraryService.CleanArtistName(r.S("Artist1"));
                if (nm.Length > 0) { artistsByKey.TryGetValue(Key(nm), out artist); if (artist is null) { artist = new Artist { Name = nm }; plan.Artists.Add(artist); artistsByKey[Key(nm)] = artist; } }
                else { artist = unknownArtist; usedUnknown = true; noArtist++; }
            }
            var song = new Song { Title = title, ArtistId = artist.Id, Album = r.S("Album") };
            // other artists: the second artist, any more in SongArtists, and the artists of the protection groups the song is in
            var secondary = new List<string>();
            void AddSecondary(Artist? a) { if (a is not null && a != artist && !secondary.Contains(a.Id)) secondary.Add(a.Id); }
            AddSecondary(artistMap.GetValueOrDefault(r.S("Artist2ID")));
            foreach (var x in extraArtists.GetValueOrDefault(id) ?? new()) AddSecondary(artistMap.GetValueOrDefault(x));
            foreach (var gid in new[] { r.S("AlsoProtect1ID"), r.S("AlsoProtect2ID") }.Where(x => x.Length > 0))
            {
                if (GroupArtist(gid) is { } ga && !linkedWhole.Contains((artist, gid))) AddSecondary(ga);
                if (apGroups.GetValueOrDefault(gid, "").Contains(" - ")) goldGroups.Add(gid);
            }
            song.SecondaryArtistIds = secondary;

            var catCode = r.S("Category");
            if (catCode.Length > 0 && catMap.TryGetValue(catCode, out var cat)) { song.CategoryId = cat.Id; song.IsActive = cat.IsActive; }
            else
            {
                song.CategoryId = UncategorizedMarker; song.IsActive = false; uncategorized++;
                if (catCode.Length > 0) rep.Warnings.Add($"Song {id} \"{title}\" has category {catCode}, which is not in the Categories table; it goes to Uncategorized.");
            }
            var cut = r.S("Source");
            if (cut.Length > 0 && cut.All(ch => ch is 'x' or 'X')) { cut = ""; placeholderCut++; }
            if (cut.Length > 0 && !cutSeen.Add(cut)) { dupCut++; cut = ""; }
            song.CutId = cut;
            song.DurationMs = LengthMs(r.S("Length"));
            if (song.DurationMs == 0) noLength++;
            if (r.S("Intro").Length > 0 && int.TryParse(r.S("Intro"), NumberStyles.Integer, Inv, out var introSec) && introSec >= 0) song.IntroDurationMs = introSec * 1000;
            song.ReleaseYear = Int(r.S("Year"));
            if (song.ReleaseYear is >= 1900 and <= 2100) song.Decade = (song.ReleaseYear / 10 % 10 * 10).ToString("00", Inv) + "s"; else song.ReleaseYear = 0;
            if (Date(r.S("EntryDate")) is { } added) song.AddedDate = added;
            var tempo = r.S("TempoIn");
            if (Tempos.TryGetValue(tempo, out var tv)) song.Tempo = tv;
            if (Moods.TryGetValue(r.S("Mood"), out var mv)) song.Mood = mv;
            if (Energies.TryGetValue(r.S("Intensity"), out var ev)) song.Energy = ev;
            if (Genders.TryGetValue(r.S("Gender").ToUpperInvariant(), out var gv)) song.Gender = gv;
            var style = r.S("Style");
            if (style.Length > 0 && styleNames.TryGetValue(style, out var sn)) song.Genre = sn;
            var keywords = new List<string>();
            if (r.S("Theme").Length > 0) keywords.Add(r.S("Theme").ToLowerInvariant());
            song.Keywords = keywords;
            if (r.S("Other").Length > 0) plan.OtherOf[song] = r.S("Other");
            var dp = r.S("DayPart");
            if (dp.Length > 0)
            {
                if (dayParts.TryGetValue(dp, out var blocked)) song.DaypartRestrictions = blocked.Select(b => new DaypartRestriction { Day = b.Day, Hour = b.Hour }).ToList();
                else unknownDaypart++;
            }
            song.PlayCountTotal = Int(r.S("PlayCount"));
            if (Date(r.S("LastPlayDate")) is { } lp) { song.LastScheduledAt = lp; song.LastAiredAt = lp; }
            var notes = new List<string> { $"Natural Music song {id}" };
            if (r.S("EndType").Length > 0) notes.Add("end: " + r.S("EndType") + (r.S("FadeLength").Length > 0 ? $" ({r.S("FadeLength")}s fade)" : ""));
            if (r.S("Other").Length > 0 && otherNames.TryGetValue(r.S("Other"), out var on)) notes.Add(on);
            if (r.S("Source2").Length > 0) notes.Add("second cut " + r.S("Source2"));
            if (r.S("LinerNote").Length > 0) notes.Add(r.S("LinerNote"));
            song.Notes = string.Join("; ", notes);
            plan.Songs.Add(song); songMap[id] = song; plan.SongKey[song] = id;
        }
        if (usedUnknown) plan.Artists.Add(unknownArtist);
        rep.SongsSkipped = noTitle;
        if (noTitle > 0) rep.Warnings.Add($"{noTitle} song rows have no title (placeholders) and were left out.");
        if (placeholderCut > 0) rep.Warnings.Add($"{placeholderCut} songs have the placeholder cut number \"xxxxxxx\"; they are imported without a cut number.");
        if (dupCut > 0) rep.Warnings.Add($"{dupCut} songs repeat another song's cut number; the repeats are imported without one.");
        if (noLength > 0) rep.Warnings.Add($"{noLength} songs have no length.");
        if (noArtist > 0) rep.Warnings.Add($"{noArtist} songs have no artist and go to \"Unknown Artist\".");
        if (uncategorized > 0) rep.Warnings.Add($"{uncategorized} songs have no category; they are imported switched off in the \"??\" Uncategorized category.");
        if (unknownDaypart > 0) rep.Warnings.Add($"{unknownDaypart} songs name a daypart letter that is not defined; no daypart limit was set for them.");
        if (goldGroups.Count > 0)
            rep.Skipped.Add($"{goldGroups.Count} protection groups for a subset of one artist's songs (\"... - gold titles\" / \"patriotic titles\"): the app protects the artist as a whole, so only the other artists on those songs are carried over.");
        var cdr = rows.Count(r => Int(r.S("CountDownRank")) > 0);
        if (cdr > 0) rep.Skipped.Add($"{cdr} songs have a countdown rank; the countdown order is not supported.");
        rep.Skipped.Add("Song fields with no place in the app: packet, rights/publisher, web fields, research and like/burn ratings, chart weeks, tempo out.");
    }

    /// <summary>DayPart letter to the (day, hour) pairs where its songs must not play (Natural Music marks the hours with an X; days 1-7 are Monday to Sunday).</summary>
    private static Dictionary<string, List<(int Day, int Hour)>> DayPartRestrictions(INatMusSource source)
    {
        var map = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
        foreach (var r in source.Table("DayParts"))
        {
            var letter = r.S("DayPartID");
            var day = Int(r.S("Day"));
            if (letter.Length == 0 || day is < 1 or > 7) continue;
            if (!map.TryGetValue(letter, out var list)) map[letter] = list = new List<(int, int)>();
            for (int h = 0; h < 24; h++) if (r.S(Hours[h]).Length > 0 && r.S(Hours[h]) != "0" && !r.S(Hours[h]).Equals("False", StringComparison.OrdinalIgnoreCase)) list.Add((day - 1, h));
        }
        return map;
    }

    // ── Clocks and week grids ─────────────────────────────────────────────────

    private static void MapClocksAndGrids(INatMusSource source, Plan plan, Dictionary<string, Category> catMap)
    {
        var rep = plan.Report;
        var clockMap = new Dictionary<string, Clock>(StringComparer.Ordinal);
        int blankRows = 0, breakWithCat = 0, odd = 0, noCat = 0;
        foreach (var g in source.Table("Clocks").Where(r => r.S("ClockID").Length > 0).GroupBy(r => r.S("ClockID"), StringComparer.Ordinal))
        {
            var rows = g.OrderBy(r => Int(r.S("EventID"))).ToList();
            var title = rows.Where(r => Int(r.S("EventID")) == 0).Select(r => r.S("ClockText")).FirstOrDefault(t => t.Length > 0) ?? "";
            var clock = new Clock { Name = title.Length > 0 ? $"{title} ({g.Key})" : g.Key, Description = $"Natural Music clock {g.Key}", IsActive = true };
            int order = 0;
            foreach (var r in rows.Where(r => Int(r.S("EventID")) != 0))
            {
                var text = r.S("ClockText");
                var cat = r.S("Category");
                var ms = Regex.Match(r.S("MinSec"), @"^(\d{1,2}):(\d{2})$");
                if (!ms.Success || Int(ms.Groups[1].Value) > 59 || Int(ms.Groups[2].Value) > 59) { odd++; continue; }
                var offset = Int(ms.Groups[1].Value) * 60 + Int(ms.Groups[2].Value);
                ClockPosition? pos = null;
                if (cat.Length > 0)
                {
                    if (!catMap.TryGetValue(cat, out var c)) { noCat++; continue; }
                    pos = new ClockPosition { PositionType = "music", CategoryId = c.Id };
                    if (text.Equals("BREAK", StringComparison.OrdinalIgnoreCase)) breakWithCat++;
                }
                else if (text.Equals("BREAK", StringComparison.OrdinalIgnoreCase)) pos = new ClockPosition { PositionType = "spot_break" };
                else if (text.Equals("NEWS", StringComparison.OrdinalIgnoreCase)) pos = new ClockPosition { PositionType = "news" };
                else if (text.Length == 0) { blankRows++; continue; }
                else { odd++; continue; }
                pos.ClockId = clock.Id; pos.OrderIndex = order++; pos.OffsetSeconds = offset;
                clock.Positions.Add(pos);
            }
            ApplyPlannedLengths(clock, plan);
            clockMap[g.Key] = clock; plan.ClockKey[clock] = g.Key;
            plan.Clocks.Add(clock);
        }
        // the same name twice would be confusing in the clock list
        foreach (var dup in plan.Clocks.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            foreach (var c in dup.Skip(1).Select((c, i) => (c, i))) c.c.Name += $" #{c.i + 2}";
        if (blankRows > 0) rep.Warnings.Add($"{blankRows} clock rows have neither a category nor a text (empty slots) and were left out.");
        if (breakWithCat > 0) rep.Warnings.Add($"{breakWithCat} clock rows have a category and the text BREAK; they are imported as music slots (no break added).");
        if (noCat > 0) rep.Warnings.Add($"{noCat} clock rows name a category that does not exist; they were left out.");
        if (odd > 0) rep.Warnings.Add($"{odd} clock rows could not be read (odd time or unknown text) and were left out.");
        rep.Skipped.Add("Clock details with no equivalent: optional slots, openers, artist blocks, the break length (a break uses the app's default length).");

        // week grids: every setup of the Clocks grid; "Normal" is the default, the other non-holiday-looking one is kept as an ordinary grid
        var hs = source.Table("HourSettings").Where(r => r.S("SettingType").Equals("Clocks", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var g in hs.GroupBy(r => r.S("SettingName"), StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0))
        {
            var grid = new WeekGrid { Name = g.Key, IsDefault = g.Key.Equals("Normal", StringComparison.OrdinalIgnoreCase), Description = "Natural Music setup \"" + g.Key + "\"" };
            grid.IsHoliday = !grid.IsDefault && !g.Key.StartsWith("Normal", StringComparison.OrdinalIgnoreCase);
            var slots = Enumerable.Repeat<string?>(null, 168).ToList();
            foreach (var r in g)
            {
                var day = Int(r.S("Day"));
                if (day is < 1 or > 7) continue;
                for (int h = 0; h < 24; h++)
                {
                    var cid = r.S(Hours[h]);
                    if (cid.Length == 0) continue;
                    if (clockMap.TryGetValue(cid, out var cl)) slots[(day - 1) * 24 + h] = cl.Id;
                    else rep.Warnings.Add($"Grid \"{g.Key}\" uses clock {cid}, which does not exist; that hour is left empty.");
                }
            }
            grid.Slots = slots;
            plan.Grids.Add(grid);
            // a setup that carries dates (the setup's own rows, or a ClockGrid row naming it) was made for those days
            var dated = g.Concat(source.Table("HourSettings").Where(r => r.S("SettingType").Equals("ClockGrid", StringComparison.OrdinalIgnoreCase) && r.S("SettingName").Equals(g.Key, StringComparison.OrdinalIgnoreCase)));
            var span = SetupDates(dated, out var why);
            if (span is { } sp) plan.GridDates.Add(new GridDate(grid, sp.Start, sp.End));
            else if (why is not null) { plan.GridDateRejects.Add($"{g.Key}: dates not used ({why})"); rep.Skipped.Add($"Grid dates of \"{g.Key}\" not used: {why}"); }
        }
        if (!plan.Grids.Any(x => x.IsDefault) && plan.Grids.Count > 0) { plan.Grids[0].IsDefault = true; plan.Grids[0].IsHoliday = false; rep.Warnings.Add($"No \"Normal\" grid; \"{plan.Grids[0].Name}\" is the default."); }
        else if (plan.Grids.Count == 0) rep.Warnings.Add("The backup has no clock grid (HourSettings); no week grid was made.");
        if (plan.Grids.Count > 0) rep.Warnings.Add("Days 1-7 of the grids are read as Monday to Sunday (the weekend clocks sit on days 6 and 7).");
        if (plan.Grids.Count(x => x.IsHoliday) > 0)
            rep.Warnings.Add($"{plan.Grids.Count(x => x.IsHoliday)} named setups (holidays, specials) are imported as holiday week grids; none is switched on for any date.");
        foreach (var r in source.Table("HourSettings").Where(r => r.S("SettingType").Equals("ClockGrid", StringComparison.OrdinalIgnoreCase) && r.S("SettingName").Length > 0))
        {
            if (SetupDates(new[] { r }, out _) is not null) continue;   // dated: it is an assignment above
            var def = plan.Grids.FirstOrDefault(x => x.IsDefault);
            if (def is null || !def.Name.Equals(r.S("SettingName"), StringComparison.OrdinalIgnoreCase))
                rep.Warnings.Add($"The backup's ClockGrid setting names \"{r.S("SettingName")}\" as the grid in use (it carries no dates); the default grid here is \"{def?.Name}\". Make \"{r.S("SettingName")}\" the default on the Log Grid page if that is the one on air.");
        }
        foreach (var gd in plan.GridDates)
        {
            bool past = gd.End < DateOnly.FromDateTime(DateTime.Today);
            rep.GridDates++; if (past) rep.GridDatesPast++;
            rep.GridDateLines.Add($"{gd.Grid.Name}: {gd.Start.ToString("MMM d, yyyy", Inv)}" + (gd.End != gd.Start ? $" - {gd.End.ToString("MMM d, yyyy", Inv)}" : "") + (past ? "  (over: history)" : ""));
        }
        if (source.Table("HourSettings").Any(r => r.S("SettingType").Equals("No-Repeat", StringComparison.OrdinalIgnoreCase) && Hours.Any(h => r.S(h).Length > 0)))
            rep.Skipped.Add("No-Repeat hour settings are not imported.");
    }

    /// <summary>The date range a setup was made for: the earliest start and the latest end over its rows (a row with only one of the two dates is that single day). Null when no row has a
    /// usable date; rejected says why when a date was refused: before 2000 or after 2100 (a sentinel such as Access's 1899-12-30 zero date, or garbage), an end before its start, or a
    /// span over 370 days (a one-time range that long is not a special day; the backup never says "yearly"). One bad row refuses the whole setup.</summary>
    private static (DateOnly Start, DateOnly End)? SetupDates(IEnumerable<NatMusRow> rows, out string? rejected)
    {
        rejected = null;
        DateOnly? lo = null, hi = null;
        foreach (var r in rows)
        {
            var a = Date(r.S("SettingStartDate")); var b = Date(r.S("SettingEndDate"));
            if (a is null && b is null) continue;
            foreach (var x in new[] { a, b })
                if (x is { } v && (v.Year < 2000 || v.Year > 2100)) { rejected = $"{v:yyyy-MM-dd} is outside 2000-2100 (a placeholder date)"; return null; }
            var s = DateOnly.FromDateTime((a ?? b)!.Value); var e = DateOnly.FromDateTime((b ?? a)!.Value);
            if (e < s) { rejected = $"the end {e:yyyy-MM-dd} is before the start {s:yyyy-MM-dd}"; return null; }
            if (e.DayNumber - s.DayNumber + 1 > 370) { rejected = $"{s:yyyy-MM-dd} to {e:yyyy-MM-dd} is longer than 370 days"; return null; }
            if (lo is null || s < lo) lo = s;
            if (hi is null || e > hi) hi = e;
        }
        if (lo is { } l && hi is { } h && h.DayNumber - l.DayNumber + 1 > 370) { rejected = $"{l:yyyy-MM-dd} to {h:yyyy-MM-dd} is longer than 370 days"; return null; }
        return lo is { } l2 && hi is { } h2 ? (l2, h2) : null;
    }

    /// <summary>The import_keys key of an imported assignment: the setup name and its dates. Once recorded it is never imported again, even if the person removed the assignment.</summary>
    private static string GridDateKey(GridDate gd) => $"{gd.Grid.Name}|{gd.Start:yyyy-MM-dd}|{gd.End:yyyy-MM-dd}";

    /// <summary>The assignment the import makes for a dated setup (one-time, tagged so only imports ever touch it).</summary>
    private static GridAssignment NewAssignment(string stationId, string gridId, GridDate gd) => new()
    {
        StationId = stationId, GridId = gridId, StartDate = gd.Start, EndDate = gd.End, RepeatYearly = false,
        Note = "Natural Music setup \"" + gd.Grid.Name + "\"", Origin = GridAssignment.NaturalMusicOrigin,
    };

    // ── Planned lengths of breaks and news ───────────────────────────────────

    /// <summary>The caps an earlier build put on derived lengths (10 minutes, 5 for the last position). Lengths now are the full planned gap; a length equal to what the old cap would have
    /// made is still the import's own state and is corrected by a retrofit or a clocks update.</summary>
    internal const int OldMaxPlannedSeconds = 600, OldMaxLastPlannedSeconds = 300;

    /// <summary>The planned length of the position at <paramref name="i"/> (a break or news) in seconds, from the clock itself: the start of the next position in play order (EventID order)
    /// minus its own, in full; the last position runs to the end of the hour. Never past the end of the hour, never negative. Null when there is no length to derive: the next position starts
    /// at the same time or earlier (a break followed by music at the same minute and second has no gap to measure), or the position is at or past the end of the hour.</summary>
    internal static int? PlannedSeconds(IReadOnlyList<ClockPosition> ps, int i)
    {
        var own = ps[i].OffsetSeconds;
        var rest = 3600 - own;
        if (rest <= 0) return null;
        if (i + 1 < ps.Count)
        {
            var gap = ps[i + 1].OffsetSeconds - own;
            return gap > 0 ? Math.Min(gap, rest) : null;
        }
        return rest;
    }

    /// <summary>What an earlier build derived for the same position (the gap capped at 10 minutes, the last one at 5).</summary>
    internal static int? OldCappedSeconds(IReadOnlyList<ClockPosition> ps, int i)
        => PlannedSeconds(ps, i) is { } full ? Math.Min(full, i + 1 < ps.Count ? OldMaxPlannedSeconds : OldMaxLastPlannedSeconds) : null;

    /// <summary>Gives each break and news position of the clock its planned length (the app's own duration field, <c>break_duration_ms</c>; news is also flagged as a break so the clock's
    /// timing counts it). The scheduler itself places every slot at its clock offset, so the logs already advance by these lengths; the field is what the clock's timing, its dial and the
    /// FAAI breaknote length use.</summary>
    private static void ApplyPlannedLengths(Clock clock, Plan plan)
    {
        var ps = clock.Positions.OrderBy(p => p.OrderIndex).ToList();
        for (int i = 0; i < ps.Count; i++)
        {
            if (ps[i].PositionType is not ("spot_break" or "news")) continue;
            if (PlannedSeconds(ps, i) is not { } sec) { plan.UntimedPositions++; continue; }
            ps[i].BreakDurationMs = sec * 1000;
            if (ps[i].PositionType == "news") { ps[i].IsBreak = true; plan.TimedNews++; } else plan.TimedBreaks++;
            plan.LengthCounts[sec] = plan.LengthCounts.GetValueOrDefault(sec) + 1;
        }
    }

    // ── Rules ─────────────────────────────────────────────────────────────────

    private static void MapRules(INatMusSource source, Plan plan)
    {
        var rep = plan.Report;
        var rules = source.Table("Rules");
        var sets = rules.Select(r => r.S("RuleSet")).Where(x => x.Length > 0).Distinct().OrderBy(x => Int(x)).ToList();
        var arr = new JsonArray();
        plan.Rules = arr;
        if (sets.Count == 0) { rep.Warnings.Add("The backup has no rules; the new station starts with the app's default rules."); return; }
        // the rule set the "Normal" Rules grid uses most hours of the week
        var use = new Dictionary<string, int>();
        foreach (var r in source.Table("HourSettings").Where(r => r.S("SettingType").Equals("Rules", StringComparison.OrdinalIgnoreCase) && r.S("SettingName").Equals("Normal", StringComparison.OrdinalIgnoreCase)))
            foreach (var h in Hours) { var v = r.S(h); if (v.Length > 0) use[v] = use.GetValueOrDefault(v) + 1; }
        var chosen = use.Where(kv => sets.Contains(kv.Key)).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault() ?? sets[0];
        rep.RuleReport.Add($"Rule set {chosen} is used (the one the Normal rules grid uses most: {use.GetValueOrDefault(chosen)} of 168 hours); the other sets ({string.Join(", ", sets.Where(s => s != chosen))}) are not imported.");
        string[] knownTypes = { "Artist", "Song Version", "Prior Day", "Gender", "Tempo", "Mood", "Intensity", "Style", "Other", "Circulation" };
        string[] knownRestr = { "Minimum Separation", "Max-in-a-Row", "No-Segue-To", "Max-per-Hour", "Prior-Day Separation", "DayPart", "Hour" };
        string Canon(string x, string[] known) => known.FirstOrDefault(k => k.Equals(x, StringComparison.OrdinalIgnoreCase)) ?? x;   // the backup's spelling and case vary
        var names = new Dictionary<(string, string), string>();
        foreach (var r in source.Table("RuleNames")) names.TryAdd((Canon(r.S("RuleType"), knownTypes), r.S("RuleID")), r.S("RuleName"));
        var styleNames = source.Table("RuleNames").Where(r => Canon(r.S("RuleType"), knownTypes) == "Style" && r.S("RuleID").Length > 0).GroupBy(r => r.S("RuleID")).ToDictionary(g => g.Key, g => g.First().S("RuleName").Trim(), StringComparer.Ordinal);
        var otherNames = source.Table("RuleNames").Where(r => Canon(r.S("RuleType"), knownTypes) == "Other" && r.S("RuleID").Length > 0).GroupBy(r => r.S("RuleID")).ToDictionary(g => g.Key, g => g.First().S("RuleName").Trim(), StringComparer.Ordinal);
        var otherUsed = new HashSet<string>(StringComparer.Ordinal);

        // the library's attribute behind a Natural Music rule's RuleType + RuleID (what MapSongs stored)
        (string Attr, string Value)? ValueOf(string type, string id) => type switch
        {
            "Gender" when Genders.TryGetValue(id.ToUpperInvariant(), out var g) => ("gender", g),
            "Tempo" when Tempos.TryGetValue(id, out var t) => ("tempo", t),
            "Intensity" when Energies.TryGetValue(id, out var e) => ("energy", e.ToString(Inv)),
            "Style" when styleNames.TryGetValue(id, out var st) => ("genre", st),
            "Other" when otherNames.TryGetValue(id, out var ot) && ot.Length > 0 => ("keyword", ot.ToLowerInvariant()),
            _ => null,
        };
        int? Count(string x) => x.Length > 0 && int.TryParse(x, NumberStyles.Integer, Inv, out var n) && n > 0 ? n : null;
        int Prio(string points) => Math.Clamp((Count(points) ?? 500) / 10, 1, 99);

        var hardRules = new List<JsonObject>(); var softRules = new List<(int Prio, JsonObject Rule)>();
        var made = new HashSet<string>();   // one rule per distinct kind, subject, limit and hardness: a row repeated in the backup makes no second rule
        int duplicates = 0;
        static JsonObject Tag(JsonObject o) { o["origin"] = RuleOrigin; return o; }
        string Key(Rule r) => $"{r.Type}|{r.Attr}|{r.Value}|{r.To}|{r.Max}|{r.Min}|{r.Minutes}|{r.IsHard}";
        bool Hard(Rule r) { r.IsHard = true; r.Enabled = true; r.Priority = 1000; if (!made.Add(Key(r))) { duplicates++; return false; } hardRules.Add(Tag(r.ToJson())); return true; }
        bool Soft(Rule r, string points) { r.IsHard = false; r.Enabled = true; r.Priority = Prio(points); if (!made.Add(Key(r))) { duplicates++; return false; } softRules.Add((r.Priority.Value, Tag(r.ToJson()))); return true; }
        int serial = 0;
        string Id(string kind) => $"nm_{kind}_{++serial}";

        bool artistDone = false, songDone = false;
        foreach (var r in rules.Where(x => x.S("RuleSet") == chosen))
        {
            var type = Canon(r.S("RuleType"), knownTypes); var rid = r.S("RuleID"); var restr = Canon(r.S("RestrictionType"), knownRestr);
            int dupBefore = duplicates;
            var nv = r.S("NeverViolate"); var pf = r.S("Preferred"); var pts = r.S("Points");
            var vname = names.GetValueOrDefault((type, rid), "");
            var what = $"{type}{(rid.Length > 0 ? " " + (vname.Length > 0 ? $"{rid} ({vname})" : rid) : "")} {restr}: never {(nv.Length > 0 ? nv : "-")}, preferred {(pf.Length > 0 ? pf : "-")}, points {pts}";
            string? mapped = null, why = null;
            if (type == "Artist" && restr == "Minimum Separation" && !artistDone && (HoursMinutes(nv) ?? HoursMinutes(pf)) is { } am)
            {
                Hard(new Rule { Id = "artist_sep", Type = "artist_sep", Label = "Artist Separation", Minutes = am });
                artistDone = true; mapped = $"Artist Separation {am} minutes (hard)" + (HoursMinutes(nv) is null ? " (the preferred time; no never-violate time)" : "") + (HoursMinutes(nv) is not null && pf.Length > 0 ? "; the preferred time is not used" : "");
            }
            else if (type == "Song Version" && restr == "Minimum Separation" && !songDone && (HoursMinutes(nv) ?? HoursMinutes(pf)) is { } sm)
            {
                Hard(new Rule { Id = "title_sep", Type = "title_sep", Label = "Title Separation", Minutes = sm });
                songDone = true; mapped = $"Title Separation {sm} minutes (hard)";
            }
            else if ((type == "Prior Day" && restr == "Minimum Separation") || (type == "Artist" && restr == "Prior-Day Separation"))
            {
                // the same song (or artist) is not within that many minutes of the same clock time on the day before; never-violate = hard, preferred = soft
                var kind = type == "Prior Day" ? "yesterday_window" : "artist_yesterday";
                var label = type == "Prior Day" ? "Prior Day Separation" : "Artist Prior Day";
                var parts = new List<string>();
                if (HoursMinutes(nv) is { } hm && hm > 0 && Hard(new Rule { Id = Id(kind), Type = kind, Label = label, Minutes = hm })) parts.Add($"{label} {hm} min (hard)");
                if (HoursMinutes(pf) is { } sm2 && sm2 > 0 && Soft(new Rule { Id = Id(kind), Type = kind, Label = label + " (preferred)", Minutes = sm2 }, pts)) parts.Add($"{label} {sm2} min (soft)");
                if (parts.Count > 0) mapped = string.Join(" + ", parts);
                else if (duplicates > dupBefore) mapped = "the same as an earlier row: no second rule made";
                else why = "no time given";
            }
            else if (type is "Gender" or "Tempo" or "Mood" or "Intensity" or "Style" or "Other" && restr is "Max-in-a-Row" or "Minimum Separation" or "Max-per-Hour" or "No-Segue-To")
            {
                var av = ValueOf(type, rid);
                if (av is null) why = type == "Mood"
                    ? "the app's mood has five unordered kinds (upbeat, neutral, melancholy, intense, romantic), not a five-step scale: Natural Music's steps 1 and 2 (and 4 and 5) would merge, so no exact rule exists"
                    : $"the library has no attribute for {type} {rid}";
                else
                {
                    var (attr, value) = av.Value;
                    var shown = vname.Length > 0 ? vname.Trim() : value;
                    var parts = new List<string>();
                    if (restr == "No-Segue-To")
                    {
                        // the value that must not follow is named in the Preferred (or Never) column; the threshold columns are not used by this restriction
                        var toId = pf.Length > 0 ? pf : nv;
                        var to = toId.Length > 0 ? ValueOf(type, toId) : null;
                        if (to is null) why = "cannot tell which value must not follow (" + (toId.Length > 0 ? toId : "none given") + ")";
                        else
                        {
                            var rule = new Rule { Id = Id("no_segue"), Type = "no_segue", Label = $"{type} {shown} not before {names.GetValueOrDefault((type, toId), to.Value.Value).Trim()}", Attr = attr, Value = value, To = to.Value.Value };
                            if (Soft(rule, pts)) parts.Add($"{shown} is not followed by {to.Value.Value} (soft)");   // the real data has no never-violate value for it: the weight (points) is all there is, so it is soft
                        }
                    }
                    else
                    {
                        string kind = restr switch { "Max-in-a-Row" => "value_run", "Max-per-Hour" => "value_per_hour", _ => "value_sep" };
                        string unit = restr switch { "Max-in-a-Row" => "in a row", "Max-per-Hour" => "per hour", _ => "songs apart" };
                        Rule Make(int n, string sfx) => new()
                        {
                            Id = Id(kind), Type = kind, Attr = attr, Value = value, Max = kind == "value_sep" ? 0 : n, Min = kind == "value_sep" ? n : 0,
                            Label = $"{type} {shown} {(kind == "value_sep" ? "min" : "max")} {n} {unit}{sfx}",
                        };
                        if (Count(nv) is { } never && Hard(Make(never, ""))) parts.Add($"{(kind == "value_sep" ? "min" : "max")} {never} {unit} (hard)");
                        if (Count(pf) is { } pref && pref != Count(nv) && Soft(Make(pref, " (preferred)"), pts)) parts.Add($"{(kind == "value_sep" ? "min" : "max")} {pref} {unit} (soft)");
                        if (parts.Count == 0 && duplicates > dupBefore) parts.Add("same as an earlier row: no second rule made");
                        else if (parts.Count == 0) why = "no limit given";
                        else if (kind == "value_sep") parts.Add($"original never={(nv.Length > 0 ? nv : "-")}, preferred={(pf.Length > 0 ? pf : "-")}: read as numbers of songs apart (assumed songs, not hours)");
                        if (type == "Other" && parts.Count > 0) otherUsed.Add(rid);
                    }
                    if (parts.Count > 0) mapped = $"{attr}={value}: {string.Join(" + ", parts)}";
                }
            }
            else why = type == "Circulation"
                ? "Circulation by daypart or hour has no safe reading in the data (never-violate is lower than preferred and no unit is given), so it was left out rather than guessed"
                : "no equivalent rule type";
            if (mapped is not null) { rep.RulesMapped++; rep.RuleReport.Add($"MAPPED  {what}  ->  {mapped}"); }
            else { rep.RulesUnmapped++; rep.RuleReport.Add($"NOT MAPPED  {what}  ({why})"); }
        }
        foreach (var letter in otherUsed)
        {
            var kw = otherNames.GetValueOrDefault(letter, "").ToLowerInvariant();
            if (kw.Length == 0) continue;
            int n = 0;
            foreach (var (song, l) in plan.OtherOf) if (l == letter) { if (!song.Keywords.Contains(kw)) song.Keywords.Add(kw); n++; }
            rep.RuleReport.Add($"Songs with Other = {letter} get the keyword \"{kw}\" ({n} songs), which the rules above use.");
        }
        if (rules.Any(x => x.S("RuleSet") == chosen)) rep.Skipped.Add("Song mood is approximated to the app's five moods (1-2 melancholy, 3 neutral, 4-5 upbeat) and cannot carry a rule exactly.");
        foreach (var h in hardRules) arr.Add(h);
        foreach (var (_, rule) in softRules.OrderBy(x => x.Prio)) arr.Add(rule);   // the rule list's order is the relaxation order: lowest priority first
        if (plan.Songs.Any(x => x.DaypartRestrictions.Count > 0))
            arr.Add(Tag(new Rule { Id = "daypart", Type = "daypart", Label = "Daypart Restrictions", Enabled = true, IsHard = true, Priority = 1002 }.ToJson()));
        rep.Skipped.Add("Rule sets are per hour in Natural Music; the app has one rule list per station, so only the main rule set is used.");
    }

    // ── History ───────────────────────────────────────────────────────────────

    private static void MapHistory(INatMusSource source, Plan plan, NatMusOptions options, Dictionary<string, Song> songMap)
    {
        if (options.HistoryDays == 0) return;
        var rep = plan.Report;
        var rows = source.Table(NatMusTables.History);
        var parsed = new List<(string Id, DateTime At)>(rows.Count);
        int implausible = 0;
        var latest = DateTime.Now.AddDays(1);
        foreach (var r in rows)
            if (Date(r.S("HistDateTime")) is { } at && r.S("HistSongID").Length > 0)
            {
                // a blank date shows up as 1899-12-30 and a typo as a date far ahead: neither may decide where "the last n days" start
                if (at.Year <= 1900 || at > latest) { implausible++; continue; }
                parsed.Add((r.S("HistSongID"), at));
            }
        if (implausible > 0) rep.Warnings.Add($"{implausible} history rows have an impossible date (before 1901 or in the future) and were ignored.");
        if (parsed.Count == 0) return;
        DateTime? from = options.HistoryDays > 0 ? parsed.Max(p => p.At).Date.AddDays(-options.HistoryDays) : null;
        var seen = new HashSet<(string, DateTime)>();
        foreach (var (id, at) in parsed)
        {
            if (from is not null && at < from) continue;
            if (!songMap.TryGetValue(id, out var song)) { rep.HistoryUnmatched++; continue; }
            if (seen.Add((song.Id, at))) plan.History.Add((song.Id, at));
        }
        rep.HistoryRowsRead = parsed.Count(p => from is null || p.At >= from);
        var newest = parsed.Max(p => p.At);
        rep.Warnings.Add($"The plays keep their original dates (the newest is {newest:yyyy-MM-dd}); a play that old holds nothing back in today's rotation, but the songs' last-played dates and play counts are right.");
    }

    // ── Write ─────────────────────────────────────────────────────────────────

    public NatMusResult Import(INatMusSource source, Tenant? current, NatMusOptions options, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!options.OwnLibrary && current is null) throw new DomainException("Sharing a library needs a station to be selected first (it names the group); pick one, or import into a library of its own.");
        progress?.Report("Reading the backup...");
        var plan = BuildPlan(source, options, ct);
        var name = plan.StationName;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        if (Db.Scalar(c, "SELECT 1 FROM stations WHERE name = @n", new { n = name }, tx) is not null) throw new DomainException($"A station named \"{name}\" already exists.");

        string groupId; string marketId;
        if (options.OwnLibrary)
        {
            var gname = name; int n = 2;
            while (Db.Scalar(c, "SELECT 1 FROM broadcast_groups WHERE name = @n", new { n = gname }, tx) is not null) gname = $"{name} library {n++}";
            var group = new BroadcastGroup { Name = gname, ShortCode = Code(name, 8), LicensedStations = 0, LicenseManual = false };   // not unlimited: a license has to be given before the station can be scheduled
            var region = new Region { GroupId = group.Id, Name = "Default" };
            var market = new Market { RegionId = region.Id, Name = "Default" };
            Db.Insert(c, group, tx); Db.Insert(c, region, tx); Db.Insert(c, market, tx);
            groupId = group.Id; marketId = market.Id;
        }
        else
        {
            groupId = current!.GroupId;
            marketId = Db.Scalar(c, "SELECT m.id FROM markets m JOIN regions r ON r.id = m.region_id WHERE r.group_id = @g ORDER BY m.rowid LIMIT 1", new { g = groupId }, tx)?.ToString()
                       ?? throw new DomainException("The current group has no market to place the station in.");
        }
        var code = Code(name, 8);
        for (int k = 2; Db.Scalar(c, "SELECT 1 FROM stations WHERE short_code = @s", new { s = code }, tx) is not null; k++) code = Code(name, 8 - k.ToString().Length) + k;
        // a station of its own library is reported to the licensing server as pending and stays locked until the server authorizes it
        var station = new Station { Name = name, ShortCode = code, MarketId = marketId, LicenseState = options.OwnLibrary ? StationLicensing.Pending : null };
        Db.Insert(c, station, tx);
        Checkpoint?.Invoke("group");
        ct.ThrowIfCancellationRequested();

        // shared library: what the group already has is never changed; artists that exist are reused, categories and cut numbers made unique
        var existingArtist = options.OwnLibrary ? new Dictionary<string, Artist>() : PrepareShared(c, tx, plan, groupId);
        if (!options.OwnLibrary) plan.Report.Artists = plan.Artists.Count(a => !existingArtist.ContainsKey(LibraryService.ArtistNameKey(a.Name)));   // only the new ones, as the preview counts
        progress?.Report("Writing categories and artists...");
        foreach (var cat in plan.Categories) { cat.GroupId = groupId; Db.Insert(c, cat, tx); }
        string? uncatId = null;
        if (plan.Songs.Any(s => s.CategoryId == UncategorizedMarker)) uncatId = LibraryService.GetOrCreateUncategorized(c, groupId, tx);
        var remap = new Dictionary<string, string>();   // plan artist id -> existing artist id
        foreach (var a in plan.Artists)
        {
            if (!options.OwnLibrary && existingArtist.TryGetValue(LibraryService.ArtistNameKey(a.Name), out var ex)) { remap[a.Id] = ex.Id; continue; }
            a.GroupId = groupId;
        }
        // links, two-way, to new and to existing artists alike; an existing artist only gets links added (that is all of it that is ever changed)
        var objs = existingArtist.Values.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        foreach (var a in plan.Artists.Where(a => !remap.ContainsKey(a.Id))) objs[a.Id] = a;
        var changed = new HashSet<string>();
        void Link(string x, string y)
        {
            if (x == y || !objs.TryGetValue(x, out var ox) || !objs.TryGetValue(y, out var oy)) return;
            if (!ox.LinkedArtistIds.Contains(y)) { ox.LinkedArtistIds.Add(y); changed.Add(x); }
            if (!oy.LinkedArtistIds.Contains(x)) { oy.LinkedArtistIds.Add(x); changed.Add(y); }
        }
        foreach (var a in plan.Artists)
        {
            var fa = remap.GetValueOrDefault(a.Id, a.Id);
            foreach (var b in a.LinkedArtistIds.ToList()) Link(fa, remap.GetValueOrDefault(b, b));
        }
        foreach (var a in plan.Artists.Where(a => !remap.ContainsKey(a.Id)))
        {
            a.LinkedArtistIds = a.LinkedArtistIds.Select(x => remap.GetValueOrDefault(x, x)).Where(x => x != a.Id).Distinct().ToList();
            Db.Insert(c, a, tx);
        }
        foreach (var id in changed.Where(id => existingArtist.Values.Any(e => e.Id == id))) Db.Update(c, objs[id], tx);
        Checkpoint?.Invoke("categories");
        ct.ThrowIfCancellationRequested();

        progress?.Report($"Writing {plan.Songs.Count} songs...");
        int done = 0;
        foreach (var s in plan.Songs)
        {
            s.GroupId = groupId;
            s.ArtistId = remap.GetValueOrDefault(s.ArtistId, s.ArtistId);
            s.SecondaryArtistIds = s.SecondaryArtistIds.Select(x => remap.GetValueOrDefault(x, x)).Distinct().Where(x => x != s.ArtistId).ToList();
            if (s.CategoryId == UncategorizedMarker) s.CategoryId = uncatId!;
            Db.Insert(c, s, tx);
            if (++done % 500 == 0) { ct.ThrowIfCancellationRequested(); progress?.Report($"Writing songs: {done} of {plan.Songs.Count}..."); }
        }
        Checkpoint?.Invoke("songs");

        progress?.Report("Writing clocks and week grids...");
        foreach (var cl in plan.Clocks)
        {
            cl.StationId = station.Id;
            Db.Insert(c, cl, tx);
            foreach (var p in cl.Positions) Db.Insert(c, p, tx);
        }
        Checkpoint?.Invoke("clocks");
        foreach (var g in plan.Grids) { g.StationId = station.Id; Db.Insert(c, g, tx); }
        AddGridDates(c, tx, station.Id, plan, plan.Grids.ToDictionary(g => g.Id, g => g.Id), null);
        Checkpoint?.Invoke("grid");
        Db.Insert(c, new StationRules { StationId = station.Id, StationName = station.Id, Rules = plan.Rules }, tx);
        Checkpoint?.Invoke("rules");
        ct.ThrowIfCancellationRequested();

        if (plan.History.Count > 0)
        {
            progress?.Report($"Seeding {plan.History.Count} plays...");
            using (var cmd = Db.Cmd(c, "INSERT OR IGNORE INTO air_extras (id, station_id, song_id, played_at, source, created_at) VALUES (@id, @s, @song, @at, @src, @now)", null, tx))
            {
                var pId = cmd.Parameters.Add("@id", SqliteType.Text); var pSong = cmd.Parameters.Add("@song", SqliteType.Text); var pAt = cmd.Parameters.Add("@at", SqliteType.Text);
                cmd.Parameters.AddWithValue("@s", station.Id); cmd.Parameters.AddWithValue("@src", HistorySource); cmd.Parameters.AddWithValue("@now", Db.FormatDateTime(DateTime.UtcNow));
                int n = 0;
                foreach (var (songId, at) in plan.History)
                {
                    pId.Value = Guid.NewGuid().ToString(); pSong.Value = songId; pAt.Value = Db.FormatDateTime(at);
                    cmd.ExecuteNonQuery();
                    if (++n % 5000 == 0) ct.ThrowIfCancellationRequested();
                }
            }
            var played = plan.History.Select(h => h.SongId).ToHashSet();
            Engine.RecomputeSongHistory(c, played, tx: tx);
            // the song's own totals from Natural Music are kept when they are larger than the seeded window's
            foreach (var s in plan.Songs.Where(s => played.Contains(s.Id)))
                Db.Execute(c, "UPDATE songs SET play_count_total = MAX(play_count_total, @n), last_scheduled_at = CASE WHEN last_scheduled_at IS NULL OR last_scheduled_at < @l THEN @l ELSE last_scheduled_at END WHERE id = @id",
                    new { n = s.PlayCountTotal, l = s.LastScheduledAt, id = s.Id }, tx);
            plan.Report.HistoryRows = plan.History.Count;
        }
        WriteImportMarker(c, tx, station.Id, plan, remap, source);   // where it came from, and the Natural Music id and imported values of every row: what a later update matches on
        Checkpoint?.Invoke("history");
        tx.Commit();
        var licensed = StationService.IsStationLicensed(c, station.Id);
        return new NatMusResult { StationId = station.Id, StationName = name, GroupId = groupId, OwnLibrary = options.OwnLibrary, Licensed = licensed, Counts = plan.Report };
    }

    private static string Code(string name, int max)
    {
        var s = new string(name.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
        if (s.Length == 0) s = "NATMUS";
        return s.Length > max ? s[..max] : s;
    }

    private static string FreeCode(HashSet<string> used, string preferred)
    {
        for (char ch = 'A'; ch <= 'Z'; ch++) if (!used.Contains(ch.ToString())) return ch.ToString();
        for (int i = 0; i < 1000; i++) if (!used.Contains("N" + i)) return ("N" + i);
        return preferred;
    }
}
