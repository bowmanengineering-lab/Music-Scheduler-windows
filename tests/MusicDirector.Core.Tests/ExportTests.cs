using System.Text.Json;
using System.Text.Json.Nodes;
using MusicDirector.Core.Export;

namespace MusicDirector.Core.Tests;

/// <summary>Golden tests: the C# engines must produce byte-for-byte what the web app's Python
/// engines produce (fixtures generated from backend/app/services/export_engines.py).</summary>
public class ExportTests
{
    private static readonly JsonObject Fixture = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "exports.json")))!;

    private static List<ExportEntry> Entries() => Fixture["entries"]!.AsArray().Select(e => new ExportEntry
    {
        ScheduledTime = e!["scheduled_time"]!.GetValue<string>(),
        CutId = e["cut_id"]!.GetValue<string>(),
        Title = e["title"]!.GetValue<string>(),
        Artist = e["artist"]!.GetValue<string>(),
        DurationSec = e["duration_sec"]!.GetValue<int>(),
        CategoryCode = e["category_code"]!.GetValue<string>(),
        CategoryName = e["category_name"]!.GetValue<string>(),
        Bpm = e["bpm"] is null ? null : e["bpm"]!.GetValue<int>(),
        Key = e["key"]!.GetValue<string>(),
        FilePath = e["file_path"]!.GetValue<string>(),
        Position = e["position"]!.GetValue<int>(),
    }).ToList();

    private static readonly DateOnly D = new(2026, 12, 18);
    private const string Station = "Fox 101.5, Inc";

    [Theory]
    [InlineData("csv")] [InlineData("m3u")] [InlineData("playit")] [InlineData("scott")]
    [InlineData("nexgen")] [InlineData("wideorbit")] [InlineData("enco")] [InlineData("simian")]
    public void Engine_matches_python(string fmt)
    {
        var expected = Fixture["formats"]![fmt]!.AsObject();
        var r = ExportEngines.Generate(Entries(), D, Station, fmt);
        // the Scott/SS32 log follows Scott's own import spec here (no header, YYMMDD.ASC), not the web app's: see Scott_log_follows_the_SS32_import_spec
        if (fmt != "scott") Assert.Equal(expected["content"]!.GetValue<string>(), r.Content);
        Assert.Equal(fmt == "scott" ? "261218.ASC" : expected["filename"]!.GetValue<string>(), r.FileName);
        Assert.Equal(expected["media_type"]!.GetValue<string>(), r.MediaType);
    }

    [Theory]
    [InlineData("DDMMYY.LOG", "181226.LOG")]
    [InlineData("YYYYMMDD.txt", "20261218.txt")]
    [InlineData("STATION-DD.MM.YY.log", "Fox_101_5__Inc-18.12.26.log")]
    [InlineData("SUMMARY-DD.LOG", "SU12ARY-18.LOG")]
    public void File_name_pattern_expands_its_tokens(string pattern, string expected)
        => Assert.Equal(expected, ExportEngines.Generate(Entries(), D, Station, "scott", filePattern: pattern).FileName);

    [Fact]
    public void Blank_pattern_uses_the_format_default_and_playit_ignores_it()
    {
        Assert.Equal("261218.ASC", ExportEngines.Generate(Entries(), D, Station, "scott", filePattern: "  ").FileName);
        Assert.Equal("Fox_101_5__Inc_20261218.csv", ExportEngines.Generate(Entries(), D, Station, "csv").FileName);
        Assert.Equal("261218.pipl", ExportEngines.Generate(Entries(), D, Station, "playit", filePattern: "DDMMYY.LOG").FileName);
        Assert.False(ExportEngines.SupportsFilePattern("faai"));
    }

    [Theory]
    [InlineData("..\\x.log")] [InlineData("a/b.log")] [InlineData("a b.log")] [InlineData("CON.log")] [InlineData(".log")] [InlineData("x..log")] [InlineData("x.")] [InlineData("CON.x.log")] [InlineData("NUL.DD.log")] [InlineData("day")] [InlineData("ddmmyy.log")]
    public void Unsafe_patterns_are_refused(string pattern)
    {
        Assert.NotNull(ExportEngines.FilePatternProblem(pattern));
        Assert.Throws<ExportException>(() => ExportEngines.Generate(Entries(), D, Station, "scott", filePattern: pattern));
    }

    [Fact]
    public void A_long_station_name_still_gets_its_default_file_name()
    {
        var longName = new string('A', 90) + " Radio";
        var csv = ExportEngines.Generate(Entries(), D, longName, "csv").FileName;
        Assert.StartsWith(new string('A', 80), csv);
        Assert.EndsWith("_20261218.csv", csv);
        Assert.StartsWith(new string('A', 80), ExportEngines.Generate(Entries(), D, longName, "scott", filePattern: "STATION_DDMMYY.LOG").FileName);
    }

    [Fact]
    public void A_station_token_that_expands_to_a_device_name_is_refused()
        => Assert.Throws<ExportException>(() => ExportEngines.Generate(Entries(), D, "AUX", "scott", filePattern: "STATION.DD"));

    [Fact]
    public void WideOrbit_log_follows_the_stations_own_layout()
    {
        var entries = new List<ExportEntry>
        {
            new() { ScheduledTime = "14:03:47", CutId = "DA0507", Title = "Rock, \"On\"", Artist = "Essex, David", DurationSec = 185, CategoryCode = "CLR", AutomationCategory = "302", IntroSec = 8, Year = 1973 },
            new() { ScheduledTime = "14:07:02", CutId = "DA0912", Title = "Next", Artist = "", DurationSec = 59, CategoryCode = "CLR", SyncMark = "*" },
            new() { ScheduledTime = "14:08:01", CutId = "DA0001", Title = "Hard", Artist = "X", DurationSec = 200, CategoryCode = "101", SyncMark = "#", IntroSec = 120 },
        };
        var r = ExportEngines.Generate(entries, D, Station, "wideorbit_log");
        Assert.Equal("261218.LOG", r.FileName);
        // 17 fields on every line, as the station's own SS32 log (160701.log)
        Assert.Equal("14:03:47,,302,DA0507,\"Rock, 'On'\",\"Essex, David\",03:05,08,,1973,,,,,,,\r\n"
                   + "14:07:02,*,CLR,DA0912,\"Next\",\"\",00:59,00,,,,,,,,,\r\n"
                   + "14:08:01,#,101,DA0001,\"Hard\",\"X\",03:20,99,,,,,,,,,\r\n", r.Content);    }

    [Fact]
    public void Scott_log_gives_songs_stamped_with_the_top_of_the_hour_a_running_time()
    {
        ExportEntry E(int hour, string time, int secs) => new() { ScheduledTime = time, Hour = hour, CutId = "DA0001", Title = "T", Artist = "A", DurationSec = secs, CategoryCode = "CLR" };
        var lines = ExportEngines.Generate(new[] { E(6, "06:00:00", 185), E(6, "06:00:00", 240), E(6, "06:00:00", 59), E(7, "07:00:00", 100), E(7, "07:00:00", 100), E(8, "08:12:30", 100) }, D, Station, "scott")
            .Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => l[..8]).ToArray();
        Assert.Equal(new[] { "06:00:00", "06:03:05", "06:07:05", "07:00:00", "07:01:40", "08:12:30" }, lines);
    }

    [Fact]
    public void Running_times_still_apply_in_an_hour_that_has_a_time_sync_and_the_minutes_stop_at_99()
    {
        ExportEntry E(int hour, string time, int secs, bool marker = false) => new() { ScheduledTime = time, Hour = hour, CutId = "DA0001", Title = "T", Artist = "A", DurationSec = secs, CategoryCode = "CLR", TimeMarker = marker };
        var lines = ExportEngines.Generate(new[] { E(6, "06:00:00", 100), E(6, "06:30:00", 0, marker: true), E(6, "06:00:00", 100), E(6, "06:00:00", 100), E(23, "23:00:00", 3000), E(23, "23:00:00", 3000), E(23, "23:00:00", 3000) }, D, Station, "scott")
            .Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(',')[0]).ToArray();
        // the time sync is a line at its own time; the songs run on from the top of the hour and the minutes may pass 59 (as 00:71:56 in the station's logs), never into the next hour, and stay two digits
        Assert.Equal(new[] { "06:00:00", "06:30:00", "06:01:40", "06:03:20", "23:00:00", "23:50:00", "23:99:00" }, lines);
    }

    [Fact]
    public void Spot_breaks_are_STOPSET_lines_COM_DALIVE_in_SS32_at_their_own_time_and_in_the_sequence_in_WideOrbit()
    {
        ExportEntry Song(string time, int secs) => new() { ScheduledTime = time, Hour = 0, CutId = "DA0001", Title = "T", Artist = "A", DurationSec = secs, CategoryCode = "CLR" };
        var entries = new List<ExportEntry>
        {
            Song("00:00:00", 200), Song("00:00:00", 100),
            new() { ScheduledTime = "00:20:00", Hour = 0, SpotBreak = true, StartSeconds = 1200, DurationSec = 630, SyncMark = "", Title = "20:00 STOPSET 10:30" },
            new() { ScheduledTime = "00:40:00", Hour = 0, SpotBreak = true, StartSeconds = 2400, DurationSec = 120, Ending = "Q", Title = "Load the morning break" },   // the title is the user's own and does not have to line up with the time
            Song("00:00:00", 100),
        };
        var ss32 = ExportEngines.Generate(entries, D, Station, "scott").Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("00:20:00,.,COM,DALIVE,\"20:00 STOPSET 10:30\",,10:30,,L,", ss32[2]);     // the station's own line: . reset, end L by default
        Assert.Equal("00:40:00,.,COM,DALIVE,\"Load the morning break\",,02:00,,Q,", ss32[3]);     // an Ending typed in the element setup wins
        Assert.Equal(new[] { "00:00:00", "00:03:20", "00:20:00", "00:40:00", "00:05:00" }, ss32.Select(l => l.Split(',')[0]).ToArray());   // a spot break takes no room in the songs' running times
        var wide = ExportEngines.Generate(entries, D, Station, "wideorbit_log").Content.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("00:05:00,,,..,\"20:00 STOPSET 10:30\",\"\",10:30,00,,,,,,,,,", wide[2]);       // in the sequence, as in the station's WideOrbit log
        Assert.Equal("00:15:30,,,..,\"Load the morning break\",\"\",02:00,00,Q,,,,,,,,", wide[3]);
        // nothing is made up: a spot break with no title is written with an empty one
        var blank = ExportEngines.Generate(new[] { new ExportEntry { ScheduledTime = "00:20:00", Hour = 0, SpotBreak = true, DurationSec = 60 } }, D, Station, "scott").Content;
        Assert.Equal("00:20:00,.,COM,DALIVE,\"\",,01:00,,L,\r\n", blank);
    }

    [Fact]
    public void A_FAAI_breaknote_goes_out_as_GPT_name_once_and_a_nameless_slot_is_left_alone()
    {
        var entries = new[]
        {
            new ExportEntry { ScheduledTime = "06:01:00", Hour = 6, Title = "Weather", Breaknote = true, DurationSec = 20 },               // as the FAAI backend hands it over
            new ExportEntry { ScheduledTime = "06:02:00", Hour = 6, Title = "[GPT]Back-front", Breaknote = true, DurationSec = 20 },        // already carries it
            new ExportEntry { ScheduledTime = "06:03:00", Hour = 6, Title = "Breaknote", Breaknote = true, NamelessBreaknote = true },       // no event chosen yet
            new ExportEntry { ScheduledTime = "06:20:00", Hour = 6, Title = "20:00 STOPSET 10:30", SpotBreak = true, DurationSec = 630 },    // a spot break title is the user's own: never prefixed
        };
        foreach (var fmt in new[] { "scott", "wideorbit_log" })
        {
            var lines = ExportEngines.Generate(entries, D, Station, fmt).Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Contains("\"[GPT]Weather\"", lines[0]); Assert.Contains("\"[GPT]Back-front\"", lines[1]); Assert.DoesNotContain("[GPT][GPT]", lines[1]); Assert.Contains("\"Breaknote\"", lines[2]); Assert.DoesNotContain("[GPT]", lines[2]); Assert.Contains("\"20:00 STOPSET 10:30\"", lines[3]); Assert.DoesNotContain("[GPT]", lines[3]);
        }
    }

    [Fact]
    public void SS32_and_WideOrbit_lines_survive_odd_titles_long_titles_and_a_missing_time()
    {
        var entries = new[]
        {
            new ExportEntry { ScheduledTime = "", CutId = "DA0001", Title = "Hello, \"World\" " + new string('x', 60), Artist = "Me, Myself", DurationSec = 61, CategoryCode = "CLR" },
        };
        var ss32 = ExportEngines.Generate(entries, D, Station, "scott").Content.TrimEnd().Split("\r\n");
        var wide = ExportEngines.Generate(entries, D, Station, "wideorbit_log").Content.TrimEnd().Split("\r\n");
        Assert.Single(ss32); Assert.Single(wide);
        Assert.StartsWith("00:00:00,,CLR,DA0001,\"Hello, 'World' " + new string('x', 30) + "\",\"Me, Myself\",01:01,", ss32[0]);   // the title is cut at 45 characters and its quotes become apostrophes
        Assert.StartsWith("00:00:00,,CLR,DA0001,\"Hello, 'World' " + new string('x', 60) + "\",\"Me, Myself\",01:01,", wide[0]);
    }

    [Fact]
    public void SS32_log_is_delimited_not_fixed_width_with_sync_lines_and_the_three_marks()
    {
        var entries = new List<ExportEntry>
        {
            new() { ScheduledTime = "14:03:47", CutId = "DA0507", Title = "Rock On", Artist = "David Essex", DurationSec = 185, CategoryCode = "CLR", AutomationCategory = "302", IntroSec = 8, Ending = "F", Hour = 14 },
            new() { ScheduledTime = "14:20:00", Hour = 14, TimeMarker = true, HardMarker = false },
            new() { ScheduledTime = "14:06:52", CutId = "DA0912", Title = "Next", Artist = "", DurationSec = 59, CategoryCode = "CLR", SyncMark = "." , Hour = 14 },
            new() { ScheduledTime = "14:48:30", Hour = 14, TimeMarker = true, HardMarker = true },
            new() { ScheduledTime = "14:08:00", Title = "[GPT]Weather", DurationSec = 20, Breaknote = true, SyncMark = "#", Hour = 14 },
        };
        var r = ExportEngines.Generate(entries, D, Station, "scott");
        Assert.Equal("261218.ASC", r.FileName);
        Assert.Equal("14:03:47,,302,DA0507,\"Rock On\",\"David Essex\",03:05,08,F,,,\r\n"
                   + "14:20:00,*,,,\"SOFT SYNC\",\"SOFT SYNC !\",,,M,\r\n"
                   + "14:06:52,.,CLR,DA0912,\"Next\",\"\",00:59,,,,,\r\n"
                   + "14:48:30,#,,,\"HARD SYNC\",\"HARD SYNC !\",,,M,\r\n"
                   + "14:08:00,#,,..,\"[GPT]Weather\",\"\",00:20\r\n", r.Content);
    }

    [Fact]
    public void Empty_or_simple_patterns_are_fine() { Assert.Null(ExportEngines.FilePatternProblem("")); Assert.Null(ExportEngines.FilePatternProblem("DDMMYY.LOG")); }

    [Fact]
    public void Faai_log_has_the_layout_FAAI_reads_with_breaknote_lines_and_hours_that_run_past_59()
    {
        var entries = new List<ExportEntry>
        {
            new() { ScheduledTime = "00:00:00", CutId = "1175", Title = "Song", Hour = 0, Position = 1 },
            new() { ScheduledTime = "00:03:12", Title = "Break_07SM", DurationSec = 27, Hour = 0, Position = 2, Breaknote = true },
            new() { ScheduledTime = "00:03:39", CutId = "PRO-CaP", Title = "Promo", Hour = 0, Position = 3 },   // other audio is a cart line just like music
            new() { ScheduledTime = "01:00:53", CutId = "0326", Title = "Late", Hour = 0, Position = 4 },       // runs past :59 of its own hour
            new() { ScheduledTime = "01:00:00", CutId = "Q58", Hour = 1, Position = 5 },
            new() { ScheduledTime = "01:05:00", Title = "Break \"x\"|y", DurationSec = 0, Hour = 1, Position = 6, Breaknote = true },
            new() { ScheduledTime = "01:06:00", CutId = "", Title = "no cart", Hour = 1, Position = 7 },
        };
        var r = ExportEngines.Generate(entries, D, Station, "faai");
        Assert.Equal("261218.pipl", r.FileName);
        var expected = string.Join("\r\n", new[]
        {
            "﻿-- PlayIt Playout Log Format 2.0 --", "-- Delimiter=| --", "-- Hour --",
            "00:00:00|1175||",
            "00:03:12||Futuri AudioAI Breaknote: BreaknoteName=\"Break_07SM\"; PlaceholderDuration=27s|",
            "00:03:39|PRO-CaP||",
            "00:60:53|0326||",
            "-- Hour --",
            "01:00:00|Q58||",
            "01:05:00||Futuri AudioAI Breaknote: BreaknoteName=\"Break 'x' y\"; PlaceholderDuration=27s|",
        }) + "\r\n";
        Assert.Equal(expected, r.Content);
        Assert.Equal(0xEF, ExportEngines.EncodingFor("faai").GetBytes(r.Content)[0]);
    }

    [Fact]
    public void Faai_log_can_name_audio_by_file_path_and_writes_a_timesync_as_a_soft_fixed_time_marker()
    {
        var entries = new List<ExportEntry>
        {
            new() { ScheduledTime = "05:00:00", CutId = "1175", FilePath = @"N:\Audio\Gold\Song One.wav", Hour = 5, Position = 1 },
            new() { ScheduledTime = "05:00:00", CutId = "LG2", FilePath = "Liners\\LG2.wav", Hour = 5, Position = 2 },      // relative: under the music folder
            new() { ScheduledTime = "05:00:00", CutId = "NOPATH", FilePath = "", Hour = 5, Position = 3 },                   // no path: nothing to play
            new() { ScheduledTime = "05:57:30", TimeMarker = true, TargetSeconds = 57 * 60 + 30, Hour = 5, Position = 4 },
            new() { ScheduledTime = "05:00:00", TimeMarker = true, TargetSeconds = 3600, Hour = 5, Position = 5 },
        };
        var byPath = ExportEngines.Generate(entries, D, Station, "faai", audioId: "path", musicFolder: @"N:\Audio").Content.Split("\r\n");
        Assert.Contains(@"05:00:00|N:\Audio\Gold\Song One.wav||", byPath);
        Assert.Contains(@"05:00:00|N:\Audio\Liners\LG2.wav||", byPath);
        Assert.DoesNotContain(byPath, l => l.Contains("NOPATH"));
        Assert.Contains("05:57:30||Fixed Time Marker: Type=Soft; TargetTime=57m30s|", byPath);
        Assert.Contains("05:00:00||Fixed Time Marker: Type=Soft; TargetTime=60m0s|", byPath);
        var byCart = ExportEngines.Generate(entries, D, Station, "faai").Content.Split("\r\n");
        Assert.Contains("05:00:00|1175||", byCart);
        Assert.Contains("05:00:00|LG2||", byCart);
    }

    [Fact]
    public void Custom_delimited_matches_python()
    {
        var expected = Fixture["formats"]!["custom"]!.AsObject();
        var cfg = new JsonObject
        {
            ["fields"] = new JsonArray(new JsonObject { ["field"] = "title", ["label"] = "Song" }, new JsonObject { ["field"] = "duration_mmss" }, "bogus", "artist"),
            ["delimiter"] = "|", ["include_header"] = true,
        };
        var r = ExportEngines.Generate(Entries(), D, Station, "custom", cfg);
        Assert.Equal(expected["content"]!.GetValue<string>(), r.Content);
        Assert.Equal(expected["filename"]!.GetValue<string>(), r.FileName);
    }

    [Fact]
    public void Print_html_matches_python()
    {
        var expected = Fixture["formats"]!["print_html"]!.AsObject();
        var cols = new JsonArray(new JsonObject { ["field"] = "scheduled_time", ["label"] = "Time", ["width"] = "70px" },
            new JsonObject { ["field"] = "title", ["label"] = "Title", ["width"] = "javascript:x" });
        var html = ExportEngines.EnginePrintHtml(Entries(), D, Station, "KFOX Log", cols, true, 2);
        Assert.Equal(expected["content"]!.GetValue<string>(), html);
    }

    [Fact]
    public void Natural_log_refuses_long_cart_ids_and_matches_otherwise()
    {
        var expected = Fixture["formats"]!["natural_log"]!.AsObject();
        var ex = Assert.Throws<ExportException>(() => ExportEngines.Generate(Entries(), D, Station, "natural_log"));
        Assert.Equal(expected["error"]!.GetValue<string>(), ex.Message);
        var shortEntries = Entries();
        foreach (var e in shortEntries) e.CutId = e.CutId.Length > 7 ? e.CutId[..7] : e.CutId;
        var r = ExportEngines.Generate(shortEntries, D, Station, "natural_log");
        var exp2 = Fixture["natural_log_short"]!.AsObject();
        Assert.Equal(exp2["content"]!.GetValue<string>(), r.Content);
        Assert.Equal(exp2["filename"]!.GetValue<string>(), r.FileName);
        Assert.Equal("cp1252", ExportEngines.EncodingFor("natural_log").WebName.Replace("windows-", "cp"));
    }

    [Fact]
    public void Helpers_match_python()
    {
        foreach (var kv in Fixture["csv_safe"]!.AsObject()) Assert.Equal(kv.Value!.GetValue<string>(), ExportEngines.CsvSafe(kv.Key));
        foreach (var kv in Fixture["safe_filename"]!.AsObject()) Assert.Equal(kv.Value!.GetValue<string>(), ExportEngines.SafeFilenamePart(kv.Key));
        Assert.Equal("0604", ExportEngines.FmtTime("06:04", "HHMM"));
        Assert.Equal("1:41", ExportEngines.FmtDuration(101, "MM:SS"));
        Assert.Equal("9959", ExportEngines.FmtDuration(6001, "MMSS"));
    }

    [Fact]
    public void Export_path_checks()
    {
        var db = Path.Combine(Path.GetTempPath(), "md-x", "musicdirector.db");
        Assert.Null(ExportPaths.ExportPathProblem("", db));
        Assert.NotNull(ExportPaths.ExportPathProblem(db, db));
        Assert.NotNull(ExportPaths.ExportPathProblem(Path.Combine(Path.GetTempPath(), "logs", ".secret_key"), db));
        Assert.NotNull(ExportPaths.ExportPathProblem(Path.Combine(Path.GetTempPath(), "x", ".git", "y"), db));
        Assert.NotNull(ExportPaths.ExportPathProblem(@"C:\Windows\Temp\logs", db));
        Assert.NotNull(ExportPaths.ExportPathProblem(Path.Combine(ExportPaths.AppRoot, "out"), db));
        Assert.Null(ExportPaths.ExportPathProblem(Path.Combine(Path.GetTempPath(), "md-logs") + "\\", db));
        var target = ExportPaths.ResolveExportTarget(Path.Combine(Path.GetTempPath(), "md-logs") + "\\", "a.csv", db);
        Assert.EndsWith("a.csv", target);
        Assert.Throws<ExportException>(() => ExportPaths.ResolveExportTarget(Path.Combine(Path.GetTempPath(), "md-logs") + "\\", "..\\x.csv", db));
    }

    [Fact]
    public void Atomic_write_replaces_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "md-atomic-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "log.txt");
        ExportPaths.AtomicWriteText(file, "one", new System.Text.UTF8Encoding(false));
        ExportPaths.AtomicWriteText(file, "two", new System.Text.UTF8Encoding(false));
        Assert.Equal("two", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(dir));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Station_folder_names()
    {
        Assert.Equal("KFOX", ExportPaths.FolderNameForStation("kfox"));
        Assert.Equal("CON_", ExportPaths.FolderNameForStation("con"));
        Assert.Equal("A_B", ExportPaths.FolderNameForStation("a/b"));
    }
}
