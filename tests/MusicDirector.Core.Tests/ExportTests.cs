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
        Assert.Equal(expected["content"]!.GetValue<string>(), r.Content);
        Assert.Equal(expected["filename"]!.GetValue<string>(), r.FileName);
        Assert.Equal(expected["media_type"]!.GetValue<string>(), r.MediaType);
    }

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
