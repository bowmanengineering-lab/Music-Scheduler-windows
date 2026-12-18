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
    [InlineData("csv")] [InlineData("m3u")] [InlineData("playit")] [InlineData("faai")] [InlineData("scott")]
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
