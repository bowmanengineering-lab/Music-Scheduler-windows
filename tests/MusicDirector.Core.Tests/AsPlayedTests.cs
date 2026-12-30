using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;

namespace MusicDirector.Core.Tests;

/// <summary>The as-played log: reading it, finding where the file is, matching it to the log, and every reader of play history treating what aired as the truth.</summary>
public class AsPlayedTests
{
    private static readonly DateOnly D = new(2026, 12, 30);
    private static DateTime At(int h, int m, int s = 0) => D.ToDateTime(new TimeOnly(h, m, s));
    private static AsPlayedProfile P => AsPlayedProfile.Futuri;

    private static AsPlayedService Svc(TestEnv env) => new(env.Db, new SettingsService(env.Db)) { Clock = () => new DateTime(2026, 12, 31, 12, 0, 0) };

    private static ScheduleLog NewLog(TestEnv env, DateOnly d)
    {
        var log = new ScheduleLog { StationId = env.T.StationId, StationName = env.T.StationName, ScheduleDate = d };
        using var c = env.Db.Open();
        Db.Insert(c, log);
        return log;
    }

    private static ScheduleEntry Add(TestEnv env, ScheduleLog log, Category cat, Song? song, DateTime time, int pos = 0)
    {
        var e = new ScheduleEntry { LogId = log.Id, Position = pos, Hour = time.Hour, ScheduledTime = time, SongId = song?.Id, CategoryId = cat.Id, ClockPositionType = "music" };
        using var c = env.Db.Open();
        Db.Insert(c, e);
        return e;
    }

    private static ScheduleEntry Reload(TestEnv env, string id)
    {
        using var c = env.Db.Open();
        return Db.QueryOne<ScheduleEntry>(c, "SELECT * FROM schedule_entries WHERE id = @id", new { id })!;
    }

    private static AirRow R(DateTime t, string artist, string title) => new(t, artist, title);

    // ── Reading ───────────────────────────────────────────────────────────────

    [Fact]
    public void The_sample_file_reads_and_reconciles()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var other = env.Cat("BBB");
        var cc = env.Song(cat, env.Artist("Christopher Cross"), "Never Be the Same");
        var later = env.Song(other, env.Artist("Someone"), "Later Song");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, cc, At(7, 48, 0), 0);
        var e2 = Add(env, log, other, later, At(7, 50, 0), 1);   // after the last line of the file: outside what it covers
        var file = Path.Combine(env.Dir, "20261230.csv");
        File.WriteAllText(file, "Played Time,Artist,Title\r\n2026-12-30 07:48:34,Unknown Artist,HR\r\n2026-12-30 07:48:47,Christopher Cross,Never Be the Same\r\n");

        var parsed = AsPlayedService.ParseFile(file, P, D);
        Assert.Equal(2, parsed.Rows.Count);
        Assert.Empty(parsed.Problems);
        Assert.Equal(new AirRow(At(7, 48, 34), "Unknown Artist", "HR"), parsed.Rows[0]);
        Assert.Equal(new AirRow(At(7, 48, 47), "Christopher Cross", "Never Be the Same"), parsed.Rows[1]);

        var svc = Svc(env);
        var plan = svc.PlanFromFile(env.T, D, file);
        Assert.Equal(1, plan.PlayedCount);
        Assert.Equal(1, plan.MovedCount);
        Assert.Equal(At(7, 48, 47), plan.Played.Single().Aired);
        Assert.Single(plan.Unmatched);
        Assert.Equal("HR", plan.Unmatched[0].Title);
        Assert.Empty(plan.AiredNotScheduled);
        Assert.Equal(PlanKind.Unchanged, plan.Items.Single(i => i.EntryId == e2.Id).Kind);
        Assert.True(plan.IsPartial);
        Assert.Equal("Only entries between 07:48 and 07:48 are reconciled.", plan.CoverageNote);

        svc.Apply(plan);
        var a = Reload(env, e1.Id);
        Assert.Equal("played", a.AirStatus); Assert.Equal(At(7, 48, 47), a.PlayedAt); Assert.False(a.AirManual);
        Assert.Equal(At(7, 48, 0), a.ScheduledTime);   // the log as scheduled is untouched
        Assert.Null(Reload(env, e2.Id).AirStatus);
    }

    [Fact]
    public void Parser_is_tolerant()
    {
        var text = "\uFEFF\"Played Time\",\"Artist\",\"Title\"\n\n2026-12-30 08:00:00,\"Hall, & Oates\",\"Say \"\"Hi\"\", Again\"\n2026-12-30 08:04:00,Prince,Kiss\r\nnot a time,x,y\n2026-12-30 08:05:00,Prince\n2026-12-30 08:06:00,Queen,\n";
        var r = AsPlayedService.Parse(text, P, D);
        Assert.Equal(2, r.Rows.Count);
        Assert.Equal("Hall, & Oates", r.Rows[0].Artist);
        Assert.Equal("Say \"Hi\", Again", r.Rows[0].Title);
        Assert.Equal(At(8, 4), r.Rows[1].Time);
        Assert.Equal(3, r.Problems.Count);
    }

    [Fact]
    public void Header_found_by_name_in_any_order_or_by_index_without_one()
    {
        var swapped = AsPlayedService.Parse("title,PLAYED TIME,artist\nKiss,2026-12-30 08:04:00,Prince\n", P, D);
        Assert.Equal(new AirRow(At(8, 4), "Prince", "Kiss"), Assert.Single(swapped.Rows));

        var custom = P with { HasHeader = false, Delimiter = ';', TimeColumn = "1", ArtistColumn = "3", TitleColumn = "2" };
        var byIndex = AsPlayedService.Parse("12/30/2026 8:04:00 AM;Kiss;Prince\n", custom, D);
        Assert.Equal(new AirRow(At(8, 4), "Prince", "Kiss"), Assert.Single(byIndex.Rows));

        // a header row is recognised even when the profile says there is none
        var noFlag = AsPlayedService.Parse("Played Time,Artist,Title\n2026-12-30 08:04:00,Prince,Kiss\n", P with { HasHeader = false }, D);
        Assert.Single(noFlag.Rows);
    }

    [Fact]
    public void Time_only_rows_end_on_the_files_date_and_a_rolling_file_reaches_back_a_day()
    {
        var r = AsPlayedService.Parse("Played Time,Artist,Title\n23:58:00,A,One\n00:02:30,B,Two\n", P, D);
        Assert.Equal(At(23, 58).AddDays(-1), r.Rows[0].Time);   // the last row has the file's date; going back, 23:58 is later than 00:02: the day before
        Assert.Equal(At(0, 2, 30), r.Rows[1].Time);
        var sameDay = AsPlayedService.Parse("Played Time,Artist,Title\n00:10:00,A,One\n00:20:00,B,Two\n", P, D);
        Assert.All(sameDay.Rows, x => Assert.Equal(D, DateOnly.FromDateTime(x.Time)));
    }

    [Fact]
    public void A_file_being_written_can_be_read()
    {
        using var env = new TestEnv();
        var file = Path.Combine(env.Dir, "live.csv");
        using var w = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);
        var bytes = System.Text.Encoding.UTF8.GetBytes("Played Time,Artist,Title\r\n2026-12-30 08:04:00,Prince,Kiss\r\n");
        w.Write(bytes); w.Flush();
        Assert.Single(AsPlayedService.ParseFile(file, P, D).Rows);
    }

    // ── Where the file is ─────────────────────────────────────────────────────

    private static AppSettings S(Action<AppSettings>? set = null) { var s = new AppSettings { ExportOutputPath = Path.Combine(Path.GetTempPath(), "logs", "MYST") }; set?.Invoke(s); return s; }

    [Fact]
    public void Default_path_is_export_folder_dot_Export_with_the_date_as_the_file_name()
    {
        var r = AsPlayedService.ResolvePath(S(), "MYST", D);
        Assert.Null(r.Problem);
        Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "logs", "MYST", "Export", "20261230.csv")), r.Path);
        Assert.Equal(r.Path, AsPlayedService.ResolvePath(S(s => s.AsPlayedSystem = "playit"), "MYST", D).Path);
    }

    [Fact]
    public void Templates_tokens_and_custom_overrides()
    {
        var export = Path.Combine(Path.GetTempPath(), "logs", "MYST");
        var r = AsPlayedService.ResolvePath(S(s => { s.AsPlayedSystem = "custom"; s.AsPlayedFolder = @"{export}\played\{station}\{yyyy}"; s.AsPlayedFile = "{yy}-{M}-{d}.txt"; }), "myst", D);
        Assert.Null(r.Problem);
        Assert.Equal(Path.GetFullPath(Path.Combine(export, "played", "MYST", "2026", "26-12-30.txt")), r.Path);
        // an empty template falls back to the system's own
        Assert.EndsWith("20261230.csv", AsPlayedService.ResolvePath(S(s => { s.AsPlayedSystem = "custom"; s.AsPlayedFile = ""; }), "MYST", D).Path);
    }

    [Fact]
    public void A_bad_token_or_path_is_a_message_not_a_crash()
    {
        var bad = AsPlayedService.ResolvePath(S(s => s.AsPlayedFile = "{nope}.csv"), "MYST", D);
        Assert.Null(bad.Path); Assert.Contains("nope", bad.Problem);
        Assert.NotNull(AsPlayedService.ResolvePath(S(s => s.AsPlayedFile = "{yyyy"), "MYST", D).Problem);
        Assert.NotNull(AsPlayedService.ResolvePath(S(s => s.ExportOutputPath = ""), "MYST", D).Problem);          // {export} with nothing set
        Assert.NotNull(AsPlayedService.ResolvePath(S(s => s.AsPlayedFolder = "relative\\folder"), "MYST", D).Problem);
    }

    [Fact]
    public void The_path_cannot_name_the_database_or_a_secret()
    {
        using var env = new TestEnv();
        var s = S(x => { x.AsPlayedFolder = env.Dir; x.AsPlayedFile = "test.db"; });
        Assert.NotNull(AsPlayedService.ResolvePath(s, "MYST", D, env.Db.Path).Problem);
        Assert.NotNull(AsPlayedService.ResolvePath(S(x => { x.AsPlayedFolder = env.Dir; x.AsPlayedFile = ".secret_key"; }), "MYST", D).Problem);
        Assert.NotNull(AsPlayedService.ResolvePath(S(x => { x.AsPlayedFolder = @"C:\Windows\System32"; x.AsPlayedFile = "a.csv"; }), "MYST", D).Problem);
        // saving a template with an unknown token is refused
        Assert.Throws<DomainException>(() => new SettingsService(env.Db).Save(new SettingsService.Update { ExportFormat = "csv", AsPlayedFile = "{bogus}.csv" }));
    }

    [Fact]
    public void Settings_round_trip_and_keep_when_not_given()
    {
        using var env = new TestEnv();
        var settings = new SettingsService(env.Db);
        Assert.Equal("futuri", settings.Get().AsPlayedSystem); Assert.False(settings.Get().AsPlayedAuto);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", AsPlayedSystem = "custom", AsPlayedFolder = @"D:\x", AsPlayedFile = "{dd}.log", AsPlayedAuto = true,
            AsPlayedFormat = new JsonObject { ["delimiter"] = "tab", ["hasHeader"] = false, ["timeColumn"] = "2", ["artistColumn"] = "3", ["titleColumn"] = "4", ["timeFormats"] = new JsonArray("HH:mm:ss") } });
        settings.Save(new SettingsService.Update { ExportFormat = "csv" });   // another caller that knows nothing of it
        var s = settings.Get();
        Assert.True(s.AsPlayedAuto); Assert.Equal("custom", s.AsPlayedSystem);
        var p = AsPlayedProfile.From(s);
        Assert.Equal(@"D:\x", p.FolderTemplate); Assert.Equal("{dd}.log", p.FileTemplate);
        Assert.Equal('\t', p.Delimiter); Assert.False(p.HasHeader); Assert.Equal("2", p.TimeColumn); Assert.Equal(new[] { "HH:mm:ss" }, p.TimeFormats);
    }

    // ── Matching ──────────────────────────────────────────────────────────────

    [Fact]
    public void Normalizing_ignores_case_punctuation_the_and_parentheses()
    {
        Assert.Equal(AsPlayedService.Normalize("The Rolling Stones"), AsPlayedService.Normalize("rolling stones"));
        Assert.Equal(AsPlayedService.Normalize("Hall & Oates"), AsPlayedService.Normalize("HALL AND OATES"));
        Assert.Equal(AsPlayedService.Normalize("Don't Stop (Believin')"), AsPlayedService.Normalize("dont stop"));
        Assert.Equal(AsPlayedService.Normalize("Beyoncé"), AsPlayedService.Normalize("Beyonce"));
        Assert.Equal("live", AsPlayedService.Normalize("(Live)"));
        Assert.Equal(AsPlayedService.Normalize("Dance (feat. X)"), AsPlayedService.Normalize("Dance - 2011 Remaster"));
        Assert.NotEqual(AsPlayedService.NormalizeExact("Kiss"), AsPlayedService.NormalizeExact("Kiss (Remix)"));   // exact keeps the parentheses
        Assert.Equal(AsPlayedService.NormalizeExact("Beyonc\u00e9 & Jay-Z!"), AsPlayedService.NormalizeExact("beyonce and jay z"));
    }

    [Fact]
    public void Matching_moves_times_misses_inside_the_file_and_leaves_the_rest()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("The Cars"), "Drive");
        var s2 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var s3 = env.Song(cat, env.Artist("Queen"), "Radio Ga Ga");
        var s4 = env.Song(cat, env.Artist("ABBA"), "Waterloo");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0);
        var e2 = Add(env, log, cat, s2, At(8, 10), 1);     // never aired, inside the file's span
        var e3 = Add(env, log, cat, s3, At(8, 20), 2);
        var e4 = Add(env, log, cat, s4, At(14, 0), 3);     // outside (and more than 4 hours from) the file: untouched
        var rows = new[]
        {
            R(At(8, 1, 10), "Cars", "Drive"),                       // the artist without "The": still a match; moved 70 s
            R(At(8, 21), "QUEEN", "radio ga-ga"),
            R(At(8, 30), "Unknown Artist", "HR"),                   // not music
            R(At(8, 31), "ABBA", "Dancing Queen"),                  // not in the library
        };
        var svc = Svc(env);
        var plan = svc.Plan(env.T, D, rows);
        Assert.Equal(PlanKind.Played, plan.Items.Single(i => i.EntryId == e1.Id).Kind);
        Assert.Equal(At(8, 1, 10), plan.Items.Single(i => i.EntryId == e1.Id).Aired);
        Assert.Equal(PlanKind.Missed, plan.Items.Single(i => i.EntryId == e2.Id).Kind);
        Assert.Equal(PlanKind.Played, plan.Items.Single(i => i.EntryId == e3.Id).Kind);
        Assert.DoesNotContain(plan.Items, i => i.EntryId == e4.Id);   // beyond four hours: not even looked at
        Assert.Equal(2, plan.Unmatched.Count);
        Assert.Empty(plan.AiredNotScheduled);

        svc.Apply(plan);
        Assert.Equal("missed", Reload(env, e2.Id).AirStatus);
        Assert.Null(Reload(env, e2.Id).PlayedAt);
        Assert.Null(Reload(env, e4.Id).AirStatus);
        // the songs: the missed play is not a play
        Assert.Equal(0, env.GetSong(s2.Id).PlayCountTotal); Assert.Null(env.GetSong(s2.Id).LastScheduledAt);
        Assert.Equal(1, env.GetSong(s1.Id).PlayCountTotal); Assert.Equal(At(8, 1, 10), env.GetSong(s1.Id).LastScheduledAt);
    }

    [Fact]
    public void Entries_outside_the_files_span_are_untouched_even_when_near()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D);
        var before = Add(env, log, cat, s2, At(7, 0), 0);
        var inside = Add(env, log, cat, s1, At(9, 0), 1);
        var after = Add(env, log, cat, s2, At(11, 0), 2);
        var plan = Svc(env).Plan(env.T, D, new[] { R(At(8, 0), "x", "HR"), R(At(8, 30), "x", "HR"), R(At(9, 10), "x", "HR"), R(At(9, 50), "x", "HR") });
        Assert.Equal(PlanKind.Unchanged, plan.Items.Single(i => i.EntryId == before.Id).Kind);
        Assert.Equal(PlanKind.Missed, plan.Items.Single(i => i.EntryId == inside.Id).Kind);
        Assert.Equal(PlanKind.Unchanged, plan.Items.Single(i => i.EntryId == after.Id).Kind);
        Assert.Equal("Only entries between 08:00 and 09:50 are reconciled.", plan.CoverageNote);
    }

    [Fact]
    public void A_song_that_aired_twice_pairs_with_the_nearer_entries_and_one_scheduled_twice_but_aired_once_misses_the_other()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var twice = env.Song(cat, env.Artist("Prince"), "Kiss"); var once = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D);
        var a1 = Add(env, log, cat, twice, At(8, 0), 0); var a2 = Add(env, log, cat, twice, At(12, 10), 1);
        var b1 = Add(env, log, cat, once, At(9, 0), 2); var b2 = Add(env, log, cat, once, At(13, 0), 3);
        var rows = new List<AirRow> { R(At(8, 5), "Prince", "Kiss"), R(At(12, 0), "Prince", "Kiss"), R(At(13, 2), "Queen", "Bohemian") };
        for (var t = At(8, 40); t < At(12, 0); t = t.AddMinutes(30)) rows.Add(R(t, "x", "HR"));   // the automation kept logging in between
        var plan = Svc(env).Plan(env.T, D, rows);
        Assert.Equal(At(8, 5), plan.Items.Single(i => i.EntryId == a1.Id).Aired);
        Assert.Equal(At(12, 0), plan.Items.Single(i => i.EntryId == a2.Id).Aired);
        Assert.Equal(PlanKind.Missed, plan.Items.Single(i => i.EntryId == b1.Id).Kind);
        Assert.Equal(At(13, 2), plan.Items.Single(i => i.EntryId == b2.Id).Aired);
    }

    [Fact]
    public void Aired_but_not_scheduled_and_secondary_artists()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var duet = env.Song(cat, env.Artist("Kenny Rogers"), "Islands in the Stream", s => s.SecondaryArtistIds = new() { env.Artist("Dolly Parton").Id });
        var plan = Svc(env).Plan(env.T, D, new[] { R(At(8, 0), "Dolly Parton", "Islands in the Stream"), R(At(8, 5), "Someone Else", "Islands in the Stream") });
        Assert.Single(plan.AiredNotScheduled);
        Assert.Equal(duet.Id, plan.AiredNotScheduled[0].SongId);
        Assert.Single(plan.Unmatched);   // the same title by an artist the song does not have
    }

    [Fact]
    public void Manual_entries_are_left_alone_and_the_station_scope_holds()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D);
        var manual = Add(env, log, cat, s1, At(8, 0), 0);
        var auto = Add(env, log, cat, s2, At(8, 10), 1);
        var other = env.OtherStation("Other", "OTH");
        var otherLog = new ScheduleLog { StationId = other.StationId, StationName = other.StationName, ScheduleDate = D };
        ScheduleEntry foreign;
        using (var c = env.Db.Open()) Db.Insert(c, otherLog);
        foreign = Add(env, otherLog, cat, s2, At(8, 12), 0);
        var svc = Svc(env);
        svc.SetAir(env.T, manual.Id, "played", At(8, 3));
        var plan = svc.Plan(env.T, D, new[] { R(At(8, 0), "x", "HR"), R(At(8, 30), "x", "HR") });   // would mark both missed
        Assert.Contains(plan.Items, i => i.EntryId == manual.Id && i.Kind == PlanKind.SkippedManual);
        svc.Apply(plan);
        var m = Reload(env, manual.Id);
        Assert.Equal("played", m.AirStatus); Assert.Equal(At(8, 3), m.PlayedAt); Assert.True(m.AirManual);
        Assert.Equal("missed", Reload(env, auto.Id).AirStatus);
        Assert.Null(Reload(env, foreign.Id).AirStatus);   // another station's log is never part of the plan
        // and a manual call on another station's entry is refused
        Assert.Throws<NotFoundException>(() => svc.SetAir(env.T, foreign.Id, "missed", null));
        Assert.Throws<NotFoundException>(() => svc.ClearAir(env.T, foreign.Id));
    }

    // ── Applying ──────────────────────────────────────────────────────────────

    [Fact]
    public void Apply_is_idempotent_and_follows_a_newer_file()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0); var e2 = Add(env, log, cat, s2, At(8, 10), 1);
        var svc = Svc(env);
        var rows1 = new[] { R(At(8, 0), "Prince", "Kiss"), R(At(8, 20), "x", "HR") };    // exactly as scheduled: still "played"
        var first = svc.Apply(svc.Plan(env.T, D, rows1));
        Assert.Equal(1, first.Played); Assert.Equal(0, first.Moved); Assert.Equal(1, first.Missed); Assert.Equal(2, first.Changed);
        Assert.Equal("played", Reload(env, e1.Id).AirStatus);
        var again = svc.Apply(svc.Plan(env.T, D, rows1));
        Assert.Equal(0, again.Changed);
        // the file grows and now has the missed song: an automatic "missed" becomes "played"
        var rows2 = rows1.Concat(new[] { R(At(8, 12), "Queen", "Bohemian") }).ToArray();
        Assert.Equal(1, svc.Apply(svc.Plan(env.T, D, rows2)).Changed);
        var r2 = Reload(env, e2.Id);
        Assert.Equal("played", r2.AirStatus); Assert.Equal(At(8, 12), r2.PlayedAt);
        Assert.Equal(1, env.GetSong(s2.Id).PlayCountTotal);
        // and one that no longer matches, inside the span, follows the new plan
        Assert.Equal(1, svc.Apply(svc.Plan(env.T, D, rows1)).Changed);
        Assert.Equal("missed", Reload(env, e2.Id).AirStatus);
        Assert.Equal(0, env.GetSong(s2.Id).PlayCountTotal);
    }

    [Fact]
    public void ClearAir_restores_and_a_stale_plan_cannot_override_a_later_manual_call()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0);
        var svc = Svc(env);
        var stale = svc.Plan(env.T, D, new[] { R(At(8, 1), "Prince", "Kiss") });
        svc.SetAir(env.T, e1.Id, "missed", null);
        Assert.Equal(0, env.GetSong(s1.Id).PlayCountTotal);
        Assert.Equal(1, svc.Apply(stale).Skipped);   // a person decided in between
        Assert.Equal("missed", Reload(env, e1.Id).AirStatus);
        svc.ClearAir(env.T, e1.Id);
        var back = Reload(env, e1.Id);
        Assert.Null(back.AirStatus); Assert.Null(back.PlayedAt); Assert.False(back.AirManual);
        Assert.Equal(1, env.GetSong(s1.Id).PlayCountTotal); Assert.Equal(At(8, 0), env.GetSong(s1.Id).LastScheduledAt);
        Assert.Throws<DomainException>(() => svc.SetAir(env.T, e1.Id, "bogus", null));
    }

    // ── Readers of play history ───────────────────────────────────────────────

    [Fact]
    public void History_readers_use_what_aired()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian"); var s3 = env.Song(cat, env.Artist("ABBA"), "Waterloo");
        var day = new DateOnly(2026, 11, 10); DateTime At(int h, int m) => day.ToDateTime(new TimeOnly(h, m));
        var log = NewLog(env, day);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0); var e2 = Add(env, log, cat, s2, At(9, 0), 1); var e3 = Add(env, log, cat, s3, At(10, 0), 2);
        var svc = Svc(env);
        svc.SetAir(env.T, e1.Id, "played", At(8, 40));
        svc.SetAir(env.T, e2.Id, "missed", null);
        using var c = env.Db.Open();
        var last = Engine.StationLastPlays(c, env.T.StationId);
        Assert.Equal(At(8, 40), last[s1.Id]);
        Assert.False(last.ContainsKey(s2.Id));
        Assert.Equal(At(10, 0), last[s3.Id]);
        Assert.Equal(At(8, 40), Engine.StationLastPlaysBefore(c, env.T.StationId, At(12, 0), e3.Id)[s1.Id]);
        Assert.False(Engine.StationLastPlaysBefore(c, env.T.StationId, At(12, 0), e3.Id).ContainsKey(s2.Id));
        Assert.Equal(At(8, 40), env.GetSong(s1.Id).LastScheduledAt);
        // the library's play list and the schedule grids
        var library = new LibraryService(env.Db);
        Assert.Equal(At(8, 40), Assert.Single(library.SongPlays(env.T, s1.Id)).Time);
        Assert.Empty(library.SongPlays(env.T, s2.Id));
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        Assert.Equal(At(8, 40), Assert.Single(sched.SongScheduleGrid(env.T, s1.Id).Past).ScheduledTime);
        Assert.Empty(sched.SongScheduleGrid(env.T, s2.Id).Past);
        // same-hour history leaves the missed play out
        Assert.DoesNotContain(Engine.SameHourHistory(c, env.T.StationId, day.AddDays(1))[1], x => x.Item1 == s2.Id);
        Assert.Contains(Engine.SameHourHistory(c, env.T.StationId, day.AddDays(1))[1], x => x.Item1 == s1.Id);
    }

    [Fact]
    public void Replacing_the_song_forgets_what_aired()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D.AddDays(30));
        var when = D.AddDays(30).ToDateTime(new TimeOnly(8, 0));
        var e1 = Add(env, log, cat, s1, when, 0);
        var svc = Svc(env);
        svc.SetAir(env.T, e1.Id, "missed", null);
        new ScheduleService(env.Db, new SettingsService(env.Db)).ReplaceEntry(env.T, log.Id, e1.Id, s2.Id);
        var r = Reload(env, e1.Id);
        Assert.Equal(s2.Id, r.SongId); Assert.Null(r.AirStatus); Assert.False(r.AirManual);
    }

    private static (TestEnv Env, Song Only, Clock Clk, DateOnly Day, ScheduleEntry Neighbour) YesterdayWith(DateTime time)
    {
        var env = new TestEnv();
        var a = env.Cat("AAA", 0, 180);
        var only = env.Song(a, env.Artist("solo"));
        var nbDate = TestEnv.Day.AddDays(-1);
        var nb = NewLog(env, nbDate);
        var e = Add(env, nb, a, only, time, 0);
        var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
        return (env, only, clk, TestEnv.Day, e);
    }

    [Fact]
    public void A_missed_song_on_the_neighbouring_day_is_eligible_again_and_nothing_is_saved_back()
    {
        var yesterday = new DateTime(2026, 12, 13, 23, 30, 0);
        var d0 = TestEnv.Day.ToDateTime(new TimeOnly(0, 0));
        string? neighbourRowBefore;
        // as scheduled, its 180-minute rest blocks it
        {
            var (env, only, clk, _, _) = YesterdayWith(yesterday);
            using (env)
            {
                var (log, _) = env.Gen(clk, start: d0, end: d0.AddHours(1));
                Assert.Null(env.MusicEntries(log!.Id).Single().SongId);
            }
        }
        // it did not air: free to play
        {
            var (env, only, clk, _, nb) = YesterdayWith(yesterday);
            using (env)
            {
                Svc(env).SetAir(env.T, nb.Id, "missed", null);
                using (var c = env.Db.Open()) neighbourRowBefore = string.Join("|", Db.Rows(c, "SELECT * FROM schedule_entries WHERE id = @id", new { id = nb.Id }).Single());
                var (log, _) = env.Gen(clk, start: d0, end: d0.AddHours(1));
                Assert.Equal(only.Id, env.MusicEntries(log!.Id).Single().SongId);
                using (var c = env.Db.Open())
                    Assert.Equal(neighbourRowBefore, string.Join("|", Db.Rows(c, "SELECT * FROM schedule_entries WHERE id = @id", new { id = nb.Id }).Single()));   // the in-memory override was never saved
                var after = Reload(env, nb.Id);
                Assert.Equal(only.Id, after.SongId); Assert.Equal(yesterday, after.ScheduledTime); Assert.Equal("missed", after.AirStatus);
            }
        }
    }

    [Fact]
    public void A_neighbouring_play_that_aired_later_blocks_and_one_that_aired_earlier_frees()
    {
        var d0 = TestEnv.Day.ToDateTime(new TimeOnly(0, 0));
        // scheduled 20:00 (free by midnight), really aired 23:30: blocked
        {
            var (env, _, clk, _, nb) = YesterdayWith(new DateTime(2026, 12, 13, 20, 0, 0));
            using (env)
            {
                Svc(env).SetAir(env.T, nb.Id, "played", new DateTime(2026, 12, 13, 23, 30, 0));
                using var c = env.Db.Open();
                Assert.Equal(new DateTime(2026, 12, 13, 23, 30, 0), Engine.StationLastPlays(c, env.T.StationId).Values.Single());
                var (log, _) = env.Gen(clk, start: d0, end: d0.AddHours(1));
                Assert.Null(env.MusicEntries(log!.Id).Single().SongId);
            }
        }
        // scheduled 23:30 (blocked), really aired 20:00: free
        {
            var (env, only, clk, _, nb) = YesterdayWith(new DateTime(2026, 12, 13, 23, 30, 0));
            using (env)
            {
                Svc(env).SetAir(env.T, nb.Id, "played", new DateTime(2026, 12, 13, 20, 0, 0));
                var (log, _) = env.Gen(clk, start: d0, end: d0.AddHours(1));
                Assert.Equal(only.Id, env.MusicEntries(log!.Id).Single().SongId);
            }
        }
    }

    // ── Exact and loose matching ──────────────────────────────────────────────

    [Fact]
    public void Exact_matches_are_paired_before_loose_ones()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var artist = env.Artist("Prince");
        var plain = env.Song(cat, artist, "Kiss"); var remix = env.Song(cat, artist, "Kiss (Remix)");
        var log = NewLog(env, D);
        var a = Add(env, log, cat, plain, At(8, 0), 0); var b = Add(env, log, cat, remix, At(8, 1), 1);
        var plan = Svc(env).Plan(env.T, D, new[] { R(At(8, 0, 30), "Prince", "Kiss (Remix)"), R(At(8, 1, 30), "Prince", "Kiss") });
        Assert.Equal(At(8, 1, 30), plan.Items.Single(i => i.EntryId == a.Id).Aired);
        Assert.Equal(At(8, 0, 30), plan.Items.Single(i => i.EntryId == b.Id).Aired);
    }

    [Fact]
    public void Loose_matching_ignores_notes_feat_suffixes_truncation_and_artist_spelling()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Toto"), "Africa (Live)");
        var s2 = env.Song(cat, env.Artist("Prince"), "Dance");
        var s3 = env.Song(cat, env.Artist("AC/DC"), "Supercalifragilisticexpialidocious");
        var s4 = env.Song(cat, env.Artist("Kenny Rogers"), "Gambler");
        var log = NewLog(env, D);
        var es = new[] { s1, s2, s3, s4 }.Select((s, n) => Add(env, log, cat, s, At(8, 0).AddMinutes(10 * n), n)).ToList();
        var plan = Svc(env).Plan(env.T, D, new[]
        {
            R(At(8, 1), "Toto", "Africa"), R(At(8, 11), "Prince", "Dance - 2011 Remaster"),
            R(At(8, 21), "ACDC", "Supercalifragilistic"), R(At(8, 31), "Kenny Rogers feat. Dolly Parton", "Gambler"),
        });
        for (int n = 0; n < 4; n++) Assert.Equal(PlanKind.Played, plan.Items.Single(i => i.EntryId == es[n].Id).Kind);
        Assert.Empty(plan.Unmatched);
    }

    // ── Sanity guard, veto, margins, gaps ─────────────────────────────────────

    private static (TestEnv Env, List<ScheduleEntry> Entries) Songs(int count, int startMin = 5, int stepMin = 10)
    {
        var env = new TestEnv();
        var cat = env.Cat("AAA");
        var log = NewLog(env, D);
        var entries = new List<ScheduleEntry>();
        for (int n = 0; n < count; n++) entries.Add(Add(env, log, cat, env.Song(cat, env.Artist("a" + n), "Title " + n), At(8, 0).AddMinutes(startMin + stepMin * n), n));
        return (env, entries);
    }

    private static List<AirRow> Hr(DateTime from, DateTime to, int stepMin = 10)
    { var l = new List<AirRow>(); for (var t = from; t <= to; t = t.AddMinutes(stepMin)) l.Add(R(t, "Unknown Artist", "HR")); return l; }

    [Fact]
    public void The_guard_distrusts_a_file_that_would_mark_most_songs_missed_or_cannot_be_read()
    {
        var (env, _) = Songs(6);
        using (env)
        {
            var svc = Svc(env);
            var bad = svc.Plan(env.T, D, Hr(At(8, 0), At(9, 0)));   // lines near the songs, none of them the songs: the columns are probably wrong
            Assert.Equal(6, bad.MissedCount);
            Assert.Contains("6 of 6", bad.Suspicious);
            Assert.NotNull(svc.Plan(env.T, D, Array.Empty<AirRow>()).Suspicious);
            var good = Enumerable.Range(0, 6).Select(n => R(At(8, 5).AddMinutes(10 * n), "a" + n, "Title " + n)).ToList();
            Assert.Null(svc.Plan(env.T, D, good).Suspicious);
            var unreadable = svc.Plan(env.T, D, good);
            unreadable.Problems.AddRange(new[] { "bad", "bad" });   // 2 of 8 lines unreadable
            Assert.Contains("could not be read", unreadable.Suspicious);
        }
    }

    [Fact]
    public void Few_entries_do_not_trip_the_guard()
    {
        var (env, _) = Songs(3);
        using (env) Assert.Null(Svc(env).Plan(env.T, D, Hr(At(8, 0), At(8, 40))).Suspicious);
    }

    [Fact]
    public void An_unknown_line_near_an_unmatched_entry_vetoes_missed()
    {
        var (env, _) = Songs(1, startMin: 10);   // the song is scheduled 08:10
        using (env)
        {
            var rows = new List<AirRow> { R(At(8, 0), "x", "HR"), R(At(8, 11), "Someone", "Something Unknown"), R(At(8, 30), "x", "HR") };
            var item = Svc(env).Plan(env.T, D, rows).Items.Single();
            Assert.Equal(PlanKind.Uncertain, item.Kind);
            Assert.Contains("Something Unknown", item.Note);
            rows.RemoveAt(1);   // the same file without the line near it
            Assert.Equal(PlanKind.Missed, Svc(env).Plan(env.T, D, rows).Items.Single().Kind);
        }
    }

    [Fact]
    public void Entries_just_before_the_last_line_are_not_called_missed()
    {
        var (env, es) = Songs(2, startMin: 20, stepMin: 8);   // 08:20 and 08:28
        using (env)
        {
            var plan = Svc(env).Plan(env.T, D, new[] { R(At(8, 0), "x", "HR"), R(At(8, 10), "x", "HR"), R(At(8, 30), "x", "HR") });
            Assert.Equal(PlanKind.Missed, plan.Items.Single(i => i.EntryId == es[0].Id).Kind);
            Assert.Equal(PlanKind.Uncertain, plan.Items.Single(i => i.EntryId == es[1].Id).Kind);   // two minutes before the end of the file
        }
    }

    [Fact]
    public void Entries_inside_a_hole_in_the_file_are_not_called_missed()
    {
        var (env, es) = Songs(2, startMin: 5, stepMin: 55);   // 08:05 (covered) and 09:00 (in the hole)
        using (env)
        {
            var plan = Svc(env).Plan(env.T, D, new[] { R(At(8, 0), "x", "HR"), R(At(8, 10), "x", "HR"), R(At(10, 0), "x", "HR"), R(At(10, 10), "x", "HR") });
            Assert.Equal(PlanKind.Missed, plan.Items.Single(i => i.EntryId == es[0].Id).Kind);
            var hole = plan.Items.Single(i => i.EntryId == es[1].Id);
            Assert.Equal(PlanKind.Uncertain, hole.Kind);
            Assert.Equal("inside a gap in the file", hole.Note);
            Svc(env).Apply(plan);   // an uncertain entry is not written
            Assert.Null(Reload(env, es[1].Id).AirStatus);
        }
    }

    // ── Header handling ───────────────────────────────────────────────────────

    [Fact]
    public void A_file_without_a_header_loses_nothing()
    {
        var r = AsPlayedService.Parse("2026-12-30 08:04:00,Prince,Kiss\r\n2026-12-30 08:09:00,Queen,Bohemian\r\n", P, D);
        Assert.Equal(2, r.Rows.Count); Assert.Empty(r.Problems);
        Assert.Equal("Kiss", r.Rows[0].Title);
    }

    [Fact]
    public void A_header_without_the_artist_column_is_reported_not_guessed()
    {
        var r = AsPlayedService.Parse("Played Time,Title\n2026-12-30 08:04:00,Kiss\n", P, D);
        Assert.Contains(r.Problems, x => x.Contains("Artist"));
        Assert.Equal(new AirRow(At(8, 4), "", "Kiss"), Assert.Single(r.Rows));
        Assert.Empty(AsPlayedService.Parse("Played,Artist,Name\nx,y,z\n", P, D).Rows);
    }

    // ── The daily run ─────────────────────────────────────────────────────────

    [Fact]
    public void The_daily_decision()
    {
        var set = new TimeOnly(9, 0);
        var now = new DateTime(2026, 12, 31, 10, 0, 0);
        var today = new DateOnly(2026, 12, 31);
        var old = now.AddHours(-2);
        // offset 0 (the default): the file dated today
        Assert.Equal(today, AsPlayedService.TargetDate(now, 0));
        Assert.Equal(today.AddDays(-1), AsPlayedService.TargetDate(now, 1));
        Assert.Equal(AutoDecision.Run, AsPlayedService.Decide(now, set, 0, null, true, old));
        Assert.Equal(AutoDecision.Run, AsPlayedService.Decide(now, set, 0, today.AddDays(-1), true, old));
        Assert.Equal(AutoDecision.AlreadyDone, AsPlayedService.Decide(now, set, 0, today, true, old));
        Assert.Equal(AutoDecision.NotYet, AsPlayedService.Decide(now.Date.AddHours(8), set, 0, null, true, old));
        Assert.Equal(AutoDecision.FileMissing, AsPlayedService.Decide(now, set, 0, null, false, null));
        Assert.Equal(AutoDecision.FileTooFresh, AsPlayedService.Decide(now, set, 0, null, true, now.AddMinutes(-1)));
        Assert.Equal(AutoDecision.Run, AsPlayedService.Decide(now, set, 0, null, true, now.AddMinutes(-3)));
        Assert.Equal(AutoDecision.Run, AsPlayedService.Decide(now.Date.AddHours(23), set, 0, null, true, old));   // still the same day: keeps trying until midnight
        // offset 1: the file dated yesterday; the last run is that file's date
        Assert.Equal(AutoDecision.AlreadyDone, AsPlayedService.Decide(now, set, 1, today.AddDays(-1), true, old));
        Assert.Equal(AutoDecision.Run, AsPlayedService.Decide(now, set, 1, today, true, old));
    }

    private static readonly DateTime Present = new(2026, 12, 31, 3, 0, 0);   // "now" for the auto tests: yesterday is D

    [Fact]
    public void The_auto_service_reconciles_yesterday_once_and_respects_its_switches()
    {
        using var env = new TestEnv();
        var export = Path.Combine(env.Dir, "MYST"); Directory.CreateDirectory(Path.Combine(export, "Export"));
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = export, AsPlayedAuto = true, AsPlayedTime = "02:00", AsPlayedDayOffset = 1 });
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0); var e2 = Add(env, log, cat, s2, At(8, 20), 1);
        var svc = new AsPlayedService(env.Db, settings);
        bool allowed = true;
        using var auto = new AsPlayedAutoService(() => svc, () => env.T, () => allowed);
        var file = Path.Combine(export, "Export", "20261230.csv");

        Assert.Equal("", auto.Cycle(env.T, Present));                   // no file yet
        Assert.Contains("No as-played file", auto.LastError);
        File.WriteAllText(file, "Played Time,Artist,Title\r\n2026-12-30 08:02:00,Prince,Kiss\r\n2026-12-30 08:10:00,x,HR\r\n2026-12-30 08:40:00,x,HR\r\n");
        File.SetLastWriteTime(file, Present.AddSeconds(-30));
        Assert.Equal("", auto.Cycle(env.T, Present));                   // still being written
        Assert.Contains("waiting", auto.LastError);
        File.SetLastWriteTime(file, Present.AddHours(-3));
        allowed = false;
        Assert.Equal("", auto.Cycle(env.T, Present));                   // the licence gate is up
        allowed = true;
        Assert.Equal("", auto.Cycle(env.T, Present.Date.AddHours(1)));  // before the set time
        Assert.Null(Reload(env, e1.Id).AirStatus);

        Assert.NotEqual("", auto.Cycle(env.T, Present));
        Assert.Equal(At(8, 2), Reload(env, e1.Id).PlayedAt);
        Assert.Equal("missed", Reload(env, e2.Id).AirStatus);
        Assert.NotNull(auto.LastRun); Assert.Null(auto.LastError);
        Assert.Equal(D, SettingsService.AsPlayedLastRunFor(settings.Get().AsPlayedLastRun, env.T.StationId));
        Assert.Null(SettingsService.AsPlayedLastRunFor(settings.Get().AsPlayedLastRun, "another-station"));

        svc.SetAir(env.T, e2.Id, "played", null);
        Assert.Equal("", auto.Cycle(env.T, Present));                   // done for that day
        Assert.Equal("played", Reload(env, e2.Id).AirStatus);

        settings.Save(new SettingsService.Update { ExportFormat = "csv", AsPlayedAuto = false });
        Assert.Equal("", auto.Cycle(env.T, Present.AddDays(1)));
    }

    [Fact]
    public void The_auto_service_does_not_apply_a_suspicious_file_and_the_day_stays_open()
    {
        using var env = new TestEnv();
        var export = Path.Combine(env.Dir, "MYST"); Directory.CreateDirectory(Path.Combine(export, "Export"));
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = export, AsPlayedAuto = true, AsPlayedDayOffset = 1, AsPlayedTime = "02:00" });
        var cat = env.Cat("AAA"); var log = NewLog(env, D);
        var entries = Enumerable.Range(0, 6).Select(n => Add(env, log, cat, env.Song(cat, env.Artist("a" + n), "Title " + n), At(8, 5).AddMinutes(10 * n), n)).ToList();
        var file = Path.Combine(export, "Export", "20261230.csv");
        File.WriteAllText(file, "Played Time,Artist,Title\r\n" + string.Join("", Hr(At(8, 0), At(9, 0)).Select(r => $"{r.Time:yyyy-MM-dd HH:mm:ss},x,HR\r\n")));
        File.SetLastWriteTime(file, Present.AddHours(-3));
        using var auto = new AsPlayedAutoService(() => new AsPlayedService(env.Db, settings), () => env.T, () => true);
        Assert.Equal("", auto.Cycle(env.T, Present));
        Assert.Contains("not applied", auto.LastError);
        Assert.All(entries, e => Assert.Null(Reload(env, e.Id).AirStatus));
        Assert.Null(SettingsService.AsPlayedLastRunFor(settings.Get().AsPlayedLastRun, env.T.StationId));
    }

    [Fact]
    public void The_auto_service_reports_an_unusable_path_and_the_time_is_validated()
    {
        using var env = new TestEnv();
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = "", AsPlayedAuto = true, AsPlayedTime = "02:00" });   // {export} with no export folder
        using var auto = new AsPlayedAutoService(() => new AsPlayedService(env.Db, settings), () => env.T, () => true);
        Assert.Equal("", auto.Cycle(env.T, Present));
        Assert.NotNull(auto.LastError);
        Assert.Throws<DomainException>(() => settings.Save(new SettingsService.Update { ExportFormat = "csv", AsPlayedTime = "25:99" }));
        settings.Save(new SettingsService.Update { ExportFormat = "csv", AsPlayedTime = "4:30" });
        Assert.Equal("04:30", settings.Get().AsPlayedTime);
    }

    // ── The scheduler writes entries back whole ───────────────────────────────

    [Fact]
    public void Writing_back_a_stale_entry_keeps_what_aired()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var s1 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var log = NewLog(env, D);
        var e = Add(env, log, cat, s1, At(8, 0), 0);
        var stale = Reload(env, e.Id);                          // what the scheduler loaded before generating
        Svc(env).SetAir(env.T, e.Id, "played", At(8, 5));        // committed in between
        using (var c = env.Db.Open())
        {
            Engine.RefreshAirFields(c, new[] { stale }, null);
            stale.RotationScore = "1.0";
            Db.Update(c, stale);                                // the scheduler's full write
        }
        var after = Reload(env, e.Id);
        Assert.Equal("played", after.AirStatus); Assert.Equal(At(8, 5), after.PlayedAt); Assert.True(after.AirManual); Assert.Equal("1.0", after.RotationScore);
    }

    // ── Utils: saving only the as-played columns, and "yesterday now" ─────────

    [Fact]
    public void Saving_the_as_played_settings_touches_nothing_else_and_the_settings_save_leaves_them_alone()
    {
        using var env = new TestEnv();
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", MusicFolder = @"D:\Music", PrintHeader = "Hello" });
        settings.SaveAsPlayed(new SettingsService.Update { AsPlayedSystem = "playit", AsPlayedAuto = true, AsPlayedTime = "3:15", AsPlayedFile = "{dd}.csv" });
        var s = settings.Get();
        Assert.Equal(@"D:\Music", s.MusicFolder); Assert.Equal("Hello", s.PrintHeader); Assert.Equal("csv", s.ExportFormat);   // untouched by the as-played save
        Assert.Equal("playit", s.AsPlayedSystem); Assert.True(s.AsPlayedAuto); Assert.Equal("03:15", s.AsPlayedTime); Assert.Equal("{dd}.csv", s.AsPlayedFile);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", MusicFolder = @"D:\Other" });   // the Settings screen
        s = settings.Get();
        Assert.Equal(@"D:\Other", s.MusicFolder);
        Assert.Equal("playit", s.AsPlayedSystem); Assert.True(s.AsPlayedAuto); Assert.Equal("03:15", s.AsPlayedTime);
        Assert.Throws<DomainException>(() => settings.SaveAsPlayed(new SettingsService.Update { AsPlayedFile = "{bogus}" }));
        Assert.Throws<DomainException>(() => settings.SaveAsPlayed(new SettingsService.Update { AsPlayedTime = "nope" }));
    }

    [Fact]
    public void The_station_note_logic()
    {
        var f = AsPlayedProfile.Futuri;
        Assert.True(AsPlayedService.NeedsStationToken(true, "", "", f));
        Assert.False(AsPlayedService.NeedsStationToken(false, "", "", f));
        Assert.False(AsPlayedService.NeedsStationToken(true, @"{export}\{station}", "", f));
        Assert.False(AsPlayedService.NeedsStationToken(true, "", "{station}_{yyyy}.csv", f));
    }

    [Fact]
    public void Reconcile_now_uses_the_daily_path_and_the_guard()
    {
        using var env = new TestEnv();
        var export = Path.Combine(env.Dir, "MYST"); Directory.CreateDirectory(Path.Combine(export, "Export"));
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = export });   // the daily run is OFF: this still works
        settings.SaveAsPlayed(new SettingsService.Update { AsPlayedDayOffset = 1 });
        var cat = env.Cat("AAA"); var s1 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0);
        using var auto = new AsPlayedAutoService(() => new AsPlayedService(env.Db, settings), () => env.T, () => true);
        Assert.False(auto.RunNow(env.T, Present).Ok);   // no file
        var file = Path.Combine(export, "Export", "20261230.csv");
        File.WriteAllText(file, "Played Time,Artist,Title\r\n2026-12-30 08:03:00,Prince,Kiss\r\n");
        var (ok, text) = auto.RunNow(env.T, Present);
        Assert.True(ok, text);
        Assert.Equal(At(8, 3), Reload(env, e1.Id).PlayedAt);
        Assert.Equal(D, SettingsService.AsPlayedLastRunFor(settings.Get().AsPlayedLastRun, env.T.StationId));
        Assert.Null(auto.LastError); Assert.Contains("aired", auto.LastSummary);
        // a file the guard distrusts is refused with the reason
        File.WriteAllText(file, "");
        var refused = auto.RunNow(env.T, Present);
        Assert.False(refused.Ok); Assert.Contains("not applied", refused.Text);
    }

    // ── A file of another station's songs; the rolling file dated today ───────

    [Fact]
    public void A_file_none_of_whose_lines_match_the_stations_songs_is_suspicious_and_not_listed_line_by_line()
    {
        var (env, _) = Songs(6);
        using (env)
        {
            var rows = Enumerable.Range(0, 40).Select(n => R(At(8, 0).AddSeconds(90 * n), "Some Artist " + n, "Unrelated Song " + n)).ToList();
            var plan = Svc(env).Plan(env.T, D, rows);
            Assert.Equal(0, plan.MissedCount);
            Assert.Equal(0, plan.PlayedCount);
            Assert.Contains("None of the 40 lines", plan.Suspicious);
            Assert.Contains("0 of 6 scheduled songs found", plan.Suspicious);
            Assert.True(plan.NothingMatches);
            Assert.Equal(40, plan.Unmatched.Count);
        }
    }

    [Fact]
    public void Mostly_unmatched_lines_with_hardly_any_songs_found_is_suspicious_too()
    {
        var (env, _) = Songs(12);
        using (env)
        {
            var rows = Enumerable.Range(0, 120).Select(n => R(At(7, 30).AddSeconds(90 * n + 20), "Some Artist " + n, "Unrelated Song " + n)).ToList();
            rows.Add(R(At(8, 5), "a0", "Title 0"));   // one of the twelve is there
            var plan = Svc(env).Plan(env.T, D, rows);
            Assert.Equal(1, plan.PlayedCount);
            Assert.Contains("Only 1 of", plan.Suspicious);
        }
    }

    [Fact]
    public void The_rolling_file_dated_today_is_read_by_default_and_the_file_date_is_what_is_remembered()
    {
        using var env = new TestEnv();
        var export = Path.Combine(env.Dir, "MYST"); Directory.CreateDirectory(Path.Combine(export, "Export"));
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = export, AsPlayedAuto = true });
        Assert.Equal(0, settings.Get().AsPlayedDayOffset); Assert.Equal("09:00", settings.Get().AsPlayedTime);   // the defaults
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var s2 = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var log = NewLog(env, D);
        var e1 = Add(env, log, cat, s1, At(8, 0), 0); var e2 = Add(env, log, cat, s2, At(20, 0), 1);
        // the file made on 12-31 covers the previous 24 hours: 12-30 07:15 to 12-31 06:45
        var lines = new List<string> { "Played Time,Artist,Title" };
        for (var t = At(7, 15); t <= At(7, 15).AddHours(23.5); t = t.AddMinutes(30))
        {
            if (t == At(7, 45)) lines.Add($"{At(8, 3):yyyy-MM-dd HH:mm:ss},Prince,Kiss");
            lines.Add($"{t:yyyy-MM-dd HH:mm:ss},x,HR");
        }
        var file = Path.Combine(export, "Export", "20261231.csv");   // named for the day it was made
        File.WriteAllText(file, string.Join("\r\n", lines) + "\r\n");
        var now = new DateTime(2026, 12, 31, 10, 0, 0);
        File.SetLastWriteTime(file, now.AddHours(-3));
        using var auto = new AsPlayedAutoService(() => new AsPlayedService(env.Db, settings), () => env.T, () => true);
        Assert.NotEqual("", auto.Cycle(env.T, now));
        Assert.Equal(At(8, 3), Reload(env, e1.Id).PlayedAt);
        Assert.Equal("missed", Reload(env, e2.Id).AirStatus);   // inside the file's own span, not the calendar day
        Assert.Equal(new DateOnly(2026, 12, 31), SettingsService.AsPlayedLastRunFor(settings.Get().AsPlayedLastRun, env.T.StationId));
        Assert.Equal("", auto.Cycle(env.T, now));               // done for that file
    }

    // ── Working the templates out from a chosen file ──────────────────────────

    private static readonly DateTime Written = new(2026, 12, 30, 9, 0, 0);

    [Fact]
    public void The_file_name_template_is_read_from_the_name()
    {
        var a = AsPlayedService.InferFileTemplate("20261230.csv", Written, "MYST");
        Assert.Equal("{yyyy}{MM}{dd}.csv", a.Template); Assert.Equal(new DateOnly(2026, 12, 30), a.Date);
        Assert.Equal("Read the date as 2026-12-30 from the name.", a.Note);
        var b = AsPlayedService.InferFileTemplate("261230.pipl", Written, "MYST");
        Assert.Equal("{yy}{MM}{dd}.pipl", b.Template); Assert.Equal(new DateOnly(2026, 12, 30), b.Date);
        var c = AsPlayedService.InferFileTemplate("2026-12-30_log.txt", Written, "MYST");
        Assert.Equal("{yyyy}-{MM}-{dd}_log.txt", c.Template);
        var d = AsPlayedService.InferFileTemplate("MYST_20261230.csv", Written, "MYST");
        Assert.Equal("{station}_{yyyy}{MM}{dd}.csv", d.Template);
        var e = AsPlayedService.InferFileTemplate("aired.csv", Written, "MYST");
        Assert.Equal("aired.csv", e.Template); Assert.Null(e.Date); Assert.Contains("No date", e.Note);
    }

    [Fact]
    public void Date_forms_and_the_reading_closest_to_the_files_write_date()
    {
        Assert.Equal("{MM}-{dd}-{yyyy}.csv", AsPlayedService.InferFileTemplate("12-30-2026.csv", Written, null).Template);
        Assert.Equal("{M}_{d}_{yyyy}.log", AsPlayedService.InferFileTemplate("1_5_2027.log", new DateTime(2027, 1, 5), null).Template);
        Assert.Equal("{dd}-{MM}-{yyyy}.csv", AsPlayedService.InferFileTemplate("30-12-2026.csv", Written, null).Template);   // 30 cannot be a month
        // 261230 is also not a date as ddMMyy (month 30), but 271230 vs a file written 2027-12-30: the closer reading is read as 2027
        Assert.Equal(new DateOnly(2026, 12, 30), AsPlayedService.InferFileTemplate("a_20261230_b_20260101.csv", Written, null).Date);   // two dates in the name: the one near the write date
        Assert.Equal(new DateOnly(2026, 1, 1), AsPlayedService.InferFileTemplate("a_20261230_b_20260101.csv", new DateTime(2026, 1, 1, 8, 0, 0), null).Date);
        Assert.Null(AsPlayedService.InferFileTemplate("20261340.csv", Written, null).Date);   // not a real date
    }

    [Fact]
    public void The_folder_template_uses_export_and_station()
    {
        Assert.Equal(@"{export}\Export", AsPlayedService.InferFolderTemplate(@"C:\logs\MYST\Export", @"C:\logs\MYST\", "MYST"));
        Assert.Equal(@"{export}", AsPlayedService.InferFolderTemplate(@"C:\logs\MYST", @"C:\logs\MYST", "ZZZ"));
        Assert.Equal(@"D:\as played\{station}\Export", AsPlayedService.InferFolderTemplate(@"D:\as played\myst\Export", @"C:\logs\MYST", "MYST"));
        Assert.Equal(@"C:\logs\MYSTERY\Export", AsPlayedService.InferFolderTemplate(@"C:\logs\MYSTERY\Export", @"C:\logs\MYST", "MYST"));   // only whole folder names
    }

    [Fact]
    public void The_layout_is_read_from_a_header_line_or_left_alone()
    {
        var a = AsPlayedService.DetectLayout("Played Time,Artist,Title");
        Assert.Equal(new DetectedLayout(',', "Played Time", "Artist", "Title"), a);
        var b = AsPlayedService.DetectLayout("\uFEFFDate;Performer;Song name");
        Assert.Equal(new DetectedLayout(';', "Date", "Performer", "Song name"), b);
        Assert.Null(AsPlayedService.DetectLayout("2026-12-30 08:00:00,Prince,Kiss"));
        Assert.Null(AsPlayedService.DetectLayout(""));
    }

    // ── Settings sections save on their own ───────────────────────────────────

    private static Dictionary<string, string?> SettingsRow(TestEnv env)
    {
        using var c = env.Db.Open();
        using var cmd = Db.Cmd(c, "SELECT * FROM app_settings ORDER BY rowid LIMIT 1");
        using var r = cmd.ExecuteReader(); r.Read();
        var d = new Dictionary<string, string?>();
        for (int n = 0; n < r.FieldCount; n++) d[r.GetName(n)] = r.IsDBNull(n) ? null : r.GetValue(n).ToString();
        return d;
    }

    [Fact]
    public void Each_settings_section_saves_only_its_own_columns()
    {
        using var env = new TestEnv();
        var settings = new SettingsService(env.Db);
        var other = Path.Combine(env.Dir, "out1") + Path.DirectorySeparatorChar;
        var other2 = Path.Combine(env.Dir, "out2") + Path.DirectorySeparatorChar;
        // an update with something different in EVERY field: a section must pick out only its own
        SettingsService.Update U() => new()
        {
            MusicFolder = @"D:\Music", ScanErrorCsvPath = @"D:\scan.csv", AbyssmediaBpmPath = @"D:\bpm.exe", AnthropicApiKey = "sk-test-key",
            ExportFormat = "faai", ExportOutputPath = other, ExportAudioId = "path", ExportCustomFields = new JsonArray(),
            Export2Format = "csv", Export2OutputPath = other2,
            PrintHeader = "Hdr", PrintPageNumbers = false, PrintEntriesPerPage = 7, PrintColumns = new JsonArray(),
            MailgunApiKey = "key-abc", MailgunDomain = "mg.example.com", AppBaseUrl = "https://example.com",
        };
        var expected = new Dictionary<SettingsService.Section, string[]>
        {
            [SettingsService.Section.MusicFolder] = new[] { "music_folder" },
            [SettingsService.Section.ScanErrors] = new[] { "scan_error_csv_path" },
            [SettingsService.Section.Ai] = new[] { "abyssmedia_bpm_path", "anthropic_api_key" },
            [SettingsService.Section.Email] = new[] { "mailgun_api_key", "mailgun_domain", "app_base_url" },
            [SettingsService.Section.Export1] = new[] { "export_format", "export_output_path", "export_audio_id", "export_custom_fields" },
            [SettingsService.Section.Export2] = new[] { "export2_format", "export2_output_path" },
            [SettingsService.Section.Print] = new[] { "print_header", "print_columns", "print_page_numbers", "print_entries_per_page" },
        };
        foreach (var (section, columns) in expected)
        {
            var before = SettingsRow(env);
            settings.SaveSection(section, U());
            var after = SettingsRow(env);
            var changed = before.Keys.Where(k => before[k] != after[k]).ToHashSet();
            Assert.True(changed.Count > 0, section + " changed nothing");
            Assert.Subset(columns.ToHashSet(), changed);   // nothing outside its own columns moved
        }
        var s = settings.Get();
        Assert.Equal(@"D:\Music", s.MusicFolder); Assert.Equal("faai", s.ExportFormat); Assert.Equal("Hdr", s.PrintHeader); Assert.Equal("mg.example.com", s.MailgunDomain);
        Assert.Equal("sk-test-key", settings.AnthropicApiKey()); Assert.Equal("key-abc", settings.MailgunApiKey());
        // empty secrets keep what is stored; the old all-at-once Save still works
        settings.SaveSection(SettingsService.Section.Ai, new SettingsService.Update { AbyssmediaBpmPath = @"D:\other.exe" });
        Assert.Equal("sk-test-key", settings.AnthropicApiKey());
        settings.Save(new SettingsService.Update { ExportFormat = "csv", MusicFolder = @"D:\Again" });
        Assert.Equal(@"D:\Again", settings.Get().MusicFolder);
    }

    [Fact]
    public void A_section_checks_its_own_paths_and_urls_only()
    {
        using var env = new TestEnv();
        var settings = new SettingsService(env.Db);
        // a bad export path stops the export section, not the others; a bad URL stops only the email section
        var bad = new SettingsService.Update { ExportOutputPath = env.Db.Path, AppBaseUrl = "ftp://nope", MusicFolder = @"D:\Fine" };
        Assert.Throws<DomainException>(() => settings.SaveSection(SettingsService.Section.Export1, bad));
        Assert.Throws<DomainException>(() => settings.SaveSection(SettingsService.Section.Email, bad));
        settings.SaveSection(SettingsService.Section.MusicFolder, bad);
        Assert.Equal(@"D:\Fine", settings.Get().MusicFolder);
        Assert.Equal("", settings.Get().ExportOutputPath);
    }

    // ── Round 5 ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_time_only_rolling_file_spanning_two_days_is_dated_from_its_end()
    {
        var text = "Played Time,Artist,Title\n08:10:00,A,One\n12:00:00,B,Two\n23:50:00,C,Three\n00:20:00,D,Four\n07:55:00,E,Five\n08:01:51,F,Six\n";
        var r = AsPlayedService.Parse(text, P, D);   // made on D: runs from D-1 08:10 to D 08:01:51
        Assert.Equal(new[] { At(8, 10).AddDays(-1), At(12, 0).AddDays(-1), At(23, 50).AddDays(-1), At(0, 20), At(7, 55), At(8, 1, 51) }, r.Rows.Select(x => x.Time).ToArray());
    }

    [Fact]
    public void The_day_offset_is_set_to_yesterday_once_for_installs_that_already_ran_the_daily_reconcile()
    {
        using var env = new TestEnv();
        using (var c = env.Db.Open())
        {
            Db.Execute(c, "UPDATE app_settings SET as_played_auto = 1");
            Db.Execute(c, "ALTER TABLE app_settings DROP COLUMN as_played_day_offset");   // the database as 1.0.99 left it
        }
        Schema.Initialize(env.Db);
        Assert.Equal(1, new SettingsService(env.Db).Get().AsPlayedDayOffset);
        new SettingsService(env.Db).SaveAsPlayed(new SettingsService.Update { AsPlayedDayOffset = 0 });
        Schema.Initialize(env.Db);   // not again on every start
        Assert.Equal(0, new SettingsService(env.Db).Get().AsPlayedDayOffset);
        using (var c = env.Db.Open())
        {
            Db.Execute(c, "UPDATE app_settings SET as_played_auto = 0");
            Db.Execute(c, "ALTER TABLE app_settings DROP COLUMN as_played_day_offset");
        }
        Schema.Initialize(env.Db);
        Assert.Equal(0, new SettingsService(env.Db).Get().AsPlayedDayOffset);   // auto was off: the new default
    }

    [Fact]
    public void The_layout_picks_the_best_named_columns()
    {
        Assert.Equal(new DetectedLayout(',', "Played Time", "Artist", "Title"), AsPlayedService.DetectLayout("Played Time,Artist,Title"));
        var split = AsPlayedService.DetectLayout("Date,Time,Artist,Title");   // separate date and time cells: not describable
        Assert.NotNull(split!.Problem); Assert.Equal("", split.TimeColumn);
        Assert.Null(AsPlayedService.DetectLayout("Track ID,Title,Artist"));   // no time column: not a layout, and Track ID is never the title
        var l = AsPlayedService.DetectLayout("Track ID,Air Time,Performer,Track Title");
        Assert.Equal(new DetectedLayout(',', "Air Time", "Performer", "Track Title"), l);
        var g = AsPlayedService.GuessFields("2026-12-30 08:00:00;Prince;Kiss");
        Assert.Equal((';', 3), g);
    }

    [Fact]
    public void Only_the_start_of_a_file_is_read_for_its_first_line()
    {
        using var env = new TestEnv();
        var file = Path.Combine(env.Dir, "big.csv");
        File.WriteAllText(file, "Played Time,Artist,Title\r\n" + new string('x', 5_000_000));
        Assert.Equal("Played Time,Artist,Title", AsPlayedService.ReadFirstLine(file));
        File.WriteAllText(file, new string('y', 100_000));   // one endless line: cut at the bound
        Assert.Equal(4096, AsPlayedService.ReadFirstLine(file, 4096)!.Length);
    }

    [Fact]
    public void The_station_code_is_replaced_only_as_a_whole_word_and_a_guessed_day_month_order_is_said()
    {
        Assert.Equal("{station}_{yyyy}{MM}{dd}.csv", AsPlayedService.InferFileTemplate("MYST_20261230.csv", Written, "MYST").Template);
        Assert.Equal("MYSTERY_{yyyy}{MM}{dd}.csv", AsPlayedService.InferFileTemplate("MYSTERY_20261230.csv", Written, "MYST").Template);
        Assert.Equal("aMYSTb_{yyyy}{MM}{dd}-{station}.csv", AsPlayedService.InferFileTemplate("aMYSTb_20261230-MYST.csv", Written, "MYST").Template);
        var amb = AsPlayedService.InferFileTemplate("03-04-2026.csv", new DateTime(2026, 4, 3, 12, 0, 0), null);   // 3 April or 4 March: the write date says 3 April
        Assert.Equal(new DateOnly(2026, 4, 3), amb.Date); Assert.Equal("{dd}-{MM}-{yyyy}.csv", amb.Template);
        Assert.Contains("(day/month order guessed)", amb.Note);
        var amb2 = AsPlayedService.InferFileTemplate("03-04-2026.csv", new DateTime(2026, 3, 4, 12, 0, 0), null);
        Assert.Equal(new DateOnly(2026, 3, 4), amb2.Date); Assert.Equal("{MM}-{dd}-{yyyy}.csv", amb2.Template);
        Assert.DoesNotContain("guessed", AsPlayedService.InferFileTemplate("30-12-2026.csv", Written, null).Note);   // only one reading is possible
    }

    // ── Plays that aired without being scheduled ──────────────────────────────

    private static List<AirExtra> Extras(TestEnv env) { using var c = env.Db.Open(); return Db.Query<AirExtra>(c, "SELECT * FROM air_extras ORDER BY played_at"); }

    [Fact]
    public void An_unscheduled_play_is_recorded_once_and_counts_against_the_song()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var s1 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var svc = Svc(env);
        var rows = new[] { R(At(8, 0), "Prince", "Kiss"), R(At(8, 20), "x", "HR") };
        var plan = svc.Plan(env.T, D, rows, "file-1");
        Assert.Equal(1, plan.NewExtraCount);
        Assert.Equal(1, plan.ChangeCount);
        Assert.Equal(0, svc.Apply(plan).ExtrasAdded);   // no line of the file pairs with a scheduled song: not verified as this station's
        Assert.Empty(Extras(env));
        var r1 = svc.Apply(plan, force: true);
        Assert.Equal(1, r1.ExtrasAdded);
        var x = Assert.Single(Extras(env));
        Assert.Equal(s1.Id, x.SongId); Assert.Equal(At(8, 0), x.PlayedAt); Assert.Equal(AsPlayedService.NormalizeSource("file-1"), x.Source); Assert.Equal(env.T.StationId, x.StationId);
        Assert.Equal(1, env.GetSong(s1.Id).PlayCountTotal); Assert.Equal(At(8, 0), env.GetSong(s1.Id).LastScheduledAt);
        // the same file again: nothing new, and the plan says it is already recorded
        var again = svc.Plan(env.T, D, rows, "file-1");
        Assert.Equal(0, again.NewExtraCount); Assert.True(again.AiredNotScheduled.Single().AlreadyRecorded); Assert.Equal(0, again.ChangeCount);
        Assert.Equal(0, svc.Apply(again).ExtrasAdded);
        Assert.Single(Extras(env)); Assert.Equal(1, env.GetSong(s1.Id).PlayCountTotal);
        // readers
        using (var c = env.Db.Open()) Assert.Equal(At(8, 0), Engine.StationLastPlays(c, env.T.StationId)[s1.Id]);
        var play = Assert.Single(new LibraryService(env.Db).SongPlays(env.T, s1.Id));
        Assert.True(play.Unscheduled); Assert.Equal(At(8, 0), play.Time);
        var sched = new ScheduleService(env.Db, new SettingsService(env.Db));
        Assert.Equal(At(8, 0), Assert.Single(sched.SongScheduleGrid(env.T, s1.Id).Past).ScheduledTime);
        using (var c = env.Db.Open()) Assert.Contains((s1.Id, 8), Engine.SameHourHistory(c, env.T.StationId, D.AddDays(1))[1]);
    }

    [Fact]
    public void An_unscheduled_play_twenty_minutes_earlier_keeps_the_scheduler_from_placing_the_song()
    {
        var d0 = TestEnv.Day.ToDateTime(new TimeOnly(8, 0));
        foreach (var withExtra in new[] { false, true })
        {
            using var env = new TestEnv();
            var a = env.Cat("AAA", 0, 180);
            var only = env.Song(a, env.Artist("solo"));
            var clk = env.Clock(new[] { ("music", (Category?)a, 0) });
            if (withExtra) Svc(env).AddExtraPlay(env.T, only.Id, d0.AddMinutes(-20));
            var (log, _) = env.Gen(clk, start: d0, end: d0.AddHours(1));
            var placed = env.MusicEntries(log!.Id).Single().SongId;
            if (withExtra) Assert.Null(placed); else Assert.Equal(only.Id, placed);
        }
    }

    [Fact]
    public void An_extra_on_the_day_before_counts_for_the_rules_but_is_no_slot_or_neighbour()
    {
        var h = new History(new Dictionary<string, DateTime>());
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var s1 = env.Song(cat, env.Artist("a"), "One"); var s2 = env.Song(cat, env.Artist("b"), "Two");
        var t0 = new DateTime(2026, 12, 14, 8, 0, 0);
        h.Add(t0, 0, s2, null);
        h.AddExtra(t0.AddMinutes(1), s1);
        Assert.Equal(1, h.Items.Count);                                  // no placement
        Assert.False(h.HasSlot(t0.AddMinutes(1), 0));                    // no slot
        Assert.Empty(h.After(t0, 0));                                    // never a neighbour
        Assert.Equal(1.0, h.NearestSong(s1.Id, t0.AddMinutes(2), 30));   // but it separates the song
    }

    [Fact]
    public void A_corrected_file_takes_back_only_its_own_stale_extras_and_a_later_pairing_removes_the_extra()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var kiss = env.Song(cat, env.Artist("Prince"), "Kiss"); var bo = env.Song(cat, env.Artist("Queen"), "Bohemian"); var other = env.Song(cat, env.Artist("ABBA"), "Waterloo");
        var svc = Svc(env);
        svc.AddExtraPlay(env.T, other.Id, At(8, 5));                      // by hand: never touched
        using (var c = env.Db.Open()) Db.Insert(c, new AirExtra { StationId = env.T.StationId, SongId = other.Id, PlayedAt = At(8, 7), Source = "another-file" });
        var both = new[] { R(At(8, 0), "Prince", "Kiss"), R(At(8, 10), "Queen", "Bohemian"), R(At(8, 20), "x", "HR") };
        Assert.Equal(2, svc.Apply(svc.Plan(env.T, D, both, "f1"), force: true).ExtrasAdded);
        Assert.Equal(4, Extras(env).Count);
        // the corrected file no longer has Bohemian
        var fixedFile = new[] { R(At(8, 0), "Prince", "Kiss"), R(At(8, 20), "x", "HR") };
        var plan = svc.Plan(env.T, D, fixedFile, "f1");
        Assert.Equal(1, plan.ExtrasToRemove);
        var r = svc.Apply(plan);
        Assert.Equal(1, r.ExtrasRemoved);
        Assert.Equal(new[] { kiss.Id, other.Id, other.Id }, Extras(env).Select(x => x.SongId).ToArray());   // Kiss (f1), the manual one and the other file's
        Assert.Equal(0, env.GetSong(bo.Id).PlayCountTotal);
        // Kiss is scheduled afterwards: the plan pairs the line with the entry and the extra goes
        var log = NewLog(env, D);
        var e = Add(env, log, cat, kiss, At(8, 1), 0);
        var paired = svc.Plan(env.T, D, fixedFile, "f1");
        Assert.Equal(PlanKind.Played, paired.Items.Single().Kind); Assert.Empty(paired.AiredNotScheduled);
        var r2 = svc.Apply(paired);
        Assert.Equal(1, r2.ExtrasRemoved);
        Assert.DoesNotContain(Extras(env), x => x.SongId == kiss.Id);
        Assert.Equal(1, env.GetSong(kiss.Id).PlayCountTotal); Assert.Equal(At(8, 0), env.GetSong(kiss.Id).LastScheduledAt);   // the scheduled play, at the time it aired
    }

    [Fact]
    public void Old_lines_are_not_recorded_loose_matches_are_flagged_and_manual_plays_are_tenant_safe()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var africa = env.Song(cat, env.Artist("Toto"), "Africa (Live)"); var kiss = env.Song(cat, env.Artist("Prince"), "Kiss");
        var svc = Svc(env);
        var old = new DateTime(2026, 11, 1, 8, 0, 0);   // more than 30 days before the clock
        var plan = svc.Plan(env.T, D, new[] { R(old, "Prince", "Kiss"), R(At(8, 0), "Toto", "Africa"), R(At(8, 30), "x", "HR") }, "f");
        Assert.False(plan.AiredNotScheduled.Single(a => a.SongId == kiss.Id).Recordable);
        Assert.Equal("older than 30 days", plan.AiredNotScheduled.Single(a => a.SongId == kiss.Id).Reason);
        Assert.True(plan.AiredNotScheduled.Single(a => a.SongId == africa.Id).Loose);
        Assert.Equal(0, svc.Apply(plan, force: true).ExtrasAdded);   // a loose match and an old line are never written, even when forced
        Assert.Empty(Extras(env));
        Assert.Equal("loose match", plan.AiredNotScheduled.Single(a => a.SongId == africa.Id).Reason);
        // by hand
        var other = env.OtherStation("Other", "OTH");
        var x = svc.AddExtraPlay(env.T, kiss.Id, At(9, 0));
        Assert.Throws<DomainException>(() => svc.AddExtraPlay(env.T, kiss.Id, At(9, 0)));
        Assert.Throws<NotFoundException>(() => svc.RemoveExtraPlay(other, x.Id));
        Assert.Equal(1, env.GetSong(kiss.Id).PlayCountTotal);
        svc.RemoveExtraPlay(env.T, x.Id);
        Assert.Equal(0, env.GetSong(kiss.Id).PlayCountTotal);
    }

    [Fact]
    public void Unscheduling_keeps_extras_deleting_the_song_removes_them_and_an_old_database_gets_the_table()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var s1 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var svc = Svc(env);
        svc.AddExtraPlay(env.T, s1.Id, At(8, 0));
        var log = NewLog(env, D); Add(env, log, cat, s1, At(9, 0), 0);
        new ScheduleService(env.Db, new SettingsService(env.Db)).DeleteLog(env.T, log.Id);
        Assert.Single(Extras(env));
        new LibraryService(env.Db).DeleteSong(env.T, s1.Id);
        Assert.Empty(Extras(env));
        using (var c = env.Db.Open()) Db.Execute(c, "DROP TABLE air_extras");
        Schema.Initialize(env.Db);
        Assert.Empty(Extras(env));   // the table is back
    }

    // ── Round 7: only sure matches, a trusted file, no double counting ────────

    [Fact]
    public void Only_an_exact_unambiguous_match_is_recorded()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var k1 = env.Song(cat, env.Artist("Prince"), "Kiss"); var k2 = env.Song(cat, env.Artist("Art of Noise"), "Kiss");
        var only = env.Song(cat, env.Artist("Queen"), "Bohemian");
        var svc = Svc(env);
        var plan = svc.Plan(env.T, D, new[] { R(At(8, 0), "Unknown Artist", "Kiss"), R(At(8, 10), "Prince", "Kiss"), R(At(8, 20), "Unknown Artist", "Bohemian"), R(At(8, 30), "x", "HR") }, "f");
        var unknown = plan.AiredNotScheduled.Single(a => a.Row.Time == At(8, 0));
        Assert.False(unknown.Recordable); Assert.Contains("ambiguous", unknown.Reason);                        // two songs called Kiss, no artist to tell them apart
        Assert.True(plan.AiredNotScheduled.Single(a => a.Row.Time == At(8, 10)).Recordable);                    // the artist settles it
        Assert.True(plan.AiredNotScheduled.Single(a => a.Row.Time == At(8, 20)).Recordable);                    // one song of that title in the whole library
        Assert.Equal(2, plan.NewExtraCount); Assert.Equal(1, plan.NotRecordedCount);
        svc.Apply(plan, force: true);
        Assert.Equal(new[] { k1.Id, only.Id }, Extras(env).Select(x => x.SongId).ToArray());
    }

    [Fact]
    public void Unscheduled_plays_need_a_file_shown_to_be_this_stations()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var songs = Enumerable.Range(0, 14).Select(n => env.Song(cat, env.Artist("a" + n), "Title " + n)).ToList();
        var svc = Svc(env);
        var rows = songs.Take(2).Select((x, n) => R(At(8, 0).AddMinutes(10 * n), "a" + n, "Title " + n)).ToList();
        var plan = svc.Plan(env.T, D, rows, "f");
        Assert.Contains("Cannot verify this file belongs to this station", plan.Suspicious);
        Assert.Equal(0, svc.Apply(plan).ExtrasAdded);
        // one line pairs with a scheduled song: verified
        var log = NewLog(env, D); Add(env, log, cat, songs[0], At(8, 1), 0);
        var ok = svc.Plan(env.T, D, rows, "f");
        Assert.Null(ok.Suspicious);
        Assert.Equal(1, svc.Apply(ok).ExtrasAdded);
        // far more unscheduled lines than paired ones is not trusted either
        var many = songs.Select((x, n) => R(At(10, 0).AddMinutes(10 * n), "a" + n, "Title " + n)).ToList();
        many.Add(R(At(8, 0), "a0", "Title 0"));
        var big = svc.Plan(env.T, D, many, "g");
        Assert.True(big.NewExtraCount > 10);
        Assert.Contains("only 1 of its lines pair", big.Suspicious);
    }

    [Fact]
    public void One_airing_is_one_play_however_the_lines_or_sources_are_written()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var kiss = env.Song(cat, env.Artist("Prince"), "Kiss"); var bo = env.Song(cat, env.Artist("Queen"), "Bohemian"); var wl = env.Song(cat, env.Artist("ABBA"), "Waterloo");
        var svc = Svc(env);
        svc.AddExtraPlay(env.T, wl.Id, At(8, 40, 30));   // by hand, half a minute off the file's line
        var log = NewLog(env, D); Add(env, log, cat, bo, At(8, 20), 0);   // scheduled, aired 8:21; the file also shows it again 90 seconds later
        var file = Path.Combine(env.Dir, "Played.csv");
        var rows = new[]
        {
            R(At(8, 0), "Prince", "Kiss"), R(At(8, 1), "Prince", "Kiss"),                        // two lines of one airing
            R(At(8, 21), "Queen", "Bohemian"), R(At(8, 22, 20), "Queen", "Bohemian"),             // the second is the same airing as the scheduled play
            R(At(8, 40), "ABBA", "Waterloo"), R(At(9, 0), "x", "HR"),                              // the manual play is the same airing
        };
        var plan = svc.Plan(env.T, D, rows, file);
        Assert.Equal(2, plan.AiredNotScheduled.Count);
        Assert.Equal(1, plan.NewExtraCount);
        Assert.Equal(1, svc.Apply(plan).ExtrasAdded);
        Assert.Equal(1, Extras(env).Count(x => x.SongId == kiss.Id));
        // the same file under another spelling of its path, with its times shifted: the old set is replaced, wherever it fell in the file
        var shifted = rows.Select(r => r.Title == "Kiss" ? r with { Time = r.Time.AddMinutes(30) } : r).ToArray();
        var plan2 = svc.Plan(env.T, D, shifted, file.ToUpperInvariant());
        Assert.Equal(1, plan2.ExtrasToRemove);
        var r2 = svc.Apply(plan2);
        Assert.Equal(1, r2.ExtrasRemoved);
        Assert.Equal(At(8, 30), Extras(env).Single(x => x.SongId == kiss.Id).PlayedAt);
        Assert.Equal(1, Extras(env).Count(x => x.SongId == wl.Id && x.Source == "manual"));
        // a stored source is the full path
        Assert.Equal(AsPlayedService.NormalizeSource(file.ToUpperInvariant()), Extras(env).Single(x => x.SongId == kiss.Id).Source);
        Assert.Equal(Path.GetFullPath("rel.csv"), AsPlayedService.NormalizeSource("rel.csv"));
        Assert.Equal("manual", AsPlayedService.NormalizeSource("manual"));
    }

    [Fact]
    public void The_audit_counts_unscheduled_plays_as_the_scheduler_does()
    {
        ScheduleLog MakeLog(TestEnv env, Category cat, Song song)
        {
            var log = NewLog(env, TestEnv.Day);
            Add(env, log, cat, song, TestEnv.Day.ToDateTime(new TimeOnly(8, 10)), 0);
            return log;
        }
        int Violations(TestEnv env, ScheduleLog log)
        {
            using var c = env.Db.Open();
            return Audit.Build(c, env.T, env.GetLog(log.Id), null, true).Slots.Sum(sl => sl.Violations.Count);
        }
        using var plain = new TestEnv();
        var c1 = plain.Cat("AAA", 0, 180); var s1 = plain.Song(c1, plain.Artist("solo"));
        var baseline = Violations(plain, MakeLog(plain, c1, s1));
        using var withExtra = new TestEnv();
        var c2 = withExtra.Cat("AAA", 0, 180); var s2 = withExtra.Song(c2, withExtra.Artist("solo"));
        Svc(withExtra).AddExtraPlay(withExtra.T, s2.Id, TestEnv.Day.ToDateTime(new TimeOnly(8, 0)));   // ten minutes before the logged play
        var l2 = MakeLog(withExtra, c2, s2);
        Assert.True(Violations(withExtra, l2) > baseline);
        // and the engine agrees: that song is not a clean candidate for that slot
        var sched = new ScheduleService(withExtra.Db, new SettingsService(withExtra.Db));
        var entry = withExtra.Entries(l2.Id).Single();
        Assert.True(sched.Candidates(withExtra.T, l2.Id, entry.Id).Single(x => x.Song.Id == s2.Id).Violations.Any(v => v.IsHard));
    }

    [Fact]
    public void Deleting_a_station_takes_its_unscheduled_plays_and_moving_it_counts_them()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var s1 = env.Song(cat, env.Artist("Prince"), "Kiss");
        var other = env.OtherStation("Other", "OTH");
        Svc(env).AddExtraPlay(other, s1.Id, At(8, 0));
        using (var c = env.Db.Open()) Assert.Equal(1, StationService.StationDataCounts(c, other.StationId)["unscheduled plays"]);
        new StationService(env.Db).DeleteStation(other.StationId);
        Assert.Empty(Extras(env));
    }

    [Fact]
    public void A_picked_files_literal_folder_is_saved_and_resolves_to_that_file_while_the_token_form_is_only_a_suggestion()
    {
        using var env = new TestEnv();
        var export = Path.Combine(env.Dir, "MYST"); var folder = Path.Combine(export, "Export");
        Directory.CreateDirectory(folder);
        var picked = Path.Combine(folder, "20261230.csv"); File.WriteAllText(picked, "x");
        var inferred = AsPlayedService.InferFileTemplate("20261230.csv", File.GetLastWriteTime(picked), "MYST");
        Assert.Equal(@"{export}\Export", AsPlayedService.InferFolderTemplate(folder, export, "MYST"));   // the tip shown beside the box
        var settings = new SettingsService(env.Db);
        settings.Save(new SettingsService.Update { ExportFormat = "csv", ExportOutputPath = export });
        settings.SaveAsPlayed(new SettingsService.Update { AsPlayedFolder = folder, AsPlayedFile = inferred.Template });   // what Browse puts in the boxes
        Assert.Equal(folder, settings.Get().AsPlayedFolder);   // stored literally, not as a token
        var r = AsPlayedService.ResolvePath(settings.Get(), "MYST", inferred.Date!.Value, env.Db.Path);
        Assert.Equal(Path.GetFullPath(picked), r.Path);
    }
}
