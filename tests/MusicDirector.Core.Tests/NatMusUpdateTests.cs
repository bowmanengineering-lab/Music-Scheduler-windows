using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Applying a newer Natural Music backup to a station that an older one made.</summary>
public class NatMusUpdateTests
{
    private static NatMusRow Row(MemoryNatMusSource s, string table, string idCol, string id) => s.Table(table).Single(r => r.S(idCol) == id);
    private static NatMusRow SongRow(MemoryNatMusSource s, string id) => Row(s, "Songs", "SongID", id);

    /// <summary>The synthetic old backup, and a newer one: a new category, artist and song; a changed intro, album and length; song 8 gone; later plays.</summary>
    private static MemoryNatMusSource Newer()
    {
        var s = NatMusImporterTests.Synth();
        s.Add("Categories", ("CategoryID", "C"), ("CategoryRank", "7"), ("CategoryName", "Light Current"), ("SearchDepth", "10"), ("MinimumRest", "Normal"));
        s.Add("Artists", ("ArtistID", "6"), ("Artist", "ELTON JOHN"), ("NeverViolate", "03:00"), ("Preferred", "06:00"), ("Points", "250"));
        s.Add("Songs", ("SongID", "40"), ("Title", "ROCKET MAN"), ("Artist1ID", "6"), ("Artist2ID", "0"), ("Category", "C"), ("Source", "M000040"), ("Intro", "10"), ("Length", "04:41"), ("Year", "1972"), ("TempoIn", "2"), ("Gender", "M"), ("EntryDate", "2024-11-10T00:00:00"));
        SongRow(s, "1")["Intro"] = "20"; SongRow(s, "1")["Album"] = "ARRIVAL"; SongRow(s, "3")["Length"] = "03:50";
        ((List<NatMusRow>)s.Table("Songs")).Remove(SongRow(s, "8"));
        s.Add("History", ("HistID", "n1"), ("HistDateTime", "2024-11-20T10:00:00"), ("HistSongID", "1"));
        s.Add("History", ("HistID", "n2"), ("HistDateTime", "2024-11-21T11:00:00"), ("HistSongID", "40"));
        SongRow(s, "1")["PlayCount"] = "12";
        return s;
    }

    private static Dictionary<string, HashSet<string>> Snapshot(Db db)
    {
        using var c = db.Open();
        var snap = new Dictionary<string, HashSet<string>>();
        foreach (var t in Db.Rows(c, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").Select(r => r[0]!.ToString()!))
            snap[t] = Db.Rows(c, $"SELECT * FROM {t}").Select(r => string.Join("\u001f", r.Select(v => v?.ToString() ?? "\u0000"))).ToHashSet();
        return snap;
    }

    private static void SameData(Dictionary<string, HashSet<string>> a, Dictionary<string, HashSet<string>> b, string why)
    {
        foreach (var (t, rows) in a) Assert.True(rows.SetEquals(b[t]), $"{t} changed: {why}");
    }

    private static (TestEnv Env, NatMusResult Imported, Tenant Target, NatMusImporter Imp) Imported(bool ownLibrary = true)
    {
        var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        var res = imp.Import(NatMusImporterTests.Synth(), env.T, new NatMusOptions { OwnLibrary = ownLibrary });
        return (env, res, new Tenant(res.StationId, res.StationName, res.GroupId), imp);
    }

    private static Song ByTitle(TestEnv env, string group, string title) { using var c = env.Db.Open(); return Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND title = @t", new { g = group, t = title })!; }

    // ── markers and keys written at import time ──

    [Fact]
    public void An_import_records_where_it_came_from_and_the_id_and_imported_values_of_every_row()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var src = NatMusImporterTests.Synth(); ((MemoryNatMusSource)src).SourceName = "x.zip";
            var m = imp.GetMarker(res.StationId)!;
            Assert.Equal("memory", m.SourceName); Assert.Equal("TEST", m.SourceStationCall); Assert.Null(m.LastUpdatedAt);
            using var c = env.Db.Open();
            long K(string e) => Db.ScalarLong(c, "SELECT COUNT(*) FROM import_keys WHERE station_id = @s AND entity = @e", new { s = res.StationId, e });
            Assert.Equal(res.Counts.Songs, K("song")); Assert.Equal(res.Counts.Clocks, K("clock")); Assert.True(K("category") >= 3); Assert.True(K("artist") >= 5);
            Assert.NotNull(Db.Scalar(c, "SELECT snapshot FROM import_keys WHERE station_id = @s AND entity = 'song' LIMIT 1", new { s = res.StationId }));
            Assert.All(Rule.ListFromJson(Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId })!.Rules),
                r => Assert.True(r.Raw["origin"]?.GetValue<string>() == "natural-music-import" || r.Id == "x"));   // every imported rule carries the tag
        }
    }

    [Fact]
    public void Deleting_a_station_deletes_its_marker_and_keys()
    {
        var (env, res, _, _) = Imported(); using (env)
        {
            using (var c = env.Db.Open()) { Db.Execute(c, "DELETE FROM schedule_logs WHERE station_id = @s", new { s = res.StationId }); Db.Execute(c, "DELETE FROM clock_positions WHERE clock_id IN (SELECT id FROM clocks WHERE station_id = @s)", new { s = res.StationId }); Db.Execute(c, "DELETE FROM clocks WHERE station_id = @s", new { s = res.StationId }); Db.Execute(c, "DELETE FROM week_grids WHERE station_id = @s", new { s = res.StationId }); }
            new StationService(env.Db).DeleteStation(res.StationId);
            using var c2 = env.Db.Open();
            Assert.Equal(0, Db.ScalarLong(c2, "SELECT COUNT(*) FROM import_keys WHERE station_id = @s", new { s = res.StationId }));
            Assert.Equal(0, Db.ScalarLong(c2, "SELECT COUNT(*) FROM import_sources WHERE station_id = @s", new { s = res.StationId }));
        }
    }

    // ── what an update does ──

    [Fact]
    public void A_newer_backup_adds_what_is_new_and_changes_what_the_app_has_not_touched()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            using (var c = env.Db.Open()) Db.Execute(c, "UPDATE songs SET file_path = @p WHERE id = @id", new { p = @"C:\music\dq.wav", id = dq.Id });
            var prev = imp.PreviewUpdate(Newer(), target, new NatMusUpdateOptions());
            Assert.Equal(1, prev.SongsAdded); Assert.Equal(1, prev.CategoriesAdded); Assert.Equal(1, prev.ArtistsAdded);
            Assert.True(prev.HasMarker);
            Assert.Equal(1, prev.FieldChanges["intro"]); Assert.Equal(1, prev.FieldChanges["album"]); Assert.Equal(1, prev.FieldChanges["length"]);
            Assert.Equal(1, prev.SongsNotInBackup); Assert.Contains("PARKED", prev.NotInBackup);
            Assert.Contains(prev.Examples, e => e.Contains("DANCING QUEEN: intro 12000 -> 20000"));
            Assert.Equal(2, prev.PlaysToAdd);

            var r = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.Equal(prev.SongsAdded, r.SongsAdded); Assert.Equal(prev.SongsChanged, r.SongsChanged); Assert.Equal(prev.PlaysToAdd, r.PlaysToAdd);
            var after = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Assert.Equal(20000, after.IntroDurationMs); Assert.Equal("ARRIVAL", after.Album);
            Assert.Equal(@"C:\music\dq.wav", after.FilePath);                                             // never touched
            Assert.Equal(12, after.PlayCountTotal);                                                       // the larger of the app's and Natural Music's
            var rocket = ByTitle(env, res.GroupId, "ROCKET MAN");
            Assert.Equal("M000040", rocket.CutId); Assert.Equal("", rocket.FilePath); Assert.Equal(10000, rocket.IntroDurationMs); Assert.True(rocket.IsActive);
            using var c2 = env.Db.Open();
            Assert.Equal(1, Db.ScalarLong(c2, "SELECT COUNT(*) FROM categories WHERE group_id = @g AND name = 'Light Current'", new { g = res.GroupId }));
            Assert.Equal(1, Db.ScalarLong(c2, "SELECT COUNT(*) FROM artists WHERE group_id = @g AND name = 'ELTON JOHN'", new { g = res.GroupId }));
            Assert.NotNull(imp.GetMarker(res.StationId)!.LastUpdatedAt);
        }
    }

    [Fact]
    public void A_field_the_user_changed_in_the_app_is_kept_and_counted()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            using (var c = env.Db.Open()) Db.Execute(c, "UPDATE songs SET intro_duration_ms = 9999, album = 'Mine' WHERE id = @id", new { id = dq.Id });   // the user (or the intro detector) set these
            var r = imp.Update(Newer(), target, new NatMusUpdateOptions());
            var after = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Assert.Equal(9999, after.IntroDurationMs); Assert.Equal("Mine", after.Album);                 // kept
            Assert.Equal(1, r.FieldsKept["intro"]); Assert.Equal(1, r.FieldsKept["album"]); Assert.Equal(1, r.SongsKeptChangedInApp);
            Assert.False(r.FieldChanges.ContainsKey("intro"));
            Assert.Equal(216000, ByTitle(env, res.GroupId, "DANCING QUEEN").DurationMs);                   // untouched fields are untouched
            // and it stays kept on the next update: the snapshot is what the backup said, not what the app has
            Assert.Equal(9999, ByTitle(env, res.GroupId, "DANCING QUEEN").IntroDurationMs);
            imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.Equal(9999, ByTitle(env, res.GroupId, "DANCING QUEEN").IntroDurationMs);
        }
    }

    [Fact]
    public void Running_the_same_backup_again_changes_nothing()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var before = Snapshot(env.Db);
            var same = imp.Update(NatMusImporterTests.Synth(), target, new NatMusUpdateOptions());          // the backup it was imported from
            Assert.False(same.AnyChange); Assert.Equal(0, same.KeysRecorded);
            SameData(before, Snapshot(env.Db), "the same backup applied to the station it made");
            var first = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.True(first.AnyChange);
            var afterFirst = Snapshot(env.Db);
            var second = imp.Update(Newer(), target, new NatMusUpdateOptions { ReimportClocks = true, ReimportRules = true });
            Assert.False(second.AnyChange || second.ClocksReplaced || second.RulesReplaced); Assert.True(second.ClocksSame); Assert.True(second.RulesSame);
            Assert.Equal(0, second.PlaysToAdd);
            SameData(afterFirst, Snapshot(env.Db), "the second run of the same newer backup");
        }
    }

    [Fact]
    public void Plays_are_added_once_after_the_newest_recorded_and_never_twice_for_one_airing()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var song = ByTitle(env, res.GroupId, "DANCING QUEEN");
            using (var c = env.Db.Open())   // the as-played reconcile recorded this airing 60 seconds before the backup's time
                Db.Execute(c, "INSERT INTO air_extras (id, station_id, song_id, played_at, source, created_at) VALUES (@i, @s, @song, @at, 'as-played', @now)",
                    new { i = Guid.NewGuid().ToString(), s = res.StationId, song = song.Id, at = new DateTime(2024, 11, 20, 9, 59, 30), now = DateTime.UtcNow });
            var r = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.Equal(1, r.PlaysToAdd); Assert.True(r.PlaysSkipped >= 1);                                 // song 40's play only: the other is the same airing
            using var c2 = env.Db.Open();
            Assert.Equal(1, Db.ScalarLong(c2, "SELECT COUNT(*) FROM air_extras WHERE station_id = @s AND played_at >= '2024-11-20'", new { s = res.StationId }) - 1);
            Assert.Equal(0, imp.Update(Newer(), target, new NatMusUpdateOptions()).PlaysToAdd);
            Assert.Equal(0, imp.Update(Newer(), target, new NatMusUpdateOptions { HistoryDays = 0 }).PlaysToAdd);
        }
    }

    [Fact]
    public void Songs_missing_from_the_newer_backup_are_kept_or_switched_off_when_asked()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var hand = new Song { GroupId = res.GroupId, Title = "Made by hand", ArtistId = ByTitle(env, res.GroupId, "WATERLOO").ArtistId, CategoryId = ByTitle(env, res.GroupId, "WATERLOO").CategoryId };
            using (var c = env.Db.Open()) Db.Insert(c, hand);
            using (var c = env.Db.Open()) Db.Execute(c, "UPDATE songs SET is_active = 1 WHERE group_id = @g AND title = 'PARKED'", new { g = res.GroupId });
            var keep = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.Equal(1, keep.SongsNotInBackup); Assert.Equal(0, keep.SongsSwitchedOff);
            Assert.True(ByTitle(env, res.GroupId, "PARKED").IsActive);
            var off = imp.Update(Newer(), target, new NatMusUpdateOptions { SwitchOffMissing = true });
            Assert.Equal(1, off.SongsSwitchedOff);
            Assert.False(ByTitle(env, res.GroupId, "PARKED").IsActive);
            Assert.True(ByTitle(env, res.GroupId, "Made by hand").IsActive);                                   // a song the backup never had is nobody's business
            using var c2 = env.Db.Open();
            Assert.Equal(1, Db.ScalarLong(c2, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'PARKED'", new { g = res.GroupId }));   // never deleted
        }
    }

    // ── clocks, grids and rules ──

    [Fact]
    public void Clocks_and_rules_are_left_alone_unless_asked_and_a_hand_made_rule_survives()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var hand = new JsonObject { ["id"] = "rule_123", ["type"] = "keyword_sep", ["minutes"] = 20, ["enabled"] = true, ["is_hard"] = false, ["priority"] = 50, ["label"] = "mine" };
            using (var c = env.Db.Open())
            {
                var sr = Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId })!;
                sr.Rules!.Add(hand); Db.Update(c, sr);
            }
            var newer = Newer();
            Row(newer, "Clocks", "EventID", "6")["MinSec"] = "31:00";                                         // a clock changed
            newer.Table("Rules").Single(r => r.S("RuleType") == "Artist" && r.S("RuleSet") == "1")["NeverViolate"] = "1:30";                                // a rule changed
            var before = Snapshot(env.Db);
            var plain = imp.Update(newer, target, new NatMusUpdateOptions());
            Assert.False(plain.ClocksReplaced); Assert.False(plain.RulesReplaced);
            using (var c = env.Db.Open())
            {
                Assert.Equal(1800, Db.ScalarLong(c, "SELECT MAX(p.offset_seconds) FROM clock_positions p JOIN clocks k ON k.id = p.clock_id WHERE k.station_id = @s AND k.name LIKE 'Test Clock%'", new { s = res.StationId }));
                var rules = Rule.ListFromJson(Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId })!.Rules);
                Assert.Equal(66, rules.Single(r => r.Type == "artist_sep").Minutes);
            }
            var done = imp.Update(newer, target, new NatMusUpdateOptions { ReimportClocks = true, ReimportRules = true });
            Assert.True(done.ClocksReplaced); Assert.True(done.RulesReplaced); Assert.Equal(1, done.RulesKept);
            using var c2 = env.Db.Open();
            Assert.Equal(1860, Db.ScalarLong(c2, "SELECT MAX(p.offset_seconds) FROM clock_positions p JOIN clocks k ON k.id = p.clock_id WHERE k.station_id = @s AND k.name LIKE 'Test Clock%'", new { s = res.StationId }));
            var after = Rule.ListFromJson(Db.QueryOne<StationRules>(c2, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId })!.Rules);
            Assert.Equal(90, after.Single(r => r.Type == "artist_sep").Minutes);
            Assert.Contains(after, r => r.Id == "rule_123" && r.Label == "mine");                              // hand-made: kept
            Assert.Single(after, r => r.Type == "title_sep");                                                  // and nothing doubled
            Assert.True(Db.ScalarLong(c2, "SELECT COUNT(*) FROM week_grids WHERE station_id = @s", new { s = res.StationId }) >= 2);
            var grids = Db.Query<WeekGrid>(c2, "SELECT * FROM week_grids WHERE station_id = @s", new { s = res.StationId });
            var clockIds = Db.Query<Clock>(c2, "SELECT * FROM clocks WHERE station_id = @s", new { s = res.StationId }).Select(x => x.Id).ToHashSet();
            Assert.All(grids.SelectMany(g => g.Slots).Where(x => x is not null), x => Assert.Contains(x!, clockIds));   // the grids point at the new clocks
        }
    }

    // ── stations imported before there were markers ──

    [Fact]
    public void A_station_from_before_the_markers_is_matched_by_cut_id_then_artist_and_title_and_fills_blanks_only()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            using (var c = env.Db.Open())
            {
                Db.Execute(c, "DELETE FROM import_keys WHERE station_id = @s", new { s = res.StationId });
                Db.Execute(c, "DELETE FROM import_sources WHERE station_id = @s", new { s = res.StationId });
                Db.Execute(c, "UPDATE songs SET cut_id = '' WHERE group_id = @g AND title = 'BELIEVE'", new { g = res.GroupId });     // no cut id: matched by artist and title
                Db.Execute(c, "UPDATE songs SET album = '' WHERE group_id = @g AND title = 'DANCING QUEEN'", new { g = res.GroupId });
            }
            Assert.Null(imp.GetMarker(res.StationId));
            var songsBefore = Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g", res.GroupId);
            var prev = imp.PreviewUpdate(Newer(), target, new NatMusUpdateOptions());
            Assert.False(prev.HasMarker);
            Assert.Equal(0, prev.MatchedByKey); Assert.True(prev.MatchedByCutId >= 6); Assert.True(prev.MatchedByTitle >= 1);
            var r = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.Equal(songsBefore + 1, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g", res.GroupId));   // matched, not copied
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Assert.Equal("ARRIVAL", dq.Album);                                                                   // it was empty: filled
            Assert.Equal(12000, dq.IntroDurationMs);                                                             // had a value and there is no record of who set it: kept
            Assert.Equal("M000003", ByTitle(env, res.GroupId, "BELIEVE").CutId);                                  // blank: filled
            Assert.Equal(1, r.FieldsKept["intro"]);
            Assert.Equal(1, r.SongsNotInBackup);                                                                  // found through the importer's note
            Assert.NotNull(imp.GetMarker(res.StationId));                                                         // and from now on it has keys
            using var c2 = env.Db.Open();
            Assert.True(Db.ScalarLong(c2, "SELECT COUNT(*) FROM import_keys WHERE station_id = @s AND entity = 'song'", new { s = res.StationId }) >= 9);
            var again = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.False(again.AnyChange); Assert.True(again.HasMarker);
        }
    }

    private static long Count(TestEnv env, string sql, string g) { using var c = env.Db.Open(); return Db.ScalarLong(c, sql, new { g }); }

    // ── isolation, failure, refusal, license ──

    [Fact]
    public void Other_stations_and_groups_are_not_touched()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var cat = env.Cat("MUS"); var art = env.Artist("Someone"); env.Song(cat, art, "Mine");
            env.Clock(new[] { ("music", (Category?)cat, 0) });
            var other = new NatMusImporter(env.Db).Import(NatMusImporterTests.Synth("OTH"), env.T, new NatMusOptions());   // a second imported station, in its own group
            var before = Snapshot(env.Db);
            imp.Update(Newer(), target, new NatMusUpdateOptions { ReimportClocks = true, ReimportRules = true, SwitchOffMissing = true });
            var after = Snapshot(env.Db);
            foreach (var (t, rows) in before)   // every old row that does not belong to the updated station's data is still there, byte for byte
            {
                var mine = rows.Where(r => r.Contains(res.GroupId) || r.Contains(res.StationId)).ToHashSet();
                Assert.True(rows.Except(mine).ToHashSet().IsSubsetOf(after[t]), $"a row of {t} that is not the updated station's changed");
            }
            Assert.Equal(1, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'ROCKET MAN'", res.GroupId));
            Assert.Equal(0, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'ROCKET MAN'", other.GroupId));
            Assert.Equal(0, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'ROCKET MAN'", env.T.GroupId));
        }
    }

    [Fact]
    public void A_failure_or_a_cancel_leaves_the_station_exactly_as_it_was()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var before = Snapshot(env.Db);
            var failing = new NatMusImporter(env.Db) { Checkpoint = p => { if (p == "update") throw new InvalidOperationException("forced"); } };
            Assert.Throws<InvalidOperationException>(() => failing.Update(Newer(), target, new NatMusUpdateOptions { ReimportClocks = true, ReimportRules = true, SwitchOffMissing = true }));
            SameData(before, Snapshot(env.Db), "a failed update");
            using var cts = new CancellationTokenSource(); cts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => imp.Update(Newer(), target, new NatMusUpdateOptions(), null, cts.Token));
            SameData(before, Snapshot(env.Db), "a cancelled update");
            SameData(before, Snapshot(env.Db), "(preview)");
            imp.PreviewUpdate(Newer(), target, new NatMusUpdateOptions { ReimportClocks = true, ReimportRules = true });
            SameData(before, Snapshot(env.Db), "a preview");
        }
    }

    [Fact]
    public void A_station_that_is_not_in_the_group_being_worked_on_is_refused()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var before = Snapshot(env.Db);
            var wrongGroup = new Tenant(res.StationId, res.StationName, env.T.GroupId);                // the right station named under another group
            Assert.Contains("not in the group", Assert.Throws<DomainException>(() => imp.Update(Newer(), wrongGroup, new NatMusUpdateOptions())).Message);
            Assert.Throws<DomainException>(() => imp.Update(Newer(), new Tenant("nope", "Nope", res.GroupId), new NatMusUpdateOptions()));
            Assert.Throws<DomainException>(() => imp.PreviewUpdate(Newer(), new Tenant(env.T.StationId, "x", res.GroupId), new NatMusUpdateOptions()));
            SameData(before, Snapshot(env.Db), "a refused update");
        }
    }

    [Fact]
    public void An_unlicensed_station_can_be_updated_but_still_cannot_be_scheduled()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Assert.False(res.Licensed);
            var r = imp.Update(Newer(), target, new NatMusUpdateOptions());
            Assert.True(r.AnyChange);
            Assert.False(StationService.IsStationLicensed(env.Db, res.StationId));
            Assert.Throws<DomainException>(() => StationService.RequireLicensed(env.Db, res.StationId));
        }
    }

    [Fact]
    public void A_station_in_a_shared_library_updates_only_what_it_imported()
    {
        var (env, res, target, imp) = Imported(ownLibrary: false); using (env)
        {
            var mine = env.Song(env.Cat("MUS"), env.Artist("Someone"), "Not from Natural Music");
            var r = imp.Update(Newer(), target, new NatMusUpdateOptions { SwitchOffMissing = true });
            Assert.Equal(1, r.SongsAdded);
            Assert.True(env.GetSong(mine.Id).IsActive);                                            // the group's own songs are not "missing from the backup"
            Assert.Equal(1, r.SongsNotInBackup);                                                   // only PARKED, through the station's keys
        }
    }

    // ── the real backup ──

    [Fact]
    public void The_real_backup_as_old_and_a_modified_copy_as_newer_gives_a_sensible_preview()
    {
        const string zip = @"C:\Users\craig\Downloads\WRBI BACKUP 102824.zip";
        if (!File.Exists(zip) || !NatMusFileSource.IsAvailable()) return;
        MemoryNatMusSource old;
        try
        {
            using var src = NatMusFileSource.Open(zip);
            src.Prepare(NatMusTables.Library.Append(NatMusTables.History).ToList(), 90, default);
            old = Clone(src); var newer = Clone(src);
            // a newer backup: 10 intros changed, 5 songs added, 3 removed, a later week of plays
            var songs = (List<NatMusRow>)newer.Table("Songs");
            foreach (var r in songs.Where(r => r.S("Intro").Length > 0 && r.S("Category") == "I").Take(10)) r["Intro"] = (int.Parse(r.S("Intro")) + 3).ToString();
            foreach (var r in songs.Where(r => r.S("Category") == "J").Take(5).ToList())
            { var copy = new NatMusRow(); foreach (var kv in r) copy[kv.Key] = kv.Value; copy["SongID"] = "NEW" + r.S("SongID"); copy["Title"] = r.S("Title") + " (NEW)"; copy["Source"] = "N" + r.S("SongID"); songs.Add(copy); }
            foreach (var r in songs.Where(r => r.S("Category") == "K").Take(3).ToList()) songs.Remove(r);
            var hist = (List<NatMusRow>)newer.Table("History"); var last = hist.Max(h => DateTime.Parse(h.S("HistDateTime")));
            int n = 0; foreach (var r in songs.Where(r => r.S("Category") == "J").Take(40)) { var h = new NatMusRow(); h["HistID"] = "x" + n; h["HistDateTime"] = last.AddHours(1 + n++).ToString("s"); h["HistSongID"] = r.S("SongID"); hist.Add(h); }
            using var env = new TestEnv();
            var imp = new NatMusImporter(env.Db);
            var res = imp.Import(old, env.T, new NatMusOptions());
            var target = new Tenant(res.StationId, res.StationName, res.GroupId);
            var prev = imp.PreviewUpdate(newer, target, new NatMusUpdateOptions());
            Assert.Equal(5, prev.SongsAdded); Assert.Equal(10, prev.FieldChanges["intro"]); Assert.Equal(3, prev.SongsNotInBackup);
            Assert.Equal(40, prev.PlaysToAdd); Assert.True(prev.SongsAdded + prev.SongsChanged > 0);
            Assert.Equal(res.Counts.Songs - 3, prev.MatchedByKey);
            var r2 = imp.Update(newer, target, new NatMusUpdateOptions());
            var again = imp.Update(newer, target, new NatMusUpdateOptions());
            Assert.False(again.AnyChange);
        }
        catch (NatMusException e) when (e.Message.Contains("32-bit Jet")) { }
    }

    private static MemoryNatMusSource Clone(INatMusSource s)
    {
        var m = new MemoryNatMusSource { SourceName = "real.zip" };
        foreach (var t in NatMusTables.Library.Append(NatMusTables.History))
            foreach (var r in s.Table(t)) m.Add(t, r.Select(kv => (kv.Key, kv.Value)).ToArray());
        return m;
    }
}
