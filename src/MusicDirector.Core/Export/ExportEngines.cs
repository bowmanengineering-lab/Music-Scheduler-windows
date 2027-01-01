using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MusicDirector.Core.Export;

public sealed class ExportException : Exception
{
    public ExportException(string message) : base(message) { }
}

/// <summary>One log line as the export engines see it (the web app's enrich_entry dict).</summary>
public sealed class ExportEntry
{
    public string ScheduledTime { get; set; } = "";   // "HH:MM:SS" or ""
    public string CutId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public int DurationSec { get; set; }
    public string CategoryCode { get; set; } = "";
    public string CategoryName { get; set; } = "";
    public int? Bpm { get; set; }
    public string Key { get; set; } = "";
    public string FilePath { get; set; } = "";
    public int Position { get; set; }
    /// <summary>The log hour the line belongs to (a line that runs past :59 stays in its hour); null when unknown.</summary>
    public int? Hour { get; set; }
    /// <summary>A FAAI breaknote placeholder: Title is the breaknote's name, DurationSec its estimated length.</summary>
    public bool Breaknote { get; set; }
    /// <summary>A breaknote slot with no event chosen yet: its title is the plain word "Breaknote", not a real breaknote name.</summary>
    public bool NamelessBreaknote { get; set; }
    /// <summary>A clock Timesync, written to the FAAI log as a Fixed Time Marker (soft, or hard when HardMarker) aimed at TargetSeconds into the hour.</summary>
    public bool TimeMarker { get; set; }
    public bool HardMarker { get; set; }
    /// <summary>A clock spot break, for the automation logs that carry one as a STOPSET line; Title is the user's own (it tells the merge software which break to load), StartSeconds where it starts in the hour (DurationSec is its length).</summary>
    public bool SpotBreak { get; set; }
    public int StartSeconds { get; set; }
    /// <summary>Scott/SS32 sync field: "*" when a soft time sync comes just before this song, "#" when a hard one does, else "".</summary>
    public string SyncMark { get; set; } = "";
    /// <summary>Whole seconds of intro (0 = none), the release year (0 = none) and the automation (media) category, for the Scott log.</summary>
    public int IntroSec { get; set; }
    public int Year { get; set; }
    public string AutomationCategory { get; set; } = "";
    /// <summary>The song's ending: F, C, ! or "".</summary>
    public string Ending { get; set; } = "";
    public int TargetSeconds { get; set; }
    /// <summary>What the line is (an ExportKind): only the printed log carries anything but songs.</summary>
    public string Kind { get; set; } = ExportKind.Song;
    public bool IsSong => Kind == ExportKind.Song;

    public string Field(string key) => key switch
    {
        "scheduled_time" => ExportEngines.FmtTime(ScheduledTime, "HH:MM:SS"),
        "cut_id" => CutId,
        "title" => Title,
        "artist" => Artist,
        "duration_sec" => !IsSong && DurationSec <= 0 ? "" : ExportEngines.FmtDuration(DurationSec, "seconds"),   // a note or time sync has no length: blank, not 0:00
        "duration_mmss" => !IsSong && DurationSec <= 0 ? "" : ExportEngines.FmtDuration(DurationSec, "MM:SS"),
        "category_code" => CategoryCode,
        "category_name" => CategoryName,
        "bpm" => Bpm is > 0 ? Bpm.Value.ToString(CultureInfo.InvariantCulture) : "",
        "key" => Key,
        "file_path" => FilePath,
        "ending" => Ending,
        "position" => Position.ToString(CultureInfo.InvariantCulture),
        "kind" => ExportKind.Label(Kind),
        _ => "",
    };
}

/// <summary>The kinds of line the printed log shows (the other exports only ever have songs, and FAAI breaknotes/timesyncs).</summary>
public static class ExportKind
{
    public const string Song = "song", SpotBreak = "spot_break", News = "news", Liner = "liner", Jingle = "jingle", Sweeper = "sweeper",
        Promo = "promo", Faai = "faai", Timesync = "timesync", Note = "note", Empty = "empty";

    public static readonly string[] All = { Song, SpotBreak, News, Liner, Jingle, Sweeper, Promo, Faai, Timesync, Note, Empty };

    public static string Label(string kind) => kind switch
    {
        Song => "Song", SpotBreak => "Spot Break", News => "News", Liner => "Liner", Jingle => "Jingle", Sweeper => "Sweeper",
        Promo => "Promo", Faai => "Breaknote", Timesync => "Time Sync", Note => "Note", Empty => "Unscheduled", _ => kind,
    };

    /// <summary>The plural used in the printed subtitle ("24 spot breaks").</summary>
    public static string Plural(string kind, int n) => kind switch
    {
        Song => n == 1 ? "song" : "songs", SpotBreak => n == 1 ? "spot break" : "spot breaks", Faai => n == 1 ? "breaknote" : "breaknotes",
        Timesync => n == 1 ? "time sync" : "time syncs", Empty => n == 1 ? "unscheduled slot" : "unscheduled slots", Note => n == 1 ? "note" : "notes",
        _ => Label(kind).ToLowerInvariant(),   // news, liner, jingle, sweeper, promo read the same either way
    };
}

public sealed record FormatInfo(string Key, string Label, string Extension, string MediaType, string Description, string Encoding = "utf-8");

/// <summary>Python csv.writer-compatible quoting (QUOTE_MINIMAL, CRLF line endings).</summary>
public static class Csv
{
    public static string Row(IEnumerable<string> fields, char delimiter = ',')
    {
        var sb = new StringBuilder();
        bool first = true;
        foreach (var f in fields)
        {
            if (!first) sb.Append(delimiter);
            first = false;
            var s = f ?? "";
            bool quote = false;
            if (s.IndexOf(delimiter) >= 0 || s.Contains('"') || s.Contains('\r') || s.Contains('\n')) quote = true;
            if (quote) sb.Append('"').Append(s.Replace("\"", "\"\"")).Append('"');
            else sb.Append(s);
        }
        return sb.ToString();
    }
}

public static class ExportEngines
{
    public static readonly IReadOnlyDictionary<string, FormatInfo> FormatTypes = new Dictionary<string, FormatInfo>
    {
        ["csv"] = new("csv", "Generic CSV", "csv", "text/csv", "Comma-separated values. Compatible with any system that accepts CSV import."),
        ["m3u"] = new("m3u", "M3U Playlist", "m3u", "audio/x-mpegurl", "Extended M3U playlist. Compatible with AzuraCast, SAM Broadcaster, Liquidsoap, and most streaming automation."),
        ["playit"] = new("playit", "PlayIt Live", "pipl", "text/plain", "PlayIt Playout Log Format 2.0. Tab-delimited, hour-grouped. Import via PlayIt Live > Merge Music Log."),
        ["faai"] = new("faai", "FAAI", "pipl", "text/plain", "FAAI log: PlayIt Playout Log Format 2.0 with | between fields, carts for songs and other audio, and Futuri AudioAI Breaknote lines."),
        ["scott"] = new("scott", "Scott Studios / SS32 (.ASC)", "asc", "text/plain", "Scott Studios SS32 schedule as the station's own SS32 logs: comma-delimited, one YYMMDD.ASC file per day (the name is set in Settings). Time syncs are SOFT SYNC / HARD SYNC lines with * or #; a song or element can carry * # or . itself.", "cp1252"),
        ["wideorbit_log"] = new("wideorbit_log", "WideOrbit Automation log", "log", "text/plain", "WideOrbit automation log as the station's own WideOrbit logs: comma-delimited text, 17 fields a line, one YYMMDD.LOG file per day (the name is set in Settings). Breaknotes go out under their own title, time syncs as lines with * or #.", "cp1252"),
        ["nexgen"] = new("nexgen", "Prophet NexGen", "log", "text/plain", "Prophet Systems NexGen music log. INI-style header with CSV entries."),
        ["wideorbit"] = new("wideorbit", "WideOrbit Automation (WOA)", "csv", "text/csv", "WideOrbit Automation direct import CSV."),
        ["natural_log"] = new("natural_log", "Natural Log (NL)", "nlx", "text/plain", "Natural Log fixed-width format, written as Windows-1252 (cp1252) text.", "cp1252"),
        ["enco"] = new("enco", "Enco DAD", "log", "text/plain", "Enco Digital Audio Delivery music log import."),
        ["simian"] = new("simian", "BSI Simian", "log", "text/plain", "BSI Simian automation log import."),
        ["custom"] = new("custom", "Custom Delimited", "txt", "text/plain", "Fully configurable delimited file. Choose fields, delimiter, and labels in Settings."),
        ["print_html"] = new("print_html", "Printed Log (HTML)", "html", "text/html", "Human-readable log formatted for printing. Open in any browser and print."),
    };

    public static readonly IReadOnlyDictionary<string, string> CustomFields = new Dictionary<string, string>
    {
        ["scheduled_time"] = "Scheduled Time",
        ["cut_id"] = "Cut ID",
        ["title"] = "Title",
        ["artist"] = "Artist",
        ["duration_sec"] = "Duration (seconds)",
        ["duration_mmss"] = "Duration (MM:SS)",
        ["category_code"] = "Category Code",
        ["category_name"] = "Category Name",
        ["bpm"] = "BPM",
        ["key"] = "Musical Key",
        ["file_path"] = "File Path",
        ["ending"] = "Ending",
    };

    /// <summary>The fields a printed log can show: the export fields plus the line's kind.</summary>
    public static readonly IReadOnlyDictionary<string, string> PrintFields = CustomFields.Concat(new[] { new KeyValuePair<string, string>("kind", "Kind") }).ToDictionary(kv => kv.Key, kv => kv.Value);

    public sealed record FieldSpec(string Field, string Label, string Width = "");

    public static readonly FieldSpec[] DefaultPrintColumns =
    {
        new("scheduled_time", "Time", "70px"), new("cut_id", "Cut ID", "60px"), new("title", "Title"),
        new("artist", "Artist"), new("duration_mmss", "Dur", "50px"), new("ending", "End", "40px"), new("category_code", "Cat", "50px"),
    };

    public static readonly FieldSpec[] DefaultCustomFields =
    {
        new("scheduled_time", "Time"), new("cut_id", "Cut ID"), new("title", "Title"),
        new("artist", "Artist"), new("duration_mmss", "Duration"), new("category_code", "Category"),
    };

    // ── Formatting helpers ────────────────────────────────────────────────────

    public static string FmtTime(string? t, string fmt = "HH:MM:SS")
    {
        if (string.IsNullOrEmpty(t)) return "";
        var parts = t.Split(':');
        if (parts.Length < 2) return t;
        if (!int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m)) return t;
        int s = parts.Length > 2 && int.TryParse(parts[2].Split('.')[0], out var ss) ? ss : 0;
        return fmt switch
        {
            "HH:MM" => $"{h:00}:{m:00}",
            "HHMMSS" => $"{h:00}{m:00}{s:00}",
            "HHMM" => $"{h:00}{m:00}",
            _ => $"{h:00}:{m:00}:{s:00}",
        };
    }

    public static string FmtDuration(int secs, string fmt = "seconds")
    {
        if (secs < 0) secs = 0;
        switch (fmt)
        {
            case "MM:SS": return $"{secs / 60}:{secs % 60:00}";
            case "MMSS":
                if (secs > 99 * 60 + 59) secs = 99 * 60 + 59;
                return $"{secs / 60:00}{secs % 60:00}";
            default: return secs.ToString(CultureInfo.InvariantCulture);
        }
    }

    private static readonly Regex ControlRe = new("[\x00-\x1f\x7f-\x9f\u2028\u2029]", RegexOptions.Compiled);
    private static readonly Regex PlainNumberRe = new(@"^[+-]?\d+(\.\d+)?$", RegexOptions.Compiled);

    /// <summary>Make a value safe for a line-based log format: control characters and the
    /// delimiter become spaces, so a title can never start a new playout line or shift a column.</summary>
    public static string Clean(string? value, string? delimiter = null)
    {
        var s = ControlRe.Replace(value ?? "", " ");
        if (!string.IsNullOrEmpty(delimiter)) s = s.Replace(delimiter, " ");
        return s.Trim();
    }

    /// <summary>Neutralise spreadsheet formula injection.</summary>
    public static string CsvSafe(string? value)
    {
        var s = value ?? "";
        if (s.Length > 0 && (s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') && !PlainNumberRe.IsMatch(s)) return "'" + s;
        return s;
    }

    private static readonly Encoding Cp1252 = GetCp1252();

    private static Encoding GetCp1252()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1252, new EncoderReplacementFallback("?"), new DecoderReplacementFallback("?"));
        }
        catch { return Encoding.Latin1; }
    }

    public static Encoding EncodingFor(string fmt) =>
        FormatTypes.TryGetValue(fmt, out var f) && f.Encoding == "cp1252" ? Cp1252 : new UTF8Encoding(false);

    public static string ToCp1252(string value) => Cp1252.GetString(Cp1252.GetBytes(value));

    // ── File name pattern: the tokens YYYY YY MM DD STATION, everything else literal (DDMMYY.LOG -> 020127.LOG) ──

    public static bool SupportsFilePattern(string fmt) => fmt is not ("playit" or "faai");

    public static string DefaultFilePattern(string fmt) =>
        fmt == "scott" ? "YYMMDD.ASC" : fmt == "wideorbit_log" ? "YYMMDD.LOG" : "STATION_YYYYMMDD." + (FormatTypes.TryGetValue(fmt, out var i) ? i.Extension : "txt");

    private static readonly Regex PatternToken = new("YYYY|YY|MM|DD|STATION", RegexOptions.Compiled);
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

    /// <summary>Null when the pattern is usable (empty means the format's default); otherwise what is wrong with it.</summary>
    public static string? FilePatternProblem(string? pattern)
    {
        var p = (pattern ?? "").Trim();
        if (p.Length == 0) return null;
        if (p.Length > 60) return "keep it under 60 characters.";
        if (NameShapeProblem(p) is { } shape) return shape;
        if (!Regex.IsMatch(p, "YYYY|YY|MM|DD")) return "include a date (DD, MM, YY or YYYY, in capitals) so each day gets its own file.";
        return null;
    }

    /// <summary>What makes a file name unusable on Windows whatever its length or content: characters, dots, and device names (the part before the first dot decides).</summary>
    private static string? NameShapeProblem(string name)
    {
        if (!Regex.IsMatch(name, @"^[A-Za-z0-9_.\-]+$")) return "use only letters, digits, _ - and . (no folders or spaces).";
        if (name.StartsWith('.') || name.EndsWith('.') || name.Contains("..")) return "it cannot start or end with a dot or contain \"..\".";
        var dot = name.IndexOf('.');
        if (ReservedNames.Contains(dot < 0 ? name : name[..dot])) return "that name is reserved by Windows.";
        return null;
    }

    public static string ExpandFilePattern(string pattern, DateOnly d, string station)
    {
        var name = PatternToken.Replace(pattern, m => m.Value switch
        {
            "YYYY" => d.Year.ToString("0000", CultureInfo.InvariantCulture),
            "YY" => (d.Year % 100).ToString("00", CultureInfo.InvariantCulture),
            "MM" => d.Month.ToString("00", CultureInfo.InvariantCulture),
            "DD" => d.Day.ToString("00", CultureInfo.InvariantCulture),
            _ => SafeFilenamePart(station),
        });
        if (NameShapeProblem(name) is not null) throw new ExportException("The export file name pattern produces an unusable file name (" + name + "). Fix it in Settings.");
        return name;
    }

    public static string SafeFilenamePart(string? value, string fallback = "station")
    {
        var s = Regex.Replace(value ?? "", "[^A-Za-z0-9_-]", "_").Trim('_');
        if (s.Length > 80) s = s[..80];
        return s.Length == 0 ? fallback : s;
    }

    private static Dictionary<int, List<ExportEntry>> ByHour(IEnumerable<ExportEntry> entries)
    {
        var d = new Dictionary<int, List<ExportEntry>>();
        foreach (var e in entries)
        {
            var raw = e.ScheduledTime ?? "";
            int h = -1;
            if (raw.Length > 0 && int.TryParse(raw.Split(':')[0], out var hh)) h = hh;
            if (h is < 0 or > 23) continue;   // untimed entries would air at midnight; skip them
            if (!d.TryGetValue(h, out var list)) d[h] = list = new List<ExportEntry>();
            list.Add(e);
        }
        return d;
    }

    private static string Join(IEnumerable<string> lines) => string.Join("\r\n", lines) + "\r\n";

    // ── Engines ───────────────────────────────────────────────────────────────

    public static string EngineCsv(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var sb = new StringBuilder();
        sb.Append(Csv.Row(new[] { "Time", "Cut ID", "Title", "Artist", "Duration", "Category", "BPM", "Key", "File Path" })).Append("\r\n");
        foreach (var e in entries)
        {
            sb.Append(Csv.Row(new[]
            {
                FmtTime(e.ScheduledTime), e.CutId, e.Title, e.Artist, FmtDuration(e.DurationSec, "MM:SS"), e.CategoryCode,
                e.Bpm is > 0 ? e.Bpm.Value.ToString(CultureInfo.InvariantCulture) : "", e.Key, e.FilePath,
            }.Select(CsvSafe))).Append("\r\n");
        }
        return sb.ToString();
    }

    public static string EngineM3u(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var lines = new List<string> { "#EXTM3U", $"# Music Director schedule — {Clean(station)} — {Clean(logDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}", "" };
        foreach (var e in entries)
        {
            int secs = e.DurationSec > 0 ? e.DurationSec : -1;
            var artist = Clean(e.Artist);
            var title = Clean(e.Title);
            var label = artist.Length > 0 ? $"{artist} - {title}" : title;
            var scheduled = FmtTime(e.ScheduledTime);
            var ext = $"#EXTINF:{secs},{label}";
            if (scheduled.Length > 0) ext += $"\n# Scheduled: {scheduled}";
            var cat = Clean(e.CategoryCode);
            if (cat.Length > 0) ext += $"\n# Category: {cat}";
            var path = Clean(e.FilePath);
            if (path.Length > 0) { lines.Add(ext); lines.Add(path); }
        }
        return string.Join("\n", lines) + "\n";
    }

    public static string EnginePlayIt(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        const string Tab = "\t";
        var lines = new List<string>
        {
            "-- PlayIt Playout Log Format 2.0 --", "-- Delimiter=TAB --",
            $"# Station: {Clean(station)}  |  Date: {Clean(logDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}",
            "# Generated by Music Director (FAAI)",
        };
        var byHour = ByHour(entries);
        foreach (var hour in byHour.Keys.OrderBy(h => h))
        {
            lines.Add("-- Hour --");
            foreach (var e in byHour[hour])
            {
                var t = FmtTime(e.ScheduledTime);
                var cart = Clean(e.CutId, Tab);
                var recon = Clean(e.Position.ToString(CultureInfo.InvariantCulture), Tab);
                var artist = Clean(e.Artist);
                var title = Clean(e.Title);
                var label = artist.Length > 0 && title.Length > 0 ? $"{artist} — {title}" : (artist.Length > 0 ? artist : title);
                if (label.Length > 0) lines.Add("# " + label);
                lines.Add(string.Join(Tab, t, cart, "", recon));
            }
        }
        return Join(lines);
    }

    /// <summary>
    /// The log FAAI reads: PlayIt Playout Log Format 2.0 with "|" between fields (a UTF-8 file with a byte order mark), one "-- Hour --" block per log hour, and per line
    /// time|cart|text|, where cart is the cut id or, when chosen in Settings, the audio file's path. Songs and every other piece of audio (liners, jingles, sweepers, promos, spots) are a plain "time|cart||" line. A FAAI breaknote is
    /// "time||Futuri AudioAI Breaknote: BreaknoteName="name"; PlaceholderDuration=27s|". A clock Timesync is "time||Fixed Time Marker: Type=Soft; TargetTime=57m30s|" (Type=Hard when the sync is marked Hard). A line that runs past :59 keeps its hour, so its time can read 00:60:53.
    /// </summary>
    public static string EngineFaai(IReadOnlyList<ExportEntry> entries, bool audioByPath = false, string musicFolder = "")
    {
        const string Bar = "|";
        var lines = new List<string> { "\uFEFF-- PlayIt Playout Log Format 2.0 --", "-- Delimiter=| --" };
        static int? SecOfDay(string? t)
        {
            var p = (t ?? "").Split(':');
            if (p.Length < 2 || !int.TryParse(p[0], out var h) || !int.TryParse(p[1], out var m)) return null;
            int sec = p.Length > 2 && int.TryParse(p[2].Split('.')[0], out var ss) ? ss : 0;
            return h * 3600 + m * 60 + sec;
        }
        var groups = new SortedDictionary<int, List<string>>();
        foreach (var e in entries)
        {
            var at = SecOfDay(e.ScheduledTime);
            if (at is null) continue;   // an untimed line would air at midnight
            var hour = e.Hour is >= 0 and <= 23 ? e.Hour.Value : at.Value / 3600;
            var offset = ((at.Value - hour * 3600) % 86400 + 86400) % 86400;   // seconds into the log hour, past 3600 when the line runs over
            var time = $"{hour:00}:{offset / 60:00}:{offset % 60:00}";
            string line;
            if (e.Breaknote)
            {
                var name = Clean(e.Title, Bar).Replace("\"", "'");
                if (name.Length == 0) continue;
                line = $"{time}||Futuri AudioAI Breaknote: BreaknoteName=\"{name}\"; PlaceholderDuration={(e.DurationSec > 0 ? e.DurationSec : 27)}s|";
            }
            else if (e.TimeMarker)
            {
                var target = Math.Max(0, e.TargetSeconds);
                line = $"{time}||Fixed Time Marker: Type={(e.HardMarker ? "Hard" : "Soft")}; TargetTime={target / 60}m{target % 60}s|";
            }
            else
            {
                string cart;
                if (audioByPath)
                {
                    var path = (e.FilePath ?? "").Trim();
                    if (path.Length > 0 && !Path.IsPathRooted(path) && musicFolder.Length > 0) path = Path.Combine(musicFolder, path);
                    cart = Clean(path, Bar);
                }
                else cart = Clean(e.CutId, Bar);
                if (cart.Length == 0) continue;   // no cart id or path, nothing PlayIt could play
                line = $"{time}|{cart}||";
            }
            if (!groups.TryGetValue(hour, out var g)) groups[hour] = g = new List<string>();
            g.Add(line);
        }
        foreach (var (_, g) in groups) { lines.Add("-- Hour --"); lines.AddRange(g); }
        return Join(lines);
    }

    /// <summary>The time each line of a Scott-style log starts. The scheduler stamps every line of an hour with one time (the top of the hour); Scott wants a running sequence, so each line
    /// starts when the one before it ends. The hour stays and the minutes run on (00:71:56, 23:79:31, up to 99), never into the next hour. A clock time sync keeps its own target time and takes no room;
    /// so does a spot break when <paramref name="fixedSpots"/> (the SS32 schedule places a STOPSET at its own time for the merge program), otherwise it takes its place in the sequence.</summary>
    private static string[] RunningTimes(IReadOnlyList<ExportEntry> entries, bool fixedSpots)
    {
        var times = entries.Select(e => FmtTime(e.ScheduledTime, "HH:MM:SS") is { Length: > 0 } w ? w : "00:00:00").ToArray();
        bool Own(ExportEntry e) => e.TimeMarker || (fixedSpots && e.SpotBreak);
        // the hours whose songs all share one stamp (the top of the hour): the running clock starts from that stamp
        var stamp = new Dictionary<int, int>();
        foreach (var g in entries.Where(e => !e.TimeMarker && !e.SpotBreak && e.Hour is not null).GroupBy(e => e.Hour).Where(g => g.Count() > 1 && g.Select(x => x.ScheduledTime).Distinct().Count() == 1))
        {
            var f = FmtTime(g.First().ScheduledTime, "HH:MM:SS");
            if (f.Length == 8 && int.TryParse(f[3..5], out var gm) && int.TryParse(f[6..8], out var gs)) stamp[g.Key!.Value] = gm * 60 + gs;
        }
        var clock = new Dictionary<int, int>();
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i]; var when = times[i];
            if (Own(e) || e.Hour is not int h || !stamp.TryGetValue(h, out var baseSec) || when.Length != 8 || !int.TryParse(when[..2], out var hh)) continue;
            var at = clock.GetValueOrDefault(h);
            var t = baseSec + at;
            times[i] = $"{hh:00}:{Math.Min(t / 60, 99):00}:{t % 60:00}";   // two digits: an hour that runs past 99 minutes stops at 99
            clock[h] = at + Math.Max(0, e.DurationSec);
        }
        return times;
    }

    private static string Quoted(string? s) => "\"" + Clean(s).Replace('"', '\'') + "\"";
    private static string Mmss(int secs) { secs = Math.Max(0, secs); return $"{secs / 60:00}:{secs % 60:00}"; }
    /// <summary>A FAAI breaknote goes into the Scott/SS32 and WideOrbit logs as [GPT]name, whether or not its name already carries the prefix (the FAAI backend hands them over without it).</summary>
    private static string GptTitle(ExportEntry e) => e.NamelessBreaknote || e.Title.StartsWith("[GPT]", StringComparison.OrdinalIgnoreCase) ? e.Title : "[GPT]" + e.Title;

    private static string EndChar(string? s) => Clean(s, ",").Trim();   // the End field as typed (the element box allows one character)

    /// <summary>The WideOrbit automation log, laid out as the station's own WideOrbit logs are: comma-delimited, CR LF, no header, 17 fields on every line:
    /// HH:MM:SS, sync (* soft / # hard / . reset / empty), category, cart, "title", "artist", MM:SS, intro SS, end (one typed character or empty), year, then seven empty fields.
    /// A song's category is its automation category (else its category code). A non-music element has no category and ".." as its cart: a FAAI breaknote (its title as it is, e.g. [GPT]Weather),
    /// a spot break ("2:00 STOPSET") and a clock time sync ("TOH SYNC", or "30:00 SYNC" for a later target) whose sync field holds the * or #.</summary>
    public static string EngineWideOrbitLog(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        const string Pad = ",,,,,,,";   // fields 11 to 17
        var lines = new List<string>();
        var times = RunningTimes(entries, fixedSpots: false);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i]; var when = times[i];
            if (e.TimeMarker)
            {
                var target = Math.Max(0, e.TargetSeconds);
                lines.Add(string.Join(",", when, e.HardMarker ? "#" : "*", "", "..", Quoted(target == 0 ? "TOH SYNC" : $"{target / 60}:{target % 60:00} SYNC"), Quoted(""), "00:00", "00") + Pad + ",,");
                continue;
            }
            if (e.Breaknote || e.SpotBreak)
            {
                var title = e.Breaknote ? GptTitle(e) : e.Title;   // a spot break's title is the user's own (it tells the merge software which break to load)
                lines.Add(string.Join(",", when, e.SyncMark, "", "..", Quoted(title), Quoted(""), Mmss(e.DurationSec), "00", EndChar(e.Ending)) + Pad + ",");
                continue;
            }
            var cat = Clean(e.AutomationCategory.Length > 0 ? e.AutomationCategory : e.CategoryCode, ",");
            lines.Add(string.Join(",", when, e.SyncMark, cat, Clean(e.CutId, ","), Quoted(e.Title), Quoted(e.Artist), Mmss(e.DurationSec),
                Math.Clamp(e.IntroSec, 0, 99).ToString("00", CultureInfo.InvariantCulture), EndChar(e.Ending), e.Year > 0 ? e.Year.ToString("0000", CultureInfo.InvariantCulture) : "") + Pad);
        }
        return Join(lines);
    }

    /// <summary>The Scott Studios SS32 schedule (.ASC), laid out as the station's own SS32 logs are: comma-delimited (the fields are delimited, not fixed width), CR LF, no header:
    /// HH:MM:SS,sync,category,cart,"title","artist",MM:SS,intro,end,,, . The sync field is * soft, # hard, . reset (restarts the hour's clock at that line's time so the merge program can match
    /// imported commercials) or empty. A clock time sync is a line of its own with a "SOFT SYNC" or "HARD SYNC" title, "... !" as its artist and end M. A spot break is the commercial break the merge
    /// software reads: <c>HH:MM:SS,.,COM,DALIVE,"20:00 STOPSET 10:30",,10:30,,L,</c> at its own time, with the title the user typed for the element (it tells the merge which break to load; never generated or shortened), its length, and end L unless one is typed. A FAAI breaknote has no category,
    /// ".." as its cart and its title. Songs run on from the top of the hour as in the WideOrbit log.</summary>
    public static string EngineScott(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        static string Cap(string? s) { var t = Clean(s).Replace('"', '\''); if (t.Length <= 45) return t; return char.IsHighSurrogate(t[44]) ? t[..44] : t[..45]; }   // Scott shows the first 45 characters
        var lines = new List<string>();
        var times = RunningTimes(entries, fixedSpots: true);
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i]; var when = times[i];
            if (e.TimeMarker)
            {
                var name = e.HardMarker ? "HARD SYNC" : "SOFT SYNC";
                lines.Add($"{when},{(e.HardMarker ? "#" : "*")},,,\"{name}\",\"{name} !\",,,M,");
                continue;
            }
            if (e.SpotBreak)
            {
                // the title is the user's own ("20:00 STOPSET 10:30"): it tells the merge software which break to load, so it is never made up here
                var len = Mmss(e.DurationSec);
                var spotTitle = Clean(e.Title).Replace('"', '\'');   // as typed, whole (a quote would break the field, so it becomes an apostrophe)
                lines.Add($"{when},{(e.SyncMark.Length > 0 ? e.SyncMark : ".")},COM,DALIVE,\"{spotTitle}\",,{len},,{(EndChar(e.Ending).Length > 0 ? EndChar(e.Ending) : "L")},");
                continue;
            }
            if (e.Breaknote)
            {
                lines.Add($"{when},{e.SyncMark},,..,\"{Cap(GptTitle(e))}\",\"\",{Mmss(e.DurationSec)}" + (EndChar(e.Ending).Length > 0 ? $",,{EndChar(e.Ending)}," : ""));
                continue;
            }
            var cat = Clean(e.AutomationCategory.Length > 0 ? e.AutomationCategory : e.CategoryCode, ",");
            var intro = e.IntroSec > 0 ? Math.Clamp(e.IntroSec, 0, 99).ToString("00", CultureInfo.InvariantCulture) : "";
            lines.Add($"{when},{e.SyncMark},{cat},{Clean(e.CutId, ",")},\"{Cap(e.Title)}\",\"{Cap(e.Artist)}\",{Mmss(e.DurationSec)},{intro},{EndChar(e.Ending)},,,");
        }
        return Join(lines);
    }

    public static string EngineNexGen(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var lines = new List<string>
        {
            "[LOG]", $"Station={Clean(station)}", $"Date={Clean(logDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture))}", $"TotalTracks={entries.Count}", "[MUSIC]",
        };
        foreach (var e in entries)
            lines.Add($"{FmtTime(e.ScheduledTime)},{Clean(e.CutId, ",")},{FmtDuration(e.DurationSec, "MMSS")},{Clean(e.Title, ",")},{Clean(e.Artist, ",")},{Clean(e.CategoryCode, ",")}");
        return Join(lines);
    }

    public static string EngineWideOrbit(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var sb = new StringBuilder();
        sb.Append("[Header]\r\n");
        sb.Append($"Station={Clean(station)}\r\n");
        sb.Append($"LogDate={Clean(logDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture))}\r\n");
        sb.Append("FileType=MusicLog\r\n");
        sb.Append("[MusicLog]\r\n");
        sb.Append(Csv.Row(new[] { "TITLE", "ARTIST", "CART", "SECS", "HHMM", "CATEGORY" })).Append("\r\n");
        foreach (var e in entries)
        {
            sb.Append(Csv.Row(new[]
            {
                e.Title, e.Artist, e.CutId, FmtDuration(e.DurationSec), FmtTime(e.ScheduledTime, "HHMM"), e.CategoryCode,
            }.Select(v => CsvSafe(Clean(v))))).Append("\r\n");
        }
        return sb.ToString();
    }

    public const int NlCartWidth = 7;

    public static string EngineNaturalLog(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var tooLong = entries.Select(e => ToCp1252(Clean(e.CutId))).Where(c => c.Length > NlCartWidth).ToList();
        if (tooLong.Count > 0)
        {
            var shown = string.Join(", ", tooLong.Take(5)) + (tooLong.Count > 5 ? $" (+{tooLong.Count - 5} more)" : "");
            throw new ExportException($"Natural Log cart IDs are limited to {NlCartWidth} characters; {tooLong.Count} cut ID(s) are longer and would air the wrong cart: {shown}");
        }
        var lines = new List<string>
        {
            ToCp1252(Clean(station)),
            $"LOG DATE: {logDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)}",
            "",
            $"{"TIME",-7} {"CART",-8} {"TITLE",-28} {"ARTIST",-22} {"LEN",-6} CAT",
            new string('-', 80),
        };
        foreach (var e in entries)
        {
            var t = FmtTime(e.ScheduledTime, "HH:MM");
            var cart = ToCp1252(Clean(e.CutId));
            var title = Trunc(ToCp1252(Clean(e.Title)), 27);
            var artist = Trunc(ToCp1252(Clean(e.Artist)), 21);
            var dur = Trunc(FmtDuration(e.DurationSec, "MM:SS"), 6);
            var cat = Trunc(ToCp1252(Clean(e.CategoryCode)), 5);
            lines.Add($"{t,-7} {cart,-8} {title,-28} {artist,-22} {dur,-6} {cat}");
        }
        return Join(lines);
    }

    private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;

    public static string EngineEnco(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var lines = new List<string>
        {
            "; Enco DAD Music Log", $"; Station: {Clean(station)}", $"; Date: {Clean(logDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture))}", ";", "; TIME,CART,LENGTH,TITLE,ARTIST,CATEGORY",
        };
        foreach (var e in entries)
            lines.Add($"{FmtTime(e.ScheduledTime, "HHMM")},{Clean(e.CutId, ",")},{FmtDuration(e.DurationSec)},{Clean(e.Title, ",")},{Clean(e.Artist, ",")},{Clean(e.CategoryCode, ",")}");
        return Join(lines);
    }

    public static string EngineSimian(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station)
    {
        var lines = new List<string>
        {
            $"; BSI Simian Music Log — {Clean(station)} — {Clean(logDate.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture))}", "TIME,CART,TITLE,ARTIST,LENGTH,CATEGORY",
        };
        foreach (var e in entries)
            lines.Add($"{FmtTime(e.ScheduledTime, "HH:MM")},{Clean(e.CutId, ",")},{Clean(e.Title, ",")},{Clean(e.Artist, ",")},{FmtDuration(e.DurationSec)},{Clean(e.CategoryCode, ",")}");
        return Join(lines);
    }

    private static readonly Regex CssWidthRe = new(@"^\d+(px|%|em)?$", RegexOptions.Compiled);

    public static string SafeCssWidth(JsonNode? value)
    {
        var s = value is JsonValue v ? (v.TryGetValue<string>(out var str) ? str : v.TryGetValue<int>(out var n) ? n.ToString() : "") : "";
        s = s.Trim();
        return CssWidthRe.IsMatch(s) ? s : "";
    }

    /// <summary>Normalise a stored field list (dicts or bare field names); unknown fields are dropped.</summary>
    public static List<FieldSpec> NormalizeFieldList(JsonNode? fields, bool keepWidth = false, bool print = false)
    {
        var outList = new List<FieldSpec>();
        if (fields is not JsonArray arr) return outList;
        foreach (var item in arr)
        {
            string? key = null; string? label = null; string width = "";
            if (item is JsonValue jv && jv.TryGetValue<string>(out var s)) key = s;
            else if (item is JsonObject o)
            {
                key = o["field"]?.GetValue<string>();
                label = o["label"] is JsonValue lv && lv.TryGetValue<string>(out var ls) ? ls : null;
                if (keepWidth) width = SafeCssWidth(o["width"]);
            }
            if (key is null || !(print ? PrintFields : CustomFields).ContainsKey(key)) continue;
            outList.Add(new FieldSpec(key, string.IsNullOrWhiteSpace(label) ? key : label!, width));
        }
        return outList;
    }

    /// <summary>Python html.escape(quote=True): only the five special characters, non-ASCII left alone.</summary>
    public static string Esc(string? v) => (v ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#x27;");

    public static string EnginePrintHtml(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station,
        string header = "", JsonNode? columns = null, bool pageNumbers = true, int entriesPerPage = 0, bool fullLog = false)
    {
        // fullLog: the entries are every line of the log (PrintEntries), so non-song lines get their own look, the hours get a separator and the subtitle counts each kind;
        // without it (and with songs only) the page is the plain track list the web app prints
        var dateStr = logDate.ToString("dddd, MMMM dd, yyyy", CultureInfo.InvariantCulture);
        var cols = columns is not null ? NormalizeFieldList(columns, keepWidth: true, print: true) : new List<FieldSpec>();
        if (cols.Count == 0) cols = DefaultPrintColumns.ToList();
        var titleText = Esc(string.IsNullOrEmpty(header) ? $"{station} — Music Log" : header);
        dateStr = Esc(dateStr);
        var pageBreakCss = "";
        List<IReadOnlyList<ExportEntry>> pages;
        if (fullLog && entries.Any(x => x.Hour is not null))
        {
            // one hour per page (same as the printer layout); a long hour is still cut every entriesPerPage lines
            pageBreakCss = "\n  .page-break { page-break-after: always; break-after: page; }";
            pages = new List<IReadOnlyList<ExportEntry>>();
            var cur = new List<ExportEntry>();
            foreach (var e in entries)
            {
                if (cur.Count > 0 && ((e.Hour is not null && cur[^1].Hour is not null && e.Hour != cur[^1].Hour) || (entriesPerPage > 0 && cur.Count >= entriesPerPage)))
                { pages.Add(cur); cur = new List<ExportEntry>(); }
                cur.Add(e);
            }
            if (cur.Count > 0) pages.Add(cur);
            entriesPerPage = 1;   // only says "pages are cut": every page but the last ends with a page break
        }
        else if (entriesPerPage > 0)
        {
            pageBreakCss = "\n  .page-break { page-break-after: always; break-after: page; }";
            pages = entries.Chunk(entriesPerPage).Select(ch => (IReadOnlyList<ExportEntry>)ch.ToList()).ToList();
        }
        else pages = new List<IReadOnlyList<ExportEntry>> { entries };
        var pageNumCss = pageNumbers
            ? "\n  .page-num { font-size: 9pt; color: #666; text-align: right; margin-bottom: 4px; }\n  @media print { .page-num { margin-bottom: 2px; } }"
            : "";
        var th = string.Concat(cols.Select(c => (c.Width.Length > 0 ? $"<th style=\"width:{Esc(c.Width)}\">" : "<th>") + Esc(c.Label) + "</th>"));
        var body = new StringBuilder();
        int? carryHour = null;
        for (int p = 0; p < pages.Count; p++)
        {
            var pageLabel = pageNumbers ? $"<div class=\"page-num\">Page {p + 1} of {pages.Count}</div>" : "";
            var rows = new StringBuilder();
            int i = 0;
            int? lastHour = null;
            foreach (var e in pages[p])
            {
                if (fullLog && e.Hour is { } hr && hr != lastHour)
                {
                    rows.Append($"<tr class=\"hour\"><td colspan=\"{cols.Count}\">{hr:00}:00{(hr == carryHour ? " (continued)" : "")}</td></tr>\n");   // same rule as the printer layout: an hour that runs on to the next page is named again there
                    lastHour = hr;
                }
                var rowClass = e.IsSong ? (i % 2 == 1 ? " class=\"even\"" : "") : $" class=\"kind kind-{Esc(e.Kind)}\"";
                rows.Append("<tr").Append(rowClass).Append('>');
                foreach (var c in cols) rows.Append("<td>").Append(Esc(e.Field(c.Field))).Append("</td>");
                rows.Append("</tr>\n");
                if (e.IsSong) i++;   // stripes count songs only
            }
            carryHour = lastHour ?? carryHour;
            var breakClass = p < pages.Count - 1 && entriesPerPage > 0 ? " class=\"page-break\"" : "";
            body.Append($"\n{pageLabel}\n<table{breakClass}>\n<thead><tr>{th}</tr></thead>\n<tbody>{rows}</tbody>\n</table>");
        }
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n");
        sb.Append($"<title>{titleText} — {dateStr}</title>\n<style>\n");
        sb.Append("  body { font-family: Arial, sans-serif; font-size: 11pt; margin: 18mm; color: #000; }\n");
        sb.Append("  h1 { font-size: 13pt; margin: 0 0 1px; }\n");
        sb.Append("  .subtitle { font-size: 10pt; color: #555; margin-bottom: 12px; }\n");
        sb.Append("  table { width: 100%; border-collapse: collapse; margin-bottom: 10px; }\n");
        sb.Append("  th { background: #222; color: #fff; text-align: left; padding: 5px 8px; font-size: 10pt; white-space: nowrap; }\n");
        sb.Append("  td { padding: 4px 8px; border-bottom: 1px solid #ddd; font-size: 10pt; vertical-align: top; }\n");
        sb.Append("  tr.even td { background: #f7f7f7; }\n");
        if (fullLog)
            sb.Append("  tr.kind td { background: #ececec; color: #555; font-style: italic; }\n  tr.kind-empty td { color: #999; }\n  tr.hour td { background: #fff; color: #222; font-weight: bold; font-size: 9pt; border-bottom: 2px solid #222; padding-top: 8px; }\n");
        sb.Append("  .footer { font-size: 9pt; color: #777; margin-top: 6px; }").Append(pageNumCss).Append(pageBreakCss).Append('\n');
        sb.Append("  @media print {\n    body { margin: 10mm; }\n    @page { margin: 10mm; }\n  }\n</style>\n</head>\n<body>\n");
        sb.Append($"<h1>{titleText}</h1>\n");
        sb.Append($"<div class=\"subtitle\">{dateStr} &nbsp;·&nbsp; {(fullLog || entries.Any(x => !x.IsSong) ? SubtitleCounts(entries) : entries.Count + " tracks")}</div>\n");
        sb.Append(body).Append('\n');
        sb.Append("<div class=\"footer\">Generated by Music Director</div>\n</body>\n</html>");
        return sb.ToString();
    }

    /// <summary>"312 songs · 24 spot breaks · 24 news" as HTML: each kind that is in the log, songs first.</summary>
    public static string SubtitleCounts(IReadOnlyList<ExportEntry> entries) => CountsText(entries).Replace(" · ", " &nbsp;·&nbsp; ");

    public static string CountsText(IReadOnlyList<ExportEntry> entries)
    {
        var parts = ExportKind.All.Select(k => (Kind: k, N: entries.Count(e => e.Kind == k))).Where(x => x.N > 0 || x.Kind == ExportKind.Song)
            .Select(x => $"{x.N} {ExportKind.Plural(x.Kind, x.N)}");
        return string.Join(" · ", parts);
    }

    public static char SafeDelimiter(string? delimiter)
    {
        if (delimiter is "\\t" or "tab" or "TAB") return '\t';
        if (delimiter is { Length: 1 } && delimiter[0] is not ('"' or '\r' or '\n' or '\'') && (delimiter[0] == '\t' || !ControlRe.IsMatch(delimiter)))
            return delimiter[0];
        return ',';
    }

    public static string EngineCustom(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station,
        JsonNode? fields, string? delimiter = ",", bool includeHeader = true)
    {
        var specs = NormalizeFieldList(fields);
        if (specs.Count == 0) specs = DefaultCustomFields.ToList();
        var d = SafeDelimiter(delimiter);
        var sb = new StringBuilder();
        if (includeHeader) sb.Append(Csv.Row(specs.Select(f => CsvSafe(Clean(f.Label))), d)).Append("\r\n");
        foreach (var e in entries)
            sb.Append(Csv.Row(specs.Select(f => CsvSafe(Clean(e.Field(f.Field)))), d)).Append("\r\n");
        return sb.ToString();
    }

    // ── Dispatch ──────────────────────────────────────────────────────────────

    public sealed record ExportResult(string Content, string MediaType, string FileName);

    /// <summary>Run the engine for fmt. customFields is a list of {field,label} or an object
    /// {fields, delimiter, include_header}. The file name only ever contains [A-Za-z0-9_-.].</summary>
    public static ExportResult Generate(IReadOnlyList<ExportEntry> entries, DateOnly logDate, string station, string fmt,
        JsonNode? customFields = null, string? delimiter = null, bool? includeHeader = null,
        string printHeader = "", JsonNode? printColumns = null, bool printPageNumbers = true, int printEntriesPerPage = 0,
        string audioId = "cart", string musicFolder = "", bool fullLog = false, string filePattern = "")
    {
        if (!FormatTypes.TryGetValue(fmt, out var info)) throw new ArgumentException($"Unknown export format: {fmt}");
        string content;
        switch (fmt)
        {
            case "csv": content = EngineCsv(entries, logDate, station); break;
            case "m3u": content = EngineM3u(entries, logDate, station); break;
            case "playit": content = EnginePlayIt(entries, logDate, station); break;
            case "faai": content = EngineFaai(entries, audioId == "path", musicFolder); break;
            case "scott": content = EngineScott(entries, logDate, station); break;
            case "wideorbit_log": content = EngineWideOrbitLog(entries, logDate, station); break;
            case "nexgen": content = EngineNexGen(entries, logDate, station); break;
            case "wideorbit": content = EngineWideOrbit(entries, logDate, station); break;
            case "natural_log": content = EngineNaturalLog(entries, logDate, station); break;
            case "enco": content = EngineEnco(entries, logDate, station); break;
            case "simian": content = EngineSimian(entries, logDate, station); break;
            case "print_html": content = EnginePrintHtml(entries, logDate, station, printHeader, printColumns, printPageNumbers, printEntriesPerPage, fullLog: fullLog); break;
            case "custom":
            {
                JsonNode? fields = customFields;
                if (customFields is JsonObject o)
                {
                    fields = o["fields"];
                    delimiter ??= o["delimiter"]?.GetValue<string>();
                    includeHeader ??= o["include_header"] is JsonValue ih && ih.TryGetValue<bool>(out var b) ? b : null;
                }
                content = EngineCustom(entries, logDate, station, fields, delimiter ?? ",", includeHeader ?? true);
                break;
            }
            default: throw new ArgumentException($"Unknown export format: {fmt}");
        }
        string fileName;
        if (fmt is "playit" or "faai") fileName = logDate.ToString("yyMMdd", CultureInfo.InvariantCulture) + ".pipl";
        else
        {
            if (FilePatternProblem(filePattern) is { } bad) throw new ExportException("The export file name \"" + filePattern.Trim() + "\" cannot be used: " + bad);
            fileName = ExpandFilePattern(filePattern.Trim().Length > 0 ? filePattern.Trim() : DefaultFilePattern(fmt), logDate, station);
        }
        return new ExportResult(content, info.MediaType, fileName);
    }
}
