using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MusicDirector.Core.Data;
using MusicDirector.Core.Export;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;

namespace MusicDirector.Core.Services;

/// <summary>How one automation system writes its as-played log: where the file is (templates), and its layout. Futuri and PlayIt are built in;
/// "custom" starts from the Futuri values and takes whatever the settings override.</summary>
public sealed record AsPlayedProfile(string Key, string Name, string FolderTemplate, string FileTemplate, char Delimiter, bool HasHeader,
    string TimeColumn, string ArtistColumn, string TitleColumn, IReadOnlyList<string> TimeFormats)
{
    /// <summary>Formats tried for the time column, in order. One with no date part (HH:mm:ss) takes the date from the file's own date.</summary>
    public static readonly string[] DefaultTimeFormats =
    {
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd H:mm:ss", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss.FFF", "yyyy-MM-dd HH:mm",
        "M/d/yyyy h:mm:ss tt", "M/d/yyyy H:mm:ss", "M/d/yyyy h:mm tt", "M/d/yyyy H:mm",
        "HH:mm:ss", "H:mm:ss", "HH:mm",
    };

    public static readonly AsPlayedProfile Futuri = new("futuri", "Futuri Automation", @"{export}\Export", "{yyyy}{MM}{dd}.csv", ',', true,
        "Played Time", "Artist", "Title", DefaultTimeFormats);
    public static readonly AsPlayedProfile PlayIt = Futuri with { Key = "playit", Name = "PlayIt" };

    public static AsPlayedProfile? Preset(string? key) => (key ?? "").Trim().ToLowerInvariant() switch { "futuri" => Futuri, "playit" => PlayIt, _ => null };

    /// <summary>The profile the settings describe: the chosen system's preset, the folder and file templates when they are filled in, and for
    /// "custom" the layout overrides too.</summary>
    public static AsPlayedProfile From(AppSettings s)
    {
        var key = (s.AsPlayedSystem ?? "").Trim().ToLowerInvariant();
        var p = Preset(key) ?? Futuri;
        if (!string.IsNullOrWhiteSpace(s.AsPlayedFolder)) p = p with { FolderTemplate = s.AsPlayedFolder.Trim() };
        if (!string.IsNullOrWhiteSpace(s.AsPlayedFile)) p = p with { FileTemplate = s.AsPlayedFile.Trim() };
        if (key != "custom") return p;
        p = p with { Key = "custom", Name = "Custom" };
        if (s.AsPlayedFormat is JsonObject o)
        {
            if (o["delimiter"] is JsonValue dv && dv.ToString() is { Length: > 0 } d) p = p with { Delimiter = DelimiterOf(d) };
            if (o["hasHeader"] is JsonValue hv && hv.TryGetValue<bool>(out var hh)) p = p with { HasHeader = hh };
            if (Text(o["timeColumn"]) is { Length: > 0 } tc) p = p with { TimeColumn = tc };
            if (Text(o["artistColumn"]) is { Length: > 0 } ac) p = p with { ArtistColumn = ac };
            if (Text(o["titleColumn"]) is { Length: > 0 } tt) p = p with { TitleColumn = tt };
            if (o["timeFormats"] is JsonArray fa)
            {
                var fmts = fa.Select(Text).Where(f => f.Length > 0).ToList();
                if (fmts.Count > 0) p = p with { TimeFormats = fmts };
            }
        }
        return p;
    }

    private static string Text(JsonNode? n) => n is JsonValue v ? (v.ToString() ?? "").Trim() : "";

    /// <summary>"," ";" "|" or a tab (written as a tab, \t or the word tab).</summary>
    public static char DelimiterOf(string text)
    {
        if (text.Length > 0 && text[0] == '\t') return '\t';
        var t = text.Trim();
        if (t.Length == 0) return ',';
        if (t.Equals("tab", StringComparison.OrdinalIgnoreCase) || t == "\\t") return '\t';
        if (t.Equals("semicolon", StringComparison.OrdinalIgnoreCase)) return ';';
        if (t.Equals("comma", StringComparison.OrdinalIgnoreCase)) return ',';
        if (t.Equals("pipe", StringComparison.OrdinalIgnoreCase)) return '|';
        return t[0];
    }
}

/// <summary>One line of an as-played log: what the automation says went to air, and when.</summary>
public sealed record AirRow(DateTime Time, string Artist, string Title);

public sealed record AsPlayedParse(List<AirRow> Rows, List<string> Problems);

public sealed record ResolvedPath(string? Path, string? Problem);

/// <summary>A file name turned into a template: the date found in it (if any) and a line saying what was read.</summary>
public sealed record InferredTemplate(string Template, DateOnly? Date, string Note);

/// <summary>The layout read from a file's first lines (a header with time, artist and title columns).</summary>
public sealed record DetectedLayout(char Delimiter, string TimeColumn, string ArtistColumn, string TitleColumn, string? Problem = null);

public enum PlanKind { Played, Missed, Unchanged, SkippedManual, Uncertain }

/// <summary>One scheduled music entry and what the as-played log says happened to it. CurrentStatus / CurrentPlayedAt are what it holds now.
/// Note says why an entry is Uncertain (and the nearby air line, when that is the reason).</summary>
public sealed record PlanItem(string EntryId, string SongId, string Title, string Artist, DateTime Scheduled, PlanKind Kind, DateTime? Aired,
    string? CurrentStatus, DateTime? CurrentPlayedAt, string? Note = null)
{
    /// <summary>Applying it would change the entry.</summary>
    public bool Differs => Kind switch
    {
        PlanKind.Played => CurrentStatus != "played" || CurrentPlayedAt != Aired,
        PlanKind.Missed => CurrentStatus != "missed" || CurrentPlayedAt is not null,
        _ => false,
    };
    /// <summary>Aired at a different time than scheduled.</summary>
    public bool Moved => Kind == PlanKind.Played && Aired != Scheduled;
}

/// <summary>An air line for a library song that no log entry accounts for. It is recorded as a play (an air extra) unless it is older than 30 days. Loose: the song
  /// was found only by the loose title/artist match. AlreadyRecorded: an earlier run (or the same file) put it there already.</summary>
public sealed record AiredNotScheduled(AirRow Row, string SongId, string Title, string Artist, bool Loose = false, bool Recordable = true, bool AlreadyRecorded = false, string? Reason = null);

/// <summary>A recorded unscheduled play with its song, for lists.</summary>
public sealed record ExtraView(string Id, DateTime PlayedAt, string Title, string Artist, string Source);

/// <summary>What reconciling a log would do. Read-only until <see cref="AsPlayedService.Apply"/>.</summary>
public sealed class ReconcilePlan
{
    public Tenant Tenant { get; init; } = null!;
    public DateOnly Date { get; init; }
    public int RowCount { get; init; }
    public DateTime? First { get; init; }
    public DateTime? Last { get; init; }
    public List<PlanItem> Items { get; } = new();
    public List<AiredNotScheduled> AiredNotScheduled { get; } = new();
    /// <summary>Air rows that are not a library song (liners, "HR", unknown audio): counted, never touched.</summary>
    public List<AirRow> Unmatched { get; } = new();
    /// <summary>Lines of the file that could not be read.</summary>
    public List<string> Problems { get; } = new();

    public IEnumerable<PlanItem> Played => Items.Where(i => i.Kind == PlanKind.Played);
    public IEnumerable<PlanItem> Missed => Items.Where(i => i.Kind == PlanKind.Missed);
    public IEnumerable<PlanItem> SkippedManual => Items.Where(i => i.Kind == PlanKind.SkippedManual);
    /// <summary>Entries left unreconciled because the file cannot say (an unknown line near them, the end of the file, a gap in it).</summary>
    public IEnumerable<PlanItem> Uncertain => Items.Where(i => i.Kind == PlanKind.Uncertain);
    /// <summary>The file matches nothing of what this station scheduled in its span: its uncertain entries are not worth listing one by one.</summary>
    public bool NothingMatches => PlayedCount == 0 && Suspicious is not null;
    public int MovedCount => Items.Count(i => i.Moved);
    public int MissedCount => Items.Count(i => i.Kind == PlanKind.Missed);
    public int PlayedCount => Items.Count(i => i.Kind == PlanKind.Played);
    /// <summary>Entries Apply would actually change.</summary>
    public int ChangeCount => Items.Count(i => i.Differs) + NewExtraCount + ExtrasToRemove;
    /// <summary>Where the lines came from (the as-played file's path): extras recorded from it are tied to it.</summary>
    public string Source { get; set; } = "";
    /// <summary>Unscheduled plays this plan would newly record, and stale or now-scheduled ones it would take back.</summary>
    public int NewExtraCount => AiredNotScheduled.Count(a => a.Recordable && !a.AlreadyRecorded);
    public int ExtrasToRemove { get; set; }
    /// <summary>Every unpaired line that resolved to a library song (whether or not it is recorded): what an extra from this file must still match to stay.</summary>
    public List<(string SongId, DateTime Time)> AirKeys { get; } = new();
    public int NotRecordedCount => AiredNotScheduled.Count(a => !a.Recordable);
    /// <summary>Unscheduled plays are only recorded from a file shown to be this station's: some of its lines pair with scheduled songs, and the unscheduled ones are not
    /// out of all proportion. Null when that holds (or nothing would be recorded).</summary>
    public string? ExtrasTrustProblem
    {
        get
        {
            var n = AiredNotScheduled.Count(a => a.Recordable && !a.AlreadyRecorded);
            if (n == 0) return null;
            var paired = PlayedCount;
            if (paired == 0) return $"Cannot verify this file belongs to this station: none of its lines pair with a scheduled song; it would record {n} unscheduled plays.";
            if (n > 10 && n > 3 * paired) return $"Cannot verify this file belongs to this station: it would record {n} unscheduled plays but only {paired} of its lines pair with a scheduled song.";
            return null;
        }
    }
    /// <summary>The file does not run through the day: entries outside what it covers are left alone.</summary>
    public bool IsPartial => First is not null && Last is not null && Last.Value - First.Value < TimeSpan.FromHours(20);
    public string CoverageNote => First is null || Last is null ? "" : IsPartial ? $"Only entries between {First:HH:mm} and {Last:HH:mm} are reconciled." : "";

    /// <summary>Why this plan should not be trusted blindly (the file is probably not what the settings describe), or null. The automatic run refuses such a
    /// plan; by hand it needs a second confirmation.</summary>
    public string? Suspicious
    {
        get
        {
            if (RowCount == 0) return "The file has no readable lines: its columns or format may not match.";
            var lines = RowCount + Problems.Count;
            if (Problems.Count * 20 > lines) return $"{Problems.Count} of {lines} lines could not be read: the file's columns or format may not match.";
            var inside = Items.Count(i => i.Kind is PlanKind.Played or PlanKind.Missed or PlanKind.Uncertain && i.Scheduled >= First && i.Scheduled <= Last);
            var missed = MissedCount;
            if (inside >= 5 && missed * 2 > inside) return $"{missed} of {inside} scheduled songs would be marked did not air: the file's columns or format may not match.";
            var found = Items.Count(i => i.Kind == PlanKind.Played && i.Scheduled >= First && i.Scheduled <= Last);
            if (inside >= 5 && found == 0)
                return $"None of the {RowCount} lines of this file match the songs scheduled for this station (0 of {inside} scheduled songs found). It may be another station's log, or the wrong day.";
            if (inside >= 5 && found * 10 < inside && Unmatched.Count * 10 > RowCount * 9)
                return $"Only {found} of {inside} scheduled songs were found among the {RowCount} lines of this file, and {Unmatched.Count} of the lines match no song in the library. It may be another station's log, or the wrong day.";
            return ExtrasTrustProblem;
        }
    }
}

public sealed record ApplyResult(int Played, int Moved, int Missed, int Changed, int Skipped, int ExtrasAdded = 0, int ExtrasRemoved = 0);

/// <summary>What the daily automatic run should do now (a pure decision, so it can be tested).</summary>
public enum AutoDecision { Run, NotYet, AlreadyDone, FileMissing, FileTooFresh }

/// <summary>
/// Reconciles the log with what the automation system says really aired (its as-played file). The log as scheduled is never changed: an entry gets
/// played_at (the real time) and air_status ("played", or "missed" for scheduled music that did not air), and every reader of play history uses those
/// in place of the scheduled time, so a play that did not air stops counting against its song. A person's call (air_manual) is never overwritten
/// by the automatic pass.
/// </summary>
public sealed class AsPlayedService
{
    /// <summary>An air row is paired with a scheduled entry of the same song no further than this from it.</summary>
    public static readonly TimeSpan PairWindow = TimeSpan.FromHours(4);
    /// <summary>An unmatched scheduled entry is not called "did not air" when an unknown air line is this close to it, or it is this close before the file's last line.</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(3);
    /// <summary>Air lines further apart than this mean the automation was off or not logging between them.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(45);
    /// <summary>A file written to more recently than this may still be growing.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);

    /// <summary>The date of the file the daily run reads: today's (offset 0, the default: the export is named for the day it is made and covers the previous
    /// 24 hours) or yesterday's (offset 1).</summary>
    public static DateOnly TargetDate(DateTime now, int dayOffset) => DateOnly.FromDateTime(now).AddDays(-Math.Clamp(dayOffset, 0, 1));

    /// <summary>The daily run: the file with the target date, once the set time has come, once (lastRun is the file date last done), and only when the file has
    /// stopped changing.</summary>
    public static AutoDecision Decide(DateTime now, TimeOnly setTime, int dayOffset, DateOnly? lastRun, bool fileExists, DateTime? fileLastWrite)
    {
        if (lastRun == TargetDate(now, dayOffset)) return AutoDecision.AlreadyDone;
        if (TimeOnly.FromDateTime(now) < setTime) return AutoDecision.NotYet;
        if (!fileExists) return AutoDecision.FileMissing;
        if (fileLastWrite is { } w && now - w < SettleTime) return AutoDecision.FileTooFresh;
        return AutoDecision.Run;
    }

    private readonly Db _db;
    private readonly SettingsService _settings;

    /// <summary>Held while entries are changed, so the automatic pass and a person's reconcile never run at once.</summary>
    public object Gate { get; } = new();

    public AsPlayedService(Db db, SettingsService settings) { _db = db; _settings = settings; }

    /// <summary>The same airing: a line and a play of the same song this close are one.</summary>
    public static readonly TimeSpan SameAiring = TimeSpan.FromSeconds(120);

    /// <summary>A file path as stored in an extra's source: the full path (compared without regard to case); "manual" and empty stay as they are.</summary>
    public static string NormalizeSource(string? source)
    {
        var s = (source ?? "").Trim();
        if (s.Length == 0 || s == "manual") return s;
        try { return Path.GetFullPath(s); } catch { return s; }
    }

    /// <summary>The time "now" for the 30-day limit on unscheduled plays (tests set it).</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.Now;
    public static readonly TimeSpan ExtraMaxAge = TimeSpan.FromDays(30);

    public SettingsService Settings => _settings;

    // ── Where the file is ─────────────────────────────────────────────────────

    /// <summary>Fill the template's {tokens}: {yyyy} {yy} {MM} {dd} {M} {d}, {station} (the station's short code) and {export} (the export output folder).</summary>
    public static (string? Text, string? Problem) Expand(string template, DateOnly date, string stationCode, string exportFolder)
    {
        string? problem = null;
        var text = Regex.Replace(template, @"\{([^{}]*)\}", m =>
        {
            var tok = m.Groups[1].Value;
            switch (tok)
            {
                case "yyyy": return date.Year.ToString("0000", CultureInfo.InvariantCulture);
                case "yy": return (date.Year % 100).ToString("00", CultureInfo.InvariantCulture);
                case "MM": return date.Month.ToString("00", CultureInfo.InvariantCulture);
                case "dd": return date.Day.ToString("00", CultureInfo.InvariantCulture);
                case "M": return date.Month.ToString(CultureInfo.InvariantCulture);
                case "d": return date.Day.ToString(CultureInfo.InvariantCulture);
            }
            if (tok.Equals("station", StringComparison.OrdinalIgnoreCase))
            {
                if (stationCode.Length == 0) problem ??= "The station has no short code for {station}.";
                return stationCode;
            }
            if (tok.Equals("export", StringComparison.OrdinalIgnoreCase))
            {
                if (exportFolder.Length == 0) problem ??= "{export} is the export output folder: set it in Settings first.";
                return exportFolder;
            }
            problem ??= $"Unknown token {{{tok}}}. Use {{yyyy}} {{yy}} {{MM}} {{dd}} {{M}} {{d}} {{station}} {{export}}.";
            return m.Value;
        });
        if (problem is null && (text.Contains('{') || text.Contains('}'))) problem = "The template has an unmatched { or }.";
        return problem is null ? (text, null) : (null, problem);
    }

    /// <summary>The export output folder: the setting itself, or the folder a file path in it sits in.</summary>
    public static string ExportFolder(string? output)
    {
        var p = (output ?? "").Trim();
        if (p.Length == 0) return "";
        if (!ExportPaths.LooksLikeDirectory(p) && Path.HasExtension(p)) p = Path.GetDirectoryName(p) ?? "";
        var root = Path.GetPathRoot(p);
        return p.Length > (root?.Length ?? 0) ? Path.TrimEndingDirectorySeparator(p) : p;
    }

    /// <summary>The full path of the as-played file for a day, or why there is none. Checked like an export path (so it cannot name the database, a
    /// secret file or a system folder); the file is only ever read.</summary>
    public static ResolvedPath ResolvePath(AppSettings settings, string stationShortCode, DateOnly date, string? dbPath = null)
    {
        var p = AsPlayedProfile.From(settings);
        var code = ExportPaths.FolderNameForStation(stationShortCode);
        var export = ExportFolder(settings.ExportOutputPath);
        var (folder, fp) = Expand(p.FolderTemplate, date, code, export);
        if (fp is not null) return new(null, "Folder: " + fp);
        var (file, ffp) = Expand(p.FileTemplate, date, code, export);
        if (ffp is not null) return new(null, "File name: " + ffp);
        folder = folder!.Trim(); file = file!.Trim();
        if (file.Length == 0) return new(null, "The file name is empty.");
        if (!Path.IsPathRooted(folder)) return new(null, "The folder must be a full path (it is \"" + folder + "\").");
        string full;
        try { full = Path.GetFullPath(Path.Combine(folder, file)); }
        catch (Exception) { return new(null, "The as-played path is not valid."); }
        if (Path.GetFileName(full).Length == 0) return new(null, "The file name is empty.");
        var problem = ExportPaths.ExportPathProblem(full, dbPath);
        return problem is not null ? new(null, problem.Replace("Export path", "The as-played path")) : new(full, null);
    }

    /// <summary>True when more than one station is active and neither the folder nor the file template (the system's own when empty) names {station}: every
    /// station would then read the same file.</summary>
    public static bool NeedsStationToken(bool severalStations, string? folder, string? file, AsPlayedProfile preset) =>
        severalStations && !((string.IsNullOrWhiteSpace(folder) ? preset.FolderTemplate : folder) + (string.IsNullOrWhiteSpace(file) ? preset.FileTemplate : file)).Contains("{station}", StringComparison.OrdinalIgnoreCase);

    public string StationCode(Tenant t)
    {
        using var c = _db.Open();
        return Db.Scalar(c, "SELECT short_code FROM stations WHERE id = @id", new { id = t.StationId })?.ToString() ?? "";
    }

    public ResolvedPath ResolvePath(Tenant t, DateOnly date) => ResolvePath(_settings.Get(), StationCode(t), date, _db.Path);

    // ── Working a template out from a chosen file ─────────────────────────────

    private sealed record DateHit(int Start, int Length, string Template, DateOnly Date, int Rank, bool Ambiguous = false);

    private static bool ValidDate(int y, int m, int d, out DateOnly date)
    {
        date = default;
        if (y < 1990 || y > 2100 || m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return false;
        date = new DateOnly(y, m, d); return true;
    }

    /// <summary>Turn a file name into a file-name template: find the date in it (yyyyMMdd, yyMMdd, yyyy-MM-dd with any of - _ . as separator, MM-dd-yyyy or dd-MM-yyyy,
    /// M-d-yyyy) and replace it with date tokens; the rest of the name stays literal, the station's short code (as a whole word) becoming {station}. When the name could be
    /// read more than one way the reading closest to the file's last-write date wins (the same day or one day off), then the more specific pattern; when both the
    /// month-first and the day-first reading of a date are possible, the note says the order was guessed. No date: the literal name.</summary>
    public static InferredTemplate InferFileTemplate(string fileName, DateTime lastWrite, string? stationCode = null)
    {
        var hits = new List<DateHit>();
        foreach (Match m in Regex.Matches(fileName, @"(?<!\d)(\d{4})([-_.])(\d{2})\2(\d{2})(?!\d)"))
            if (ValidDate(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[3].Value), int.Parse(m.Groups[4].Value), out var d))
            { var sep = m.Groups[2].Value; hits.Add(new(m.Index, m.Length, "{yyyy}" + sep + "{MM}" + sep + "{dd}", d, 0)); }
        foreach (Match m in Regex.Matches(fileName, @"(?<!\d)(\d{1,2})([-_.])(\d{1,2})\2(\d{4})(?!\d)"))
        {
            int a = int.Parse(m.Groups[1].Value), b = int.Parse(m.Groups[3].Value), y = int.Parse(m.Groups[4].Value);
            var sep = m.Groups[2].Value;
            bool two1 = m.Groups[1].Value.Length == 2, two2 = m.Groups[3].Value.Length == 2;
            var monthFirst = ValidDate(y, a, b, out var d1); var dayFirst = ValidDate(y, b, a, out var d2);
            bool ambiguous = monthFirst && dayFirst && d1 != d2;
            if (monthFirst) hits.Add(new(m.Index, m.Length, (two1 ? "{MM}" : "{M}") + sep + (two2 ? "{dd}" : "{d}") + sep + "{yyyy}", d1, 1, ambiguous));
            if (dayFirst) hits.Add(new(m.Index, m.Length, (two1 ? "{dd}" : "{d}") + sep + (two2 ? "{MM}" : "{M}") + sep + "{yyyy}", d2, 2, ambiguous));
        }
        foreach (Match m in Regex.Matches(fileName, @"(?<!\d)\d{8}(?!\d)"))
            if (ValidDate(int.Parse(m.Value[..4]), int.Parse(m.Value[4..6]), int.Parse(m.Value[6..]), out var d)) hits.Add(new(m.Index, m.Length, "{yyyy}{MM}{dd}", d, 3));
        foreach (Match m in Regex.Matches(fileName, @"(?<!\d)\d{6}(?!\d)"))
            if (ValidDate(2000 + int.Parse(m.Value[..2]), int.Parse(m.Value[2..4]), int.Parse(m.Value[4..]), out var d)) hits.Add(new(m.Index, m.Length, "{yy}{MM}{dd}", d, 4));

        string Literal(string text)
        {
            if (string.IsNullOrWhiteSpace(stationCode) || stationCode.Trim().Length < 2) return text;
            return Regex.Replace(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(stationCode.Trim()) + @"(?![\p{L}\p{N}])", "{station}", RegexOptions.IgnoreCase);
        }
        if (hits.Count == 0) return new(Literal(fileName), null, "No date found in the name: it is used as it is.");
        var write = DateOnly.FromDateTime(lastWrite);
        var best = hits.OrderBy(h => Math.Abs(h.Date.DayNumber - write.DayNumber) <= 1 ? 0 : 1).ThenBy(h => h.Rank).ThenBy(h => h.Start).First();
        var template = Literal(fileName[..best.Start]) + best.Template + Literal(fileName[(best.Start + best.Length)..]);
        return new(template, best.Date, $"Read the date as {best.Date:yyyy-MM-dd} from the name." + (best.Ambiguous ? " (day/month order guessed)" : ""));
    }

    /// <summary>Turn a folder into a folder template: a leading match of the export output folder becomes {export}, and a folder named for the station's short code
    /// becomes {station}.</summary>
    public static string InferFolderTemplate(string folder, string? exportFolder, string? stationCode)
    {
        var f = (folder ?? "").Trim();
        var root = Path.GetPathRoot(f) ?? "";
        if (f.Length > root.Length) f = Path.TrimEndingDirectorySeparator(f);
        var export = ExportFolder(exportFolder);
        string rest = f; string lead = "";
        if (export.Length > 0)
        {
            var e = export;
            if (string.Equals(f, e, StringComparison.OrdinalIgnoreCase)) { lead = "{export}"; rest = ""; }
            else if (f.StartsWith(e + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || f.StartsWith(e + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { lead = "{export}"; rest = f[e.Length..]; }
        }
        if (!string.IsNullOrWhiteSpace(stationCode))
        {
            var parts = rest.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            for (int i = 0; i < parts.Length; i++)
                if (string.Equals(parts[i], stationCode.Trim(), StringComparison.OrdinalIgnoreCase)) parts[i] = "{station}";
            rest = string.Join(Path.DirectorySeparatorChar, parts);
        }
        return lead + rest;
    }

    /// <summary>Read the layout cheaply from a file's first line: a header (comma, semicolon, tab or pipe separated) with a time column, an artist column and a title
    /// column, each chosen by the best name first ("Played Time" before "Time" before anything that merely contains one of the words; "Track ID" is never a title).
    /// Separate Date and Time columns cannot be described by the layout: that is returned as a Problem and no column is picked. Null when the line is not such a header.</summary>
    public static DetectedLayout? DetectLayout(string? firstLine)
    {
        if (string.IsNullOrWhiteSpace(firstLine)) return null;
        var line = firstLine.TrimStart('\uFEFF');
        string? Pick(List<string> cells, string[] exact, Func<string, bool>? loose)
        {
            foreach (var e in exact) if (cells.FirstOrDefault(c => c.Equals(e, StringComparison.OrdinalIgnoreCase)) is { } hit) return hit;
            return loose is null ? null : cells.FirstOrDefault(loose);
        }
        foreach (var delim in new[] { ',', ';', '\t', '|' })
        {
            var cells = Records(line, delim).FirstOrDefault().Fields?.Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
            if (cells is null || cells.Count < 2) continue;
            bool Word(string c, params string[] words) => Regex.Split(c.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Any(w => words.Contains(w));
            var time = Pick(cells, new[] { "played time", "time played", "air time", "start time", "played at", "time" }, c => Word(c, "time", "played", "airtime"));
            var hasDate = cells.Any(c => c.Equals("date", StringComparison.OrdinalIgnoreCase));
            var title = Pick(cells, new[] { "title", "song", "track title", "name" }, c => Word(c, "title", "song") && !Word(c, "id"));
            var artist = Pick(cells, new[] { "artist", "performer" }, c => Word(c, "artist", "performer"));
            if (time is not null && hasDate && !time.Equals("date", StringComparison.OrdinalIgnoreCase) && title is not null)
                return new(delim, "", artist ?? "", title, "The header has separate Date and Time columns, which the layout cannot describe; the time column needs the date in it.");
            time ??= Pick(cells, new[] { "date", "datetime", "timestamp" }, null);
            if (time is not null && title is not null) return new(delim, time, artist ?? "", title);
        }
        return null;
    }

    /// <summary>For a first line that is not a header: the delimiter that splits it into this many fields (so a headerless three-column file can be described by
    /// column numbers).</summary>
    public static (char Delimiter, int Count)? GuessFields(string? firstLine)
    {
        if (string.IsNullOrWhiteSpace(firstLine)) return null;
        var line = firstLine.TrimStart('\uFEFF');
        foreach (var delim in new[] { ',', ';', '\t', '|' })
        {
            var n = Records(line, delim).FirstOrDefault().Fields?.Count ?? 0;
            if (n >= 3) return (delim, n);
        }
        return null;
    }

    // ── Reading the file ──────────────────────────────────────────────────────

    /// <summary>The first line of a file, reading no more than <paramref name="maxBytes"/> of it (a large file is never read whole just to look at its layout).</summary>
    public static string? ReadFirstLine(string path, int maxBytes = 4096)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[maxBytes];
        int n = 0, got;
        while (n < maxBytes && (got = fs.Read(buf, n, maxBytes - n)) > 0) n += got;
        var text = new UTF8Encoding(false).GetString(buf, 0, n).TrimStart('\uFEFF');
        var end = text.IndexOfAny(new[] { '\r', '\n' });
        return end < 0 ? text : text[..end];
    }

    /// <summary>Read an as-played file while the automation may still be writing to it.</summary>
    public static AsPlayedParse ParseFile(string path, AsPlayedProfile profile, DateOnly fileDate)
    {
        string text;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
            text = sr.ReadToEnd();
        return Parse(text, profile, fileDate);
    }

    private static List<(List<string> Fields, string Raw)> Records(string text, char delim)
    {
        var list = new List<(List<string>, string)>();
        var fields = new List<string>(); var sb = new StringBuilder();
        bool inQ = false, fieldStart = true; int recStart = 0;
        void EndRecord(int end)
        {
            fields.Add(sb.ToString()); sb.Clear();
            if (!(fields.Count == 1 && fields[0].Trim().Length == 0)) list.Add((fields, text[recStart..end]));
            fields = new List<string>(); fieldStart = true;
        }
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQ)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQ = false;
                }
                else sb.Append(ch);
                continue;
            }
            if (ch == '"' && fieldStart) { inQ = true; fieldStart = false; continue; }
            if (ch == delim) { fields.Add(sb.ToString()); sb.Clear(); fieldStart = true; continue; }
            if (ch == '\r' || ch == '\n')
            {
                EndRecord(i);
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                recStart = i + 1;
                continue;
            }
            sb.Append(ch); fieldStart = false;
        }
        if (sb.Length > 0 || fields.Count > 0) EndRecord(text.Length);
        return list;
    }

    private static bool DateLess(string format) => !format.Any(ch => ch is 'y' or 'M' or 'd');

    private static bool TryTime(string text, AsPlayedProfile p, out DateTime when, out bool dateless)
    {
        dateless = false; when = default;
        foreach (var fmt in p.TimeFormats)
        {
            if (!DateTime.TryParseExact(text, fmt, CultureInfo.InvariantCulture, DateTimeStyles.None, out when)) continue;
            dateless = DateLess(fmt); return true;
        }
        return false;
    }

    /// <summary>Tolerant reading: a byte-order mark, quoted fields with doubled quotes, CRLF or LF, blank lines; the header found by its names
    /// (any case) and otherwise the configured column numbers. A first line whose time column holds a time is data, not a header. Lines it cannot
    /// read are listed, never fatal.</summary>
    public static AsPlayedParse Parse(string text, AsPlayedProfile p, DateOnly fileDate)
    {
        var rows = new List<AirRow>(); var problems = new List<string>();
        var recs = Records(text.TrimStart('﻿'), p.Delimiter);
        if (recs.Count == 0) return new(rows, problems);

        int time = 0, artist = 1, title = 2; int first = 0;
        bool NamedIn(List<string> f, string name) => name.Length > 0 && f.Any(x => x.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        var headerRec = recs[0].Fields;
        bool header = NamedIn(headerRec, p.TimeColumn) && NamedIn(headerRec, p.TitleColumn);
        int Idx(string spec, int fallback) => int.TryParse(spec.Trim(), out var n) && n >= 1 ? n - 1 : fallback;
        if (!header && p.HasHeader)
        {
            // a headerless file: when the first line's time cell is a time, that line is data
            var tcol = Idx(p.TimeColumn, 0);
            bool firstIsData = tcol < headerRec.Count && TryTime(headerRec[tcol].Trim(), p, out _, out _);
            header = !firstIsData;
            if (firstIsData) { time = tcol; artist = Idx(p.ArtistColumn, 1); title = Idx(p.TitleColumn, 2); }
        }
        if (header)
        {
            first = 1;
            int Col(string spec) => headerRec.FindIndex(x => x.Trim().Equals(spec.Trim(), StringComparison.OrdinalIgnoreCase)) is var at and >= 0 ? at : Idx(spec, -1);
            time = Col(p.TimeColumn); artist = Col(p.ArtistColumn); title = Col(p.TitleColumn);
            if (time < 0) problems.Add($"The header has no \"{p.TimeColumn}\" column.");
            if (title < 0) problems.Add($"The header has no \"{p.TitleColumn}\" column.");
            if (time < 0 || title < 0) return new(rows, problems);
            if (artist < 0) problems.Add($"The header has no \"{p.ArtistColumn}\" column: artists are not used for matching.");
        }
        else if (!p.HasHeader)
        {
            time = Idx(p.TimeColumn, 0); artist = Idx(p.ArtistColumn, 1); title = Idx(p.TitleColumn, 2);
        }

        var datelessAt = new List<int>();   // rows whose time has no date: dated below, from the end
        for (int i = first; i < recs.Count; i++)
        {
            var (f, raw) = recs[i];
            string Short() => "Line " + (i + 1) + ": " + (raw.Length > 100 ? raw[..100] + "..." : raw);
            if (f.Count <= Math.Max(time, title)) { problems.Add(Short()); continue; }
            var ok = TryTime(f[time].Trim(), p, out var when, out var dateless);
            var t = f[title].Trim();
            if (!ok || t.Length == 0) { problems.Add(Short()); continue; }
            if (dateless) { when = new DateTime(1, 1, 1) + when.TimeOfDay; datelessAt.Add(rows.Count); }
            rows.Add(new AirRow(when, artist >= 0 && artist < f.Count ? f[artist].Trim() : "", t));
        }
        // A file of times only covers a stretch that ends on its own date (an export made today holds the 24 hours before it): the last row gets the file's date,
        // and going backwards every time the time of day gets later the day before begins.
        var day = fileDate;
        for (int k = datelessAt.Count - 1; k >= 0; k--)
        {
            var r = rows[datelessAt[k]];
            if (k < datelessAt.Count - 1 && r.Time.TimeOfDay > rows[datelessAt[k + 1]].Time.TimeOfDay) day = day.AddDays(-1);
            rows[datelessAt[k]] = r with { Time = day.ToDateTime(TimeOnly.FromTimeSpan(r.Time.TimeOfDay)) };
        }
        return new(rows, problems);
    }

    // ── Matching ──────────────────────────────────────────────────────────────

    private static string Fold(string? text)
    {
        var s = (text ?? "").Normalize(NormalizationForm.FormD);
        return new string(s.Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
    }

    /// <summary>The strict form: case, accents and punctuation folded away, "&amp;" is "and", everything else kept (parentheses too).</summary>
    public static string NormalizeExact(string? text)
    {
        var s = Fold(text).Replace("&", " and ").Replace("'", "").Replace("’", "");
        return Regex.Replace(s, @"[^\p{L}\p{N}]+", " ").Trim();
    }

    /// <summary>The loose form: no "(live)" style notes, no "feat. ..." part, no trailing "- remastered" style suffix, no leading "The".</summary>
    public static string Normalize(string? text)
    {
        var s = Fold(text);
        var bare = Regex.Replace(s, @"\([^)]*\)|\[[^\]]*\]", " ");
        bare = Regex.Replace(bare, @"\s[-–—]\s*(\d{4}\s+)?(remaster(ed)?|live|version|edit|mono|stereo|single|radio|album|extended|original)\b.*$", " ");
        bare = Regex.Replace(bare, @"\b(feat|ft|featuring)\b\.?.*$", " ");
        if (!bare.Any(char.IsLetterOrDigit)) bare = s;
        bare = bare.Replace("&", " and ").Replace("'", "").Replace("’", "");
        bare = Regex.Replace(bare, @"[^\p{L}\p{N}]+", " ").Trim();
        return Regex.Replace(bare, @"^the\s+", "");
    }

    private static bool IsUnknownArtist(string artist)
    {
        var a = NormalizeExact(artist);
        return a.Length == 0 || a is "unknown artist" or "unknown" or "various artists" or "n a" or "none";
    }

    /// <summary>The whole name and its parts (split on , / ; &amp; + and "feat"): any shared one counts as the same artist. Each is also folded to letters and
    /// digits only, so AC/DC and ACDC meet.</summary>
    private static HashSet<string> ArtistKeys(string? name)
    {
        var keys = new HashSet<string>();
        void Add(string? n)
        {
            var v = Normalize(n);
            if (v.Length == 0) return;
            keys.Add(v); keys.Add(v.Replace(" ", ""));
        }
        Add(name);
        Add(Regex.Replace(Fold(name), @"[^\p{L}\p{N}]+", ""));
        foreach (var part in Regex.Split(name ?? "", @"[,/;&+]|\s(?:feat\.?|ft\.?|featuring)\s", RegexOptions.IgnoreCase)) Add(part);
        return keys;
    }

    private sealed record SongKey(Song Song, string Artist, HashSet<string> ArtistKeys, string Exact, string Loose);

    /// <summary>The group's music songs.</summary>
    private List<SongKey> SongList(Microsoft.Data.Sqlite.SqliteConnection c, Tenant t)
    {
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }).Where(x => x.IsMusic).Select(x => x.Id).ToHashSet();
        var artists = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id, a => a.Name);
        var list = new List<SongKey>();
        foreach (var s in Db.Query<Song>(c, "SELECT * FROM songs WHERE group_id = @g", new { g = t.GroupId }))
        {
            if (!cats.Contains(s.CategoryId)) continue;
            var loose = Normalize(s.Title); var exact = NormalizeExact(s.Title);
            if (loose.Length == 0 && exact.Length == 0) continue;
            var keys = new HashSet<string>();
            foreach (var id in s.AllArtistIds()) if (artists.TryGetValue(id, out var n)) keys.UnionWith(ArtistKeys(n));
            list.Add(new SongKey(s, artists.GetValueOrDefault(s.ArtistId) ?? "", keys, exact, loose));
        }
        return list;
    }

    /// <summary>What a set of air rows means for the log, without changing anything.</summary>
    public ReconcilePlan Plan(Tenant t, DateOnly date, IReadOnlyList<AirRow> rows, string source = "")
    {
        StationService.RequireLicensed(_db, t.StationId);
        var plan = new ReconcilePlan
        {
            Source = NormalizeSource(source),
            Tenant = t, Date = date, RowCount = rows.Count,
            First = rows.Count == 0 ? null : rows.Min(r => r.Time), Last = rows.Count == 0 ? null : rows.Max(r => r.Time),
        };
        if (rows.Count == 0) return plan;
        using var c = _db.Open();
        var songList = SongList(c, t);
        var byExact = songList.Where(k => k.Exact.Length > 0).GroupBy(k => k.Exact).ToDictionary(g => g.Key, g => g.ToList());
        var cats = Db.Query<Category>(c, "SELECT * FROM categories WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(x => x.Id);
        var from = plan.First!.Value - PairWindow; var to = plan.Last!.Value + PairWindow;
        var entries = Db.Query<ScheduleEntry>(c, "SELECT e.* FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE l.station_id = @s AND e.song_id IS NOT NULL AND e.scheduled_time >= @a AND e.scheduled_time <= @b ORDER BY e.scheduled_time",
                new { s = t.StationId, a = from, b = to })
            .Where(e => e.ScheduledTime is not null && Engine.IsMusicEntry(e, cats)).ToList();
        var songs = Db.QueryIn<Song>(c, "SELECT * FROM songs WHERE id IN ({IN})", entries.Select(e => e.SongId!).Distinct().ToList()).ToDictionary(s => s.Id);
        var artistNames = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = t.GroupId }).ToDictionary(a => a.Id, a => a.Name);

        // every air row: which library songs could it be? Exactly (title as it is) or loosely (notes, feat. parts, suffixes, a cut-off title).
        var exactIds = new List<HashSet<string>?>(); var looseIds = new List<HashSet<string>?>();
        foreach (var r in rows)
        {
            var rk = IsUnknownArtist(r.Artist) ? null : ArtistKeys(r.Artist);
            bool ArtistOk(SongKey k) => rk is null || k.ArtistKeys.Overlaps(rk);
            var ex = byExact.TryGetValue(NormalizeExact(r.Title), out var el) ? el.Where(ArtistOk).Select(k => k.Song.Id).ToHashSet() : new HashSet<string>();
            exactIds.Add(ex.Count > 0 ? ex : null);
            var lt = Normalize(r.Title);
            var lo = songList.Where(k => k.Loose.Length > 0 && (k.Loose == lt || (lt.Length >= 20 && k.Loose.StartsWith(lt, StringComparison.Ordinal))) && ArtistOk(k)).Select(k => k.Song.Id).ToHashSet();
            looseIds.Add(lo.Count > 0 ? lo : null);
        }

        // pair rows with entries, the nearest in time first; exact matches before loose ones
        var bySong = entries.GroupBy(e => e.SongId!).ToDictionary(g => g.Key, g => g.ToList());
        var rowDone = new bool[rows.Count]; var entryAir = new Dictionary<string, DateTime>();
        void Pair(List<HashSet<string>?> candidates)
        {
            var pairs = new List<(double Gap, int Row, ScheduleEntry Entry)>();
            for (int i = 0; i < rows.Count; i++)
            {
                if (rowDone[i] || candidates[i] is null) continue;
                foreach (var id in candidates[i]!)
                    if (bySong.TryGetValue(id, out var es))
                        foreach (var e in es)
                        {
                            if (entryAir.ContainsKey(e.Id)) continue;
                            var gap = Math.Abs((e.ScheduledTime!.Value - rows[i].Time).TotalSeconds);
                            if (gap <= PairWindow.TotalSeconds) pairs.Add((gap, i, e));
                        }
            }
            foreach (var (_, ri, e) in pairs.OrderBy(x => x.Gap).ThenBy(x => rows[x.Row].Time).ThenBy(x => x.Entry.ScheduledTime))
            {
                if (rowDone[ri] || entryAir.ContainsKey(e.Id)) continue;
                rowDone[ri] = true; entryAir[e.Id] = rows[ri].Time;
            }
        }
        Pair(exactIds); Pair(looseIds);

        // rows the file cannot vouch for: no library song, or only a loose guess that no entry took
        var doubtful = new List<AirRow>();
        for (int i = 0; i < rows.Count; i++)
            if (!rowDone[i] && (exactIds[i] is null)) doubtful.Add(rows[i]);

        // the stretches the file really covers: runs of lines no more than MaxGap apart
        var times = rows.Select(r => r.Time).OrderBy(x => x).ToList();
        var segments = new List<(DateTime Start, DateTime End)>();
        var segStart = times[0]; var prev = times[0];
        foreach (var tm in times.Skip(1))
        {
            if (tm - prev > MaxGap) { segments.Add((segStart, prev)); segStart = tm; }
            prev = tm;
        }
        segments.Add((segStart, prev));

        string ArtistOf(Song s) => artistNames.GetValueOrDefault(s.ArtistId) ?? "";
        foreach (var e in entries)
        {
            var song = songs.GetValueOrDefault(e.SongId!);
            if (song is null) continue;
            var sched = e.ScheduledTime!.Value;
            PlanItem Item(PlanKind k, DateTime? aired, string? note = null) => new(e.Id, song.Id, song.Title, ArtistOf(song), sched, k, aired, e.AirStatus, e.PlayedAt, note);
            bool paired = entryAir.TryGetValue(e.Id, out var air);
            bool inSegment = segments.Any(sg => sched >= sg.Start && sched <= sg.End);
            bool inSpan = sched >= plan.First && sched <= plan.Last;
            if (e.AirManual)
            {
                if (paired || inSpan) plan.Items.Add(Item(PlanKind.SkippedManual, paired ? air : null));
                continue;
            }
            if (paired) { plan.Items.Add(Item(PlanKind.Played, air)); continue; }
            if (!inSpan) { plan.Items.Add(Item(PlanKind.Unchanged, null)); continue; }
            if (!inSegment) { plan.Items.Add(Item(PlanKind.Uncertain, null, "inside a gap in the file")); continue; }
            if (plan.Last!.Value - sched < Margin) { plan.Items.Add(Item(PlanKind.Uncertain, null, "too close to the end of the file to tell")); continue; }
            var near = doubtful.Where(r => Math.Abs((r.Time - sched).TotalSeconds) <= Margin.TotalSeconds).OrderBy(r => Math.Abs((r.Time - sched).TotalSeconds)).FirstOrDefault();
            if (near is not null) { plan.Items.Add(Item(PlanKind.Uncertain, null, $"a line the library does not match at {near.Time:HH:mm:ss}: {near.Title}" + (near.Artist.Length > 0 ? " - " + near.Artist : ""))); continue; }
            plan.Items.Add(Item(PlanKind.Missed, null));
        }
        // Lines for a library song that no entry accounts for. Only an exact, unambiguous match is ever recorded as a play; anything else is listed and not written.
        var existing = Db.Rows(c, "SELECT song_id, played_at FROM air_extras WHERE station_id = @s AND played_at >= @a AND played_at <= @b",
                new { s = t.StationId, a = plan.First!.Value - SameAiring - SameAiring, b = plan.Last!.Value + SameAiring + SameAiring })
            .Select(r => (Song: r[0]!.ToString()!, At: Db.ParseDateTime(r[1]))).Where(x => x.At is not null).ToList();
        var playedAt = plan.Items.Where(x => x.Kind is PlanKind.Played or PlanKind.SkippedManual && x.Aired is not null).Select(x => (x.SongId, Time: x.Aired!.Value)).ToList();
        bool Near(DateTime a, DateTime b) => Math.Abs((a - b).TotalSeconds) <= SameAiring.TotalSeconds;
        var added = new List<(string SongId, DateTime Time)>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (rowDone[i]) continue;
            var ids = exactIds[i] ?? looseIds[i];
            if (ids is null) { plan.Unmatched.Add(rows[i]); continue; }
            foreach (var id in ids) plan.AirKeys.Add((id, rows[i].Time));
            var song = songList.First(k => ids.Contains(k.Song.Id));
            bool exact = exactIds[i] is not null;
            string? why = null;
            if (!exact) why = "loose match";
            else if (ids.Count != 1) why = "ambiguous: several songs match";
            else if (IsUnknownArtist(rows[i].Artist) && (byExact.GetValueOrDefault(NormalizeExact(rows[i].Title))?.Count ?? 0) != 1) why = "ambiguous: the artist is unknown and several songs have this title";
            else if (rows[i].Time < Clock() - ExtraMaxAge) why = "older than 30 days";
            if (why is null && playedAt.Any(x => x.SongId == song.Song.Id && Near(x.Time, rows[i].Time))) continue;      // the same airing as a scheduled play
            if (why is null && added.Any(x => x.SongId == song.Song.Id && Near(x.Time, rows[i].Time))) continue;         // two lines of one airing: one play
            if (why is null) added.Add((song.Song.Id, rows[i].Time));
            bool have = why is null && existing.Any(x => x.Song == song.Song.Id && Near(x.At!.Value, rows[i].Time));
            plan.AiredNotScheduled.Add(new AiredNotScheduled(rows[i], song.Song.Id, song.Song.Title, song.Artist, Loose: !exact, Recordable: why is null, AlreadyRecorded: have, Reason: why));
        }
        plan.ExtrasToRemove = RemovableExtras(c, null, plan).Count;
        return plan;
    }

    /// <summary>Read the file and plan from it. Lines that could not be read are on the plan.</summary>
    public ReconcilePlan PlanFromFile(Tenant t, DateOnly date, string path)
    {
        StationService.RequireLicensed(_db, t.StationId);
        var profile = AsPlayedProfile.From(_settings.Get());
        var parsed = ParseFile(path, profile, date);
        var plan = Plan(t, date, parsed.Rows, path);
        plan.Problems.AddRange(parsed.Problems);
        return plan;
    }

    // ── Applying ──────────────────────────────────────────────────────────────

    /// <summary>Write the plan: entries paired with an air row become "played" at its time, scheduled music inside the file's span that did not
    /// air becomes "missed". One transaction; the songs' totals and last plays are recounted. An entry a person set by hand is never changed, and
    /// running the same plan again changes nothing. Uncertain entries are left as they are.</summary>
    /// <summary>The unscheduled plays a run takes back: ones the file now pairs with a scheduled play of the song (within a couple of minutes; any source but a person's), and ones
    /// recorded from this same file that none of its unscheduled lines matches any more, wherever they fall in it (the file was replaced by a corrected one, or the times
    /// shifted). Plays a person added, and plays from another file, are never touched; lines older than 30 days that are still in the file keep theirs.</summary>
    private static List<(string Id, string SongId)> RemovableExtras(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? tx, ReconcilePlan plan)
    {
        var result = new List<(string, string)>();
        var paired = plan.Played.Where(i => i.Aired is not null).ToLookup(i => i.SongId, i => i.Aired!.Value);
        var keys = plan.AirKeys.ToLookup(k => k.SongId, k => k.Time);
        foreach (var r in Db.Rows(c, "SELECT id, song_id, played_at, source FROM air_extras WHERE station_id = @s AND source <> 'manual'", new { s = plan.Tenant.StationId }, tx))
        {
            if (Db.ParseDateTime(r[2]) is not { } at) continue;
            var song = r[1]!.ToString()!;
            bool near(DateTime x) => Math.Abs((x - at).TotalSeconds) <= SameAiring.TotalSeconds;
            bool isPaired = paired[song].Any(near);
            bool stale = plan.Source.Length > 0 && string.Equals(r[3]?.ToString() ?? "", plan.Source, StringComparison.OrdinalIgnoreCase) && !keys[song].Any(near);
            if (isPaired || stale) result.Add((r[0]!.ToString()!, song));
        }
        return result;
    }

    /// <summary>Write the plan. Unscheduled plays are only recorded when the file is trusted (see <see cref="ReconcilePlan.ExtrasTrustProblem"/>) or <paramref name="force"/> is
    /// set (the person confirmed the warning).</summary>
    public ApplyResult Apply(ReconcilePlan plan, bool force = false)
    {
        StationService.RequireLicensed(_db, plan.Tenant.StationId);
        lock (Gate)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var songs = new HashSet<string>();
            int played = 0, moved = 0, missed = 0, changed = 0, skipped = 0;
            foreach (var item in plan.Items.Where(i => i.Kind is PlanKind.Played or PlanKind.Missed))
            {
                var e = Db.QueryOne<ScheduleEntry>(c, "SELECT e.* FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE e.id = @e AND l.station_id = @s",
                    new { e = item.EntryId, s = plan.Tenant.StationId }, tx);
                if (e is null || e.SongId != item.SongId || e.AirManual) { skipped++; continue; }
                var status = item.Kind == PlanKind.Played ? "played" : "missed";
                DateTime? at = item.Kind == PlanKind.Played ? item.Aired : null;
                if (item.Kind == PlanKind.Played) { played++; if (item.Moved) moved++; } else missed++;
                if (e.AirStatus == status && e.PlayedAt == at) continue;
                Db.Execute(c, "UPDATE schedule_entries SET played_at = @p, air_status = @st, air_manual = 0 WHERE id = @id", new { p = at, st = status, id = e.Id }, tx);
                songs.Add(e.SongId!); changed++;
            }
            // plays that aired without being scheduled: take back the stale ones, record the new ones (the unique key keeps a re-run from duplicating)
            int xAdded = 0, xRemoved = 0;
            foreach (var (id, songId) in RemovableExtras(c, tx, plan))
            {
                xRemoved += Db.Execute(c, "DELETE FROM air_extras WHERE id = @id", new { id }, tx);
                songs.Add(songId);
            }
            var source = plan.Source.Length > 0 ? plan.Source : "as-played";
            var playedItems = plan.Played.Where(i => i.Aired is not null).ToList();
            foreach (var a in plan.AiredNotScheduled.Where(a => a.Recordable && (force || plan.ExtrasTrustProblem is null)))
            {
                if (Db.Scalar(c, "SELECT 1 FROM songs WHERE id = @id AND group_id = @g", new { id = a.SongId, g = plan.Tenant.GroupId }, tx) is null) continue;
                if (playedItems.Any(i => i.SongId == a.SongId && Math.Abs((i.Aired!.Value - a.Row.Time).TotalSeconds) <= SameAiring.TotalSeconds)) continue;   // the same airing as a scheduled play
                if (Db.Scalar(c, "SELECT 1 FROM air_extras WHERE station_id = @s AND song_id = @song AND played_at >= @lo AND played_at <= @hi",
                        new { s = plan.Tenant.StationId, song = a.SongId, lo = a.Row.Time - SameAiring, hi = a.Row.Time + SameAiring }, tx) is not null) continue;      // already there
                var n = Db.Execute(c, "INSERT OR IGNORE INTO air_extras (id, station_id, song_id, played_at, source, created_at) VALUES (@id, @s, @song, @at, @src, @now)",
                    new { id = Guid.NewGuid().ToString(), s = plan.Tenant.StationId, song = a.SongId, at = a.Row.Time, src = source, now = DateTime.UtcNow }, tx);
                if (n > 0) { xAdded += n; songs.Add(a.SongId); }
            }
            Engine.RecomputeSongHistory(c, songs, tx: tx);
            tx.Commit();
            return new ApplyResult(played, moved, missed, changed, skipped, xAdded, xRemoved);
        }
    }

    // ── By hand ───────────────────────────────────────────────────────────────

    private static ScheduleEntry ScopedEntry(Microsoft.Data.Sqlite.SqliteConnection c, Tenant t, string entryId, Microsoft.Data.Sqlite.SqliteTransaction tx)
        => Db.QueryOne<ScheduleEntry>(c, "SELECT e.* FROM schedule_entries e JOIN schedule_logs l ON l.id = e.log_id WHERE e.id = @e AND l.station_id = @s",
               new { e = entryId, s = t.StationId }, tx) ?? throw new NotFoundException("Entry not found");

    /// <summary>A person's call about one entry: it "played" (at the given time, or as scheduled when none) or "missed" (did not air). The automatic
    /// reconcile will not change it.</summary>
    public void SetAir(Tenant t, string entryId, string status, DateTime? playedAt)
    {
        StationService.RequireLicensed(_db, t.StationId);
        if (status is not ("played" or "missed")) throw new DomainException("The status must be played or missed.");
        lock (Gate)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var e = ScopedEntry(c, t, entryId, tx);
            if (e.SongId is null) throw new DomainException("This position has no song.");
            if (status == "played" && playedAt is not null && e.ScheduledTime is { } sched && Math.Abs((playedAt.Value - sched).TotalHours) > 24)
                throw new DomainException("The time it aired must be within a day of its scheduled time.");
            e.AirStatus = status; e.PlayedAt = status == "played" ? playedAt : null; e.AirManual = true;
            Db.Update(c, e, tx);
            Engine.RecomputeSongHistory(c, new[] { e.SongId }, tx: tx);
            tx.Commit();
        }
    }

    /// <summary>A play that aired without being scheduled, put in by hand: it counts against the song like a scheduled play and the as-played reconcile never touches it.</summary>
    public AirExtra AddExtraPlay(Tenant t, string songId, DateTime playedAt)
    {
        StationService.RequireLicensed(_db, t.StationId);
        lock (Gate)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            if (Db.Scalar(c, "SELECT 1 FROM songs WHERE id = @id AND group_id = @g", new { id = songId, g = t.GroupId }, tx) is null) throw new NotFoundException("Song not found");
            var x = new AirExtra { StationId = t.StationId, SongId = songId, PlayedAt = playedAt, Source = "manual" };
            if (Db.Scalar(c, "SELECT 1 FROM air_extras WHERE station_id = @s AND song_id = @song AND played_at = @at", new { s = t.StationId, song = songId, at = playedAt }, tx) is not null)
                throw new DomainException("That play is already recorded.");
            Db.Insert(c, x, tx);
            Engine.RecomputeSongHistory(c, new[] { songId }, tx: tx);
            tx.Commit();
            return x;
        }
    }

    public void RemoveExtraPlay(Tenant t, string id)
    {
        StationService.RequireLicensed(_db, t.StationId);
        lock (Gate)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var x = Db.QueryOne<AirExtra>(c, "SELECT * FROM air_extras WHERE id = @id AND station_id = @s", new { id, s = t.StationId }, tx) ?? throw new NotFoundException("Play not found");
            Db.Execute(c, "DELETE FROM air_extras WHERE id = @id", new { id }, tx);
            Engine.RecomputeSongHistory(c, new[] { x.SongId }, tx: tx);
            tx.Commit();
        }
    }

    /// <summary>The recorded unscheduled plays of a station in a period, with their songs.</summary>
    public List<ExtraView> ListExtraViews(Tenant t, DateTime from, DateTime to)
    {
        using var c = _db.Open();
        return Db.Rows(c, "SELECT x.id, x.played_at, s.title, COALESCE(a.name, ''), x.source FROM air_extras x JOIN songs s ON s.id = x.song_id LEFT JOIN artists a ON a.id = s.artist_id WHERE x.station_id = @s AND x.played_at >= @a AND x.played_at < @b ORDER BY x.played_at DESC",
                new { s = t.StationId, a = from, b = to })
            .Select(r => new ExtraView(r[0]!.ToString()!, Db.ParseDateTime(r[1]) ?? default, r[2]?.ToString() ?? "", r[3]?.ToString() ?? "", r[4]?.ToString() ?? "")).ToList();
    }

    public List<AirExtra> ListExtras(Tenant t, DateTime from, DateTime to)
    {
        using var c = _db.Open();
        return Db.Query<AirExtra>(c, "SELECT * FROM air_extras WHERE station_id = @s AND played_at >= @a AND played_at < @b ORDER BY played_at", new { s = t.StationId, a = from, b = to });
    }

    /// <summary>Back to as scheduled: nothing known about whether it aired.</summary>
    public void ClearAir(Tenant t, string entryId)
    {
        StationService.RequireLicensed(_db, t.StationId);
        lock (Gate)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var e = ScopedEntry(c, t, entryId, tx);
            e.ClearAir();
            Db.Update(c, e, tx);
            Engine.RecomputeSongHistory(c, new[] { e.SongId }, tx: tx);
            tx.Commit();
        }
    }
}
