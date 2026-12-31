using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The fixes from the adversarial review of the Natural Music importer and the station license gate.</summary>
public class NatMusRound2Tests
{
    private static void SetLimit(TestEnv env, string groupId, int? limit)
    {
        using var c = env.Db.Open();
        Db.Execute(c, "UPDATE broadcast_groups SET licensed_stations = @n WHERE id = @g", new { n = limit, g = groupId });
    }

    private static string MakeZip(string dir, params (string Name, byte[] Data)[] entries)
    {
        var path = Path.Combine(dir, "r2-" + Guid.NewGuid().ToString("N")[..6] + ".zip");
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var (name, data) in entries) { using var s = zip.CreateEntry(name).Open(); s.Write(data); }
        return path;
    }

    // ── 1: only real tables are read ──

    [Fact]
    public void A_linked_or_view_table_is_refused_and_a_missing_history_is_only_a_problem()
    {
        using var env = new TestEnv();
        var dir = Path.Combine(env.Dir, "out"); Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "Artists.json"), "{\"columns\":[\"ArtistID\"],\"rows\":[[\"1\"]]}");
        File.WriteAllText(Path.Combine(dir, "Songs.unsupported"), "LINK");
        var problems = new List<string>();
        var ex = Assert.Throws<NatMusException>(() => NatMusFileSource.LoadHelperOutput(dir, new[] { "Artists", "Songs" }, problems));
        Assert.Contains("unsupported linked/view table Songs", ex.Message);
        File.Delete(Path.Combine(dir, "Songs.unsupported"));
        File.WriteAllText(Path.Combine(dir, "History.unsupported"), "VIEW");
        var ok = NatMusFileSource.LoadHelperOutput(dir, new[] { "Artists", "History" }, problems);
        Assert.Single(ok["Artists"]); Assert.False(ok.ContainsKey("History"));
        Assert.Contains(problems, p => p.Contains("unsupported linked/view table History"));
    }

    [Fact]
    public void The_helper_script_only_reads_tables_the_schema_calls_TABLE()
    {
        // the script text is what runs under the 32-bit PowerShell: it must check the schema and skip anything else
        var src = File.ReadAllText(FindSource("NatMusSource.cs"));
        Assert.Contains("OleDbSchemaGuid]::Tables", src);
        Assert.Contains("$ty -ne 'TABLE'", src);
        Assert.Contains(".unsupported", src);
    }

    private static string FindSource(string name)
    {
        var d = AppContext.BaseDirectory;
        while (d is not null && !Directory.Exists(Path.Combine(d, "src"))) d = Path.GetDirectoryName(d);
        return Path.Combine(d!, "src", "MusicDirector.Core", "Import", name);
    }

    // ── 2: license wording and the Admin box ──

    [Fact]
    public void The_message_does_not_promise_that_a_check_in_lifts_the_block()
    {
        Assert.Equal("This station needs a license before it can be scheduled, printed or exported. Enter your activation code in Settings > Licensing, or buy a license at scheduleradio.com. It has been reported to the licensing server (pending) and unlocks at the next license check once it is authorized.", StationService.NotLicensedMessage);
        Assert.DoesNotContain("lift", StationService.NotLicensedMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("0", true, 0)]
    [InlineData(" 3 ", true, 3)]
    [InlineData("abc", false, null)]
    [InlineData("-1", false, null)]
    [InlineData("1.5", false, null)]
    [InlineData("2x", false, null)]
    [InlineData("99999999999", false, null)]
    public void The_licensed_stations_box_is_empty_or_a_whole_number(string text, bool ok, int? expected)
    {
        Assert.Equal(ok, StationService.TryParseLicensedStations(text, out var v));
        Assert.Equal(expected, v);
    }

    // ── 3: write paths are gated too ──

    [Fact]
    public void Editing_a_log_and_the_as_played_record_is_refused_for_an_unlicensed_station()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 20; i++) env.Song(cat, env.Artist("a" + i), "s" + i);
        var clk = env.Clock(new[] { ("music", (Category?)cat, 0), ("music", cat, 600) });
        var log = env.Gen(clk).Log!;
        var entries = env.Entries(log.Id);
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var asp = new AsPlayedService(env.Db, new SettingsService(env.Db));
        var other = env.Song(cat, env.Artist("zz"), "other");
        var extra = asp.AddExtraPlay(env.T, other.Id, TestEnv.Day.ToDateTime(new TimeOnly(5, 0)));
        SetLimit(env, env.T.GroupId, 0);
        void Refused(Action a) => Assert.Equal(StationService.NotLicensedMessage, Assert.Throws<DomainException>(a).Message);
        Refused(() => svc.ReplaceEntry(env.T, log.Id, entries[0].Id, other.Id));
        Refused(() => svc.Reorder(env.T, log.Id, entries.Select(e => e.Id).Reverse().ToList()));
        Refused(() => svc.SetLocked(env.T, log.Id, entries[0].Id, true));
        Refused(() => asp.SetAir(env.T, entries[0].Id, "missed", null));
        Refused(() => asp.AddExtraPlay(env.T, other.Id, TestEnv.Day.ToDateTime(new TimeOnly(6, 0))));
        Refused(() => asp.ClearAir(env.T, entries[0].Id));
        Refused(() => asp.RemoveExtraPlay(env.T, extra.Id));
        SetLimit(env, env.T.GroupId, 1);
        svc.SetLocked(env.T, log.Id, entries[0].Id, true);              // and they work when licensed
        asp.RemoveExtraPlay(env.T, extra.Id);
    }

    [Fact]
    public async Task A_database_error_for_one_station_does_not_stop_the_automatic_run_for_the_others()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS", 0, 60);
        for (int i = 0; i < 20; i++) env.Song(cat, env.Artist("a" + i), "s" + i);
        env.Clock(new[] { ("music", (Category?)cat, 0) });
        var svc = new ScheduleService(env.Db, new SettingsService(env.Db));
        var ghost = new Tenant("no-such-station", "Ghost", "no-group");          // a station the database does not know: its license read must not abort the run
        var outcomes = await new AutoScheduler(svc, () => new List<Tenant> { ghost, env.T }).RunAsync(TestEnv.Day.AddDays(-1), 1);
        Assert.Contains(outcomes, o => o.Station == env.T.StationName && o.Status == "created");
    }

    // ── 4: rank by created_at, then rowid ──

    [Fact]
    public void Licenses_go_by_creation_time_then_rowid()
    {
        using var env = new TestEnv();
        var second = env.OtherStation("Second", "SEC");
        var third = env.OtherStation("Third", "THR");
        using (var c = env.Db.Open())
        {
            // the test station is stamped the newest: it ranks last whatever its rowid
            Db.Execute(c, "UPDATE stations SET created_at = '2030-01-01 00:00:00.000000' WHERE id = @s", new { s = env.T.StationId });
            Db.Execute(c, "UPDATE stations SET created_at = '2020-01-01 00:00:00.000000' WHERE id IN (@a, @b)", new { a = second.StationId, b = third.StationId });
        }
        SetLimit(env, env.T.GroupId, 2);
        Assert.True(StationService.IsStationLicensed(env.Db, second.StationId));   // same stamp: the lower rowid first
        Assert.True(StationService.IsStationLicensed(env.Db, third.StationId));
        Assert.False(StationService.IsStationLicensed(env.Db, env.T.StationId));
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE stations SET created_at = NULL WHERE id = @s", new { s = second.StationId });   // no stamp sorts last, as in the tenancy migration
        Assert.False(StationService.IsStationLicensed(env.Db, second.StationId));
    }

    // ── 6, 9: temp folders and the zip ──

    [Fact]
    public void An_odd_name_on_something_that_is_not_a_database_is_ignored()
    {
        using var env = new TestEnv();
        var zip = MakeZip(env.Dir, ("C:/readme.txt", new byte[] { 1 }), ("/notes.txt", new byte[] { 1 }), ("WRBI.NMD", new byte[50]));
        using var src = NatMusFileSource.Open(zip);
        Assert.Equal("WRBI.NMD", src.DatabaseName);
        Assert.Throws<NatMusException>(() => NatMusFileSource.Open(MakeZip(env.Dir, ("a/../../x.txt", new byte[1]), ("WRBI.NMD", new byte[50]))));   // climbing out stays refused
    }

    [Fact]
    public void With_several_databases_the_one_with_the_song_tables_is_taken_else_the_zip_is_refused()
    {
        using var env = new TestEnv();
        var real = Encoding.ASCII.GetBytes("xxxx SongArtists xxxx").Concat(new byte[200]).ToArray();
        var one = MakeZip(env.Dir, ("OLD.NMD", new byte[300]), ("WRBI.NMD", real));
        using (var src = NatMusFileSource.Open(one)) Assert.Equal("WRBI.NMD", src.DatabaseName);
        var none = MakeZip(env.Dir, ("A.NMD", new byte[300]), ("B.NMD", new byte[300]));
        var ex = Assert.Throws<NatMusException>(() => NatMusFileSource.Open(none));
        Assert.Contains("A.NMD", ex.Message); Assert.Contains("B.NMD", ex.Message);
        var both = MakeZip(env.Dir, ("A.NMD", real), ("B.NMD", real));
        Assert.Contains("more than one", Assert.Throws<NatMusException>(() => NatMusFileSource.Open(both)).Message);
    }

    [Fact]
    public void Old_temp_folders_of_earlier_runs_are_swept_and_fresh_ones_are_left()
    {
        using var env = new TestEnv();
        var old = Path.Combine(Path.GetTempPath(), "mdnatmus-" + Guid.NewGuid().ToString("N"));
        var fresh = Path.Combine(Path.GetTempPath(), "mdnatmus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(old); File.WriteAllText(Path.Combine(old, "x"), "x"); Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));
        Directory.CreateDirectory(fresh);
        try
        {
            using var src = NatMusFileSource.Open(MakeZip(env.Dir, ("WRBI.NMD", new byte[50])));
            Assert.False(Directory.Exists(old));
            Assert.True(Directory.Exists(fresh));
        }
        finally { try { Directory.Delete(fresh, true); } catch { } try { Directory.Delete(old, true); } catch { } }
    }

    // ── 7: the linker ──

    [Fact]
    public void A_short_or_numeric_cut_id_found_only_as_a_word_in_a_file_name_needs_review_and_is_not_linked_unless_asked()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS"); var art = env.Artist("Someone");
        var weak = env.Song(cat, art, "Weak", s => s.CutId = "1234");
        var strong = env.Song(cat, art, "Strong", s => s.CutId = "AB-99-XYZ".Replace("-", ""));
        var folder = Path.Combine(env.Dir, "audio"); Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "Track 1234 live.mp3"), new byte[1]);
        File.WriteAllBytes(Path.Combine(folder, "Take AB99XYZ.mp3"), new byte[1]);
        var linker = new NatMusAudioLinker(env.Db);
        var plan = linker.Preview(env.T, folder);
        Assert.Equal(weak.Id, Assert.Single(plan.NeedsReview).SongId);
        Assert.Equal(strong.Id, Assert.Single(plan.Matches).SongId);
        Assert.Equal(1, linker.Apply(plan));
        Assert.Equal("", env.GetSong(weak.Id).FilePath);
        Assert.Equal(1, linker.Apply(plan, new[] { weak.Id }));       // only when it is asked for
        Assert.EndsWith("Track 1234 live.mp3", env.GetSong(weak.Id).FilePath);
    }

    [Fact]
    public void The_plan_is_applied_to_the_library_it_was_made_for_and_a_path_outside_the_music_folder_is_warned_about()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS"); var s = env.Song(cat, env.Artist("Someone"), "One", x => x.CutId = "CUT00001");
        var folder = Path.Combine(env.Dir, "audio"); Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "CUT00001.wav"), new byte[1]);
        var linker = new NatMusAudioLinker(env.Db);
        var plan = linker.Preview(env.T, folder, default, Path.Combine(env.Dir, "somewhere-else"));
        Assert.Contains(plan.Warnings, w => w.Contains("outside the music folder"));
        Assert.Same(env.T, plan.Tenant);
        Assert.Empty(linker.Preview(env.T, folder, default, folder).Warnings);
        // a plan made for one library does not write into another's, even when another station is current by then
        var other = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions());
        Assert.Equal(1, linker.Apply(plan));
        Assert.Equal(Path.Combine(folder, "CUT00001.wav"), env.GetSong(s.Id).FilePath);
        Assert.Equal(0, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND file_path <> ''", other.GroupId));
    }

    private static long Count(TestEnv env, string sql, string g) { using var c = env.Db.Open(); return Db.ScalarLong(c, sql, new { g }); }

    [Fact]
    public void Junctions_are_not_followed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var env = new TestEnv();
        var cat = env.Cat("MUS"); env.Song(cat, env.Artist("Someone"), "One", x => x.CutId = "CUT00001");
        var real = Path.Combine(env.Dir, "elsewhere"); Directory.CreateDirectory(real);
        File.WriteAllBytes(Path.Combine(real, "CUT00001.wav"), new byte[1]);
        var folder = Path.Combine(env.Dir, "audio"); Directory.CreateDirectory(folder);
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(folder, "link")}\" \"{real}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true };
        using (var p = Process.Start(psi)!) { p.WaitForExit(); if (p.ExitCode != 0) return; }   // cannot make a junction here: nothing to test
        var plan = new NatMusAudioLinker(env.Db).Preview(env.T, folder);
        Assert.Equal(0, plan.FilesScanned);
        Assert.Empty(plan.Matches);
    }

    // ── 10: a bad date cannot decide the history window ──

    [Fact]
    public void An_impossible_history_date_is_ignored_and_does_not_move_the_window()
    {
        using var env = new TestEnv();
        var src = NatMusImporterTests.Synth();
        src.Add("History", ("HistID", "b1"), ("HistDateTime", "1899-12-30T00:00:00"), ("HistSongID", "1"));
        src.Add("History", ("HistID", "b2"), ("HistDateTime", "2999-01-01T00:00:00"), ("HistSongID", "1"));
        var prev = new NatMusImporter(env.Db).Preview(src, new NatMusOptions { HistoryDays = 90 });
        Assert.Equal(4, prev.HistoryRows);                              // the same four as without the bad rows
        Assert.Contains(prev.Warnings, w => w.Contains("2 history rows have an impossible date"));
    }

    // ── 8, 11: no current station, and the shared-library preview ──

    [Fact]
    public void An_own_library_import_needs_no_current_station_and_sharing_says_so_clearly()
    {
        using var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        var shared = Assert.Throws<DomainException>(() => imp.Import(NatMusImporterTests.Synth(), null, new NatMusOptions { OwnLibrary = false }));
        Assert.Contains("station to be selected", shared.Message);
        Assert.Contains(imp.Preview(NatMusImporterTests.Synth(), new NatMusOptions { OwnLibrary = false }, null).Warnings, w => w.Contains("station to be selected"));
        Assert.Equal(10, imp.Import(NatMusImporterTests.Synth(), null, new NatMusOptions()).Counts.Songs);
    }

    [Fact]
    public void The_shared_library_preview_equals_the_import_and_links_to_an_existing_artist_go_both_ways()
    {
        using var env = new TestEnv();
        var existing = env.Artist("SUGARLAND"); var abba = env.Artist("ABBA");
        env.Cat("Hot Current"); env.Song(env.Cat("Gold"), abba, "Old one", s => s.CutId = "M000003");   // M000003 is taken in this library
        var imp = new NatMusImporter(env.Db);
        var prev = imp.Preview(NatMusImporterTests.Synth(), new NatMusOptions { OwnLibrary = false }, env.T);
        var res = imp.Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions { OwnLibrary = false });
        Assert.Equal(prev.Artists, res.Counts.Artists);                 // new artists only: ABBA and SUGARLAND exist
        Assert.Equal(3, res.Counts.Artists);                            // CHER, JENNIFER NETTLES, BON JOVI
        Assert.Equal(prev.Songs, res.Counts.Songs); Assert.Equal(prev.Categories, res.Counts.Categories);
        Assert.Contains(prev.Warnings, w => w.Contains("cut number the shared library already uses"));
        Assert.Contains(res.Counts.Warnings, w => w.Contains("cut number the shared library already uses"));
        using var c = env.Db.Open();
        Assert.Equal(1, Db.ScalarLong(c, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND (cut_id = 'M000003')", new { g = env.T.GroupId }));   // the clash was cleared
        var nettles = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE group_id = @g AND name = 'JENNIFER NETTLES'", new { g = env.T.GroupId })!;
        var sugar = Db.QueryOne<Artist>(c, "SELECT * FROM artists WHERE id = @id", new { id = existing.Id })!;
        Assert.Contains(sugar.Id, nettles.LinkedArtistIds);
        Assert.Contains(nettles.Id, sugar.LinkedArtistIds);             // the existing artist got the link back
        Assert.Equal("", sugar.Notes); Assert.Equal(existing.Name, sugar.Name);
    }

    [Fact]
    public void The_preview_says_when_the_station_will_be_created_without_a_license()
    {
        using var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        Assert.Contains(imp.Preview(NatMusImporterTests.Synth(), new NatMusOptions(), env.T).Warnings, w => w.StartsWith("The station will be created without a license"));
        Assert.DoesNotContain(imp.Preview(NatMusImporterTests.Synth(), new NatMusOptions { OwnLibrary = false }, env.T).Warnings, w => w.Contains("without a license"));   // unlimited group
        SetLimit(env, env.T.GroupId, 1);                                 // full
        Assert.Contains(imp.Preview(NatMusImporterTests.Synth(), new NatMusOptions { OwnLibrary = false }, env.T).Warnings, w => w.StartsWith("The station will be created without a license"));
        SetLimit(env, env.T.GroupId, 2);
        Assert.DoesNotContain(imp.Preview(NatMusImporterTests.Synth(), new NatMusOptions { OwnLibrary = false }, env.T).Warnings, w => w.Contains("without a license"));
    }
}
