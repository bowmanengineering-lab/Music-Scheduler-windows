using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>The fixes from the review of the update mode.</summary>
public class NatMusUpdateRound6Tests
{
    private static MemoryNatMusSource Backup(string call = "TEST", string date = "2024-10-27T11:52:24", Action<MemoryNatMusSource>? tweak = null)
    {
        var s = NatMusImporterTests.Synth(call);
        ((List<NatMusRow>)s.Table("StationSetUp"))[0]["LastBackUpDate"] = date;
        tweak?.Invoke(s);
        return s;
    }

    private static NatMusRow SongRow(MemoryNatMusSource s, string id) => s.Table("Songs").Single(r => r.S("SongID") == id);

    private static (TestEnv Env, NatMusResult Res, Tenant Target, NatMusImporter Imp) Imported(MemoryNatMusSource? src = null)
    {
        var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        var res = imp.Import(src ?? Backup(), env.T, new NatMusOptions());
        return (env, res, new Tenant(res.StationId, res.StationName, res.GroupId), imp);
    }

    private static Song ByTitle(TestEnv env, string group, string title) { using var c = env.Db.Open(); return Db.QueryOne<Song>(c, "SELECT * FROM songs WHERE group_id = @g AND title = @t", new { g = group, t = title })!; }
    private static long Count(TestEnv env, string sql, object? args = null) { using var c = env.Db.Open(); return Db.ScalarLong(c, sql, args); }
    private static void Sql(TestEnv env, string sql, object? args = null) { using var c = env.Db.Open(); Db.Execute(c, sql, args); }
    private static void Legacy(TestEnv env, string stationId) { Sql(env, "DELETE FROM import_keys WHERE station_id = @s", new { s = stationId }); Sql(env, "DELETE FROM import_sources WHERE station_id = @s", new { s = stationId }); }

    private static Dictionary<string, HashSet<string>> Snapshot(Db db)
    {
        using var c = db.Open();
        var snap = new Dictionary<string, HashSet<string>>();
        foreach (var t in Db.Rows(c, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'").Select(r => r[0]!.ToString()!))
            snap[t] = Db.Rows(c, $"SELECT * FROM {t}").Select(r => string.Join("\u001f", r.Select(v => v?.ToString() ?? "\u0000"))).ToHashSet();
        return snap;
    }

    // ── 1: which backup is it ──

    [Fact]
    public void A_backup_of_another_station_is_refused_unless_it_is_meant_and_an_older_one_is_warned_about()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var other = Backup("OTHER");
            var ex = Assert.Throws<DomainException>(() => imp.PreviewUpdate(other, target, new NatMusUpdateOptions()));
            Assert.Contains("OTHER", ex.Message); Assert.Contains("TEST", ex.Message);                      // both names are shown
            var before = Snapshot(env.Db);
            Assert.Throws<DomainException>(() => imp.Update(other, target, new NatMusUpdateOptions()));
            foreach (var (t, rows) in before) Assert.True(rows.SetEquals(Snapshot(env.Db)[t]), t);
            Assert.NotNull(imp.PreviewUpdate(Backup("test"), target, new NatMusUpdateOptions()));            // the case does not matter
            var forced = imp.PreviewUpdate(other, target, new NatMusUpdateOptions { AllowDifferentStation = true });
            Assert.Contains(forced.Warnings, w => w.Contains("different station"));

            var older = imp.PreviewUpdate(Backup(date: "2024-01-05T00:00:00"), target, new NatMusUpdateOptions());
            Assert.True(older.OlderBackup); Assert.Contains("OLDER", older.Summary()); Assert.Contains(older.Warnings, w => w.Contains("older than"));
            Assert.False(imp.PreviewUpdate(Backup(date: "2025-01-05T00:00:00"), target, new NatMusUpdateOptions()).OlderBackup);
        }
    }

    [Fact]
    public void The_preview_of_a_station_with_no_record_says_which_backup_it_is_and_what_the_first_update_does()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Legacy(env, res.StationId);
            var p = imp.PreviewUpdate(Backup("ANY", "2024-12-01T00:00:00"), target, new NatMusUpdateOptions());   // with no marker there is nothing to compare the station call with
            Assert.False(p.HasMarker); Assert.True(p.Legacy);
            var text = p.Summary();
            Assert.Contains("Backup: station ANY, dated 2024-12-01", text);
            Assert.Contains("only fills fields that are blank and records what it imported", text);
        }
    }

    // ── 2: a record-less update never touches flags or deliberate zeros ──

    [Fact]
    public void With_no_record_a_song_you_switched_off_stays_off_and_deliberate_zeros_stay()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Legacy(env, res.StationId);
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Sql(env, "UPDATE songs SET is_active = 0, energy = 0, release_year = 0 WHERE id = @id", new { id = dq.Id });
            Sql(env, "UPDATE categories SET rest_period_minutes = 0, scheduling_order = 0, is_active = 0 WHERE group_id = @g AND short_code = 'B'", new { g = res.GroupId });
            var newer = Backup(tweak: s => { SongRow(s, "1")["Year"] = "1977"; });
            var r = imp.Update(newer, target, new NatMusUpdateOptions());
            var after = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Assert.False(after.IsActive); Assert.Equal(0, after.Energy);                                  // flag and a deliberate zero: not touched
            Assert.Equal(1977, after.ReleaseYear);                                                        // a year of 0 is empty: filled
            using var c = env.Db.Open();
            var b = Db.QueryOne<Category>(c, "SELECT * FROM categories WHERE group_id = @g AND short_code = 'B'", new { g = res.GroupId })!;
            Assert.False(b.IsActive); Assert.Equal(0, b.RestPeriodMinutes); Assert.Equal(0, b.SchedulingOrder);
            Assert.False(r.FieldChanges.ContainsKey("active"));
        }
    }

    // ── 3: matching ──

    [Fact]
    public void A_cut_id_alone_does_not_match_and_junk_cut_ids_and_empty_titles_never_do()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Legacy(env, res.StationId);
            // a hand-made song that happens to carry the cut number of a song only the newer backup has, and another with a junk cut number
            var art = ByTitle(env, res.GroupId, "WATERLOO").ArtistId; var cat = ByTitle(env, res.GroupId, "WATERLOO").CategoryId;
            using (var c = env.Db.Open())
            {
                Db.Insert(c, new Song { GroupId = res.GroupId, Title = "Totally different", ArtistId = art, CategoryId = cat, CutId = "M000040" });
                Db.Insert(c, new Song { GroupId = res.GroupId, Title = "Junk one", ArtistId = art, CategoryId = cat, CutId = "xxxxxxx" });
                Db.Insert(c, new Song { GroupId = res.GroupId, Title = "!!!", ArtistId = art, CategoryId = cat });
            }
            var newer = Backup(tweak: s =>
            {
                s.Add("Artists", ("ArtistID", "6"), ("Artist", "ELTON JOHN"));
                s.Add("Songs", ("SongID", "40"), ("Title", "ROCKET MAN"), ("Artist1ID", "6"), ("Artist2ID", "0"), ("Category", "A"), ("Source", "M000040"), ("Length", "04:41"));
                s.Add("Songs", ("SongID", "41"), ("Title", "ANOTHER"), ("Artist1ID", "6"), ("Artist2ID", "0"), ("Category", "A"), ("Source", "xxxxxxx"), ("Length", "03:00"));
                s.Add("Songs", ("SongID", "42"), ("Title", "?!?"), ("Artist1ID", "1"), ("Artist2ID", "0"), ("Category", "A"), ("Source", ""), ("Length", "03:00"));
            });
            var r = imp.Update(newer, target, new NatMusUpdateOptions());
            Assert.Equal(3, r.SongsAdded);                                                                // none of the three took over a hand-made song
            Assert.Equal("Totally different", ByTitle(env, res.GroupId, "Totally different").Title);
            Assert.Equal(1, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'ROCKET MAN'", new { g = res.GroupId }));
            Assert.Equal("", ByTitle(env, res.GroupId, "ROCKET MAN").CutId);                               // the number is taken by the other song, so the new one goes without
        }
    }

    [Fact]
    public void A_song_with_a_key_is_never_taken_by_the_fallback_and_equal_candidates_are_taken_in_order()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Sql(env, "UPDATE songs SET cut_id = 'SHARED1' WHERE id = @id", new { id = dq.Id });          // a keyed song now carries a cut number the newer backup gives to a new song
            var newer = Backup(tweak: s => s.Add("Songs", ("SongID", "50"), ("Title", "DANCING QUEEN"), ("Artist1ID", "1"), ("Artist2ID", "0"), ("Category", "A"), ("Source", "SHARED1"), ("Length", "03:36")));
            var r = imp.Update(newer, target, new NatMusUpdateOptions());
            Assert.Equal(1, r.SongsAdded);                                                                // the keyed song belongs to song 1; song 50 is a new song
            Assert.Equal(2, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'DANCING QUEEN'", new { g = res.GroupId }));
        }
        var (env2, res2, target2, imp2) = Imported(); using (env2)
        {
            Legacy(env2, res2.StationId);
            // two local songs equal as artist and title: the first one made takes the match, the second is left for the next plan song
            var w = ByTitle(env2, res2.GroupId, "WATERLOO");
            Sql(env2, "UPDATE songs SET cut_id = '' WHERE group_id = @g", new { g = res2.GroupId });
            using (var c = env2.Db.Open()) Db.Insert(c, new Song { GroupId = res2.GroupId, Title = "WATERLOO", ArtistId = w.ArtistId, CategoryId = w.CategoryId });
            var newer = Backup(tweak: s => s.Add("Songs", ("SongID", "51"), ("Title", "WATERLOO"), ("Artist1ID", "1"), ("Artist2ID", "0"), ("Category", "B"), ("Source", ""), ("Length", "03:30")));
            var r = imp2.Update(newer, target2, new NatMusUpdateOptions());
            Assert.Equal(0, r.SongsAdded);                                                                // both plan songs found a local one
            Assert.True(r.MatchedByTitle >= 2);
        }
    }

    // ── 4: switching off is careful ──

    [Fact]
    public void Only_songs_this_import_made_and_nobody_else_uses_are_switched_off()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var newer = () => Backup(tweak: s => ((List<NatMusRow>)s.Table("Songs")).Remove(SongRow(s, "8")));    // PARKED is gone from the newer backup
            var parked = ByTitle(env, res.GroupId, "PARKED");
            Sql(env, "UPDATE songs SET is_active = 1 WHERE id = @id", new { id = parked.Id });
            var opts = new NatMusUpdateOptions { SwitchOffMissing = true };
            // matched later rather than made by the import: not switched off
            Sql(env, "UPDATE import_keys SET origin = 'match' WHERE local_id = @id AND entity = 'song'", new { id = parked.Id });
            var r1 = imp.Update(newer(), target, opts);
            Assert.Equal(0, r1.SongsSwitchedOff); Assert.Contains(r1.SwitchOffSkipped, x => x.Contains("PARKED") && x.Contains("matched"));
            Sql(env, "UPDATE import_keys SET origin = 'import' WHERE local_id = @id AND entity = 'song'", new { id = parked.Id });
            // in a schedule from today on
            var log = new ScheduleLog { StationId = res.StationId, StationName = "x", ScheduleDate = DateOnly.FromDateTime(DateTime.Today).AddDays(1) };
            using (var c = env.Db.Open()) { Db.Insert(c, log); Db.Insert(c, new ScheduleEntry { LogId = log.Id, Position = 1, Hour = 1, SongId = parked.Id, ScheduledTime = DateTime.Today.AddDays(1) }); }
            var r2 = imp.Update(newer(), target, opts);
            Assert.Equal(0, r2.SongsSwitchedOff); Assert.Contains(r2.SwitchOffSkipped, x => x.Contains("schedule"));
            Sql(env, "DELETE FROM schedule_entries WHERE log_id = @l", new { l = log.Id }); Sql(env, "DELETE FROM schedule_logs WHERE id = @l", new { l = log.Id });
            // another station plays it
            var other = env.OtherStation("Other", "OTH");
            Sql(env, "INSERT INTO air_extras (id, station_id, song_id, played_at, source, created_at) VALUES ('x1', @s, @song, '2020-01-01 00:00:00.000000', 'manual', '2020-01-01 00:00:00.000000')", new { s = other.StationId, song = parked.Id });
            var r3 = imp.Update(newer(), target, opts);
            Assert.Equal(0, r3.SongsSwitchedOff); Assert.Contains(r3.SwitchOffSkipped, x => x.Contains("another station"));
            Sql(env, "DELETE FROM air_extras WHERE id = 'x1'");
            var r4 = imp.Update(newer(), target, opts);
            Assert.Equal(1, r4.SongsSwitchedOff); Assert.False(ByTitle(env, res.GroupId, "PARKED").IsActive);
        }
    }

    // ── 5: deleted in the app stays deleted ──

    [Fact]
    public void A_song_deleted_in_the_app_is_not_brought_back()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var believe = ByTitle(env, res.GroupId, "BELIEVE");
            Sql(env, "DELETE FROM songs WHERE id = @id", new { id = believe.Id });
            var before = Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g", new { g = res.GroupId });
            var prev = imp.PreviewUpdate(Backup(), target, new NatMusUpdateOptions());
            Assert.Equal(1, prev.SongsDeletedInApp); Assert.Contains("BELIEVE", prev.DeletedInApp); Assert.Equal(0, prev.SongsAdded);
            Assert.Contains("deleted in the app, not restored", prev.Summary());
            var r = imp.Update(Backup(), target, new NatMusUpdateOptions());
            Assert.Equal(before, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g", new { g = res.GroupId }));
            Assert.Equal(0, Count(env, "SELECT COUNT(*) FROM songs WHERE group_id = @g AND title = 'BELIEVE'", new { g = res.GroupId }));
            Assert.False(r.AnyChange);
        }
    }

    // ── 6: rules ──

    private static List<JsonObject> StoredRules(TestEnv env, string stationId)
    {
        using var c = env.Db.Open();
        return Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = stationId })!.Rules!.OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone()).ToList();
    }

    private static void SaveRules(TestEnv env, string stationId, IEnumerable<JsonObject> rules)
    {
        using var c = env.Db.Open();
        var sr = Db.QueryOne<StationRules>(c, "SELECT * FROM station_rules WHERE station_id = @s", new { s = stationId })!;
        sr.Rules = new JsonArray(rules.Select(r => (JsonNode)r).ToArray()); Db.Update(c, sr);
    }

    [Fact]
    public void Imported_rules_changed_in_the_app_are_kept_and_the_rest_are_replaced_in_place()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var rules = StoredRules(env, res.StationId);
            var hand1 = new JsonObject { ["id"] = "rule_1", ["type"] = "keyword_sep", ["minutes"] = 20, ["enabled"] = true, ["is_hard"] = false, ["priority"] = 1, ["label"] = "mine first" };
            var hand2 = new JsonObject { ["id"] = "rule_2", ["type"] = "keyword_sep", ["minutes"] = 30, ["enabled"] = true, ["is_hard"] = false, ["priority"] = 99, ["label"] = "mine last" };
            var ordered = new List<JsonObject> { hand1 }; ordered.AddRange(rules); ordered.Add(hand2);
            var artist = ordered.Single(r => r["type"]!.GetValue<string>() == "artist_sep");
            artist["minutes"] = 99;                                                                         // edited in the app
            foreach (var r in ordered) r["priority"] = ordered.IndexOf(r) + 1;                              // as the Rules page renumbers on save
            SaveRules(env, res.StationId, ordered);
            var newer = Backup(tweak: s => { s.Table("Rules").Single(r => r.S("RuleType") == "Prior Day" && r.S("RuleSet") == "1")["NeverViolate"] = "00:50"; s.Table("Rules").Single(r => r.S("RuleType") == "Artist" && r.S("RuleSet") == "1")["NeverViolate"] = "1:30"; });
            var ru = imp.Update(newer, target, new NatMusUpdateOptions { ReimportRules = true });
            var after = StoredRules(env, res.StationId);
            Assert.Equal("rule_1", after.First()["id"]!.GetValue<string>()); Assert.Equal("rule_2", after.Last()["id"]!.GetValue<string>());   // the hand-made ones keep their places
            Assert.Equal(99, after.Single(x => x["type"]!.GetValue<string>() == "artist_sep")["minutes"]!.GetValue<int>());                      // edited: kept
            Assert.Contains(ru.RulesKeptEdited, x => x.Contains("changed in the app"));
            var yw = after.Where(x => x["type"]!.GetValue<string>() == "yesterday_window" && x["is_hard"]!.GetValue<bool>()).ToList();
            Assert.Equal(50, Assert.Single(yw)["minutes"]!.GetValue<int>());                                // untouched: replaced
            Assert.Equal(ordered.FindIndex(x => x["type"]!.GetValue<string>() == "yesterday_window" && x["is_hard"]!.GetValue<bool>()), after.IndexOf(yw[0]));   // in the same place
            Assert.Equal(1, after.Count(x => x["type"]!.GetValue<string>() == "artist_sep"));
            // and the same backup again changes nothing
            var snap = Snapshot(env.Db);
            Assert.False(imp.Update(newer, target, new NatMusUpdateOptions { ReimportRules = true }).RulesReplaced);
            foreach (var (t, rows) in snap) Assert.True(rows.SetEquals(Snapshot(env.Db)[t]), t);
        }
    }

    [Fact]
    public void Only_nm_ids_mark_an_untagged_rule_as_imported_the_default_separation_ids_do_not()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var rules = StoredRules(env, res.StationId);
            foreach (var r in rules) r.Remove("origin");
            SaveRules(env, res.StationId, rules);
            Sql(env, "DELETE FROM import_keys WHERE station_id = @s AND entity = 'rule'", new { s = res.StationId });      // as an import from before the tag and the records left it
            var newer = Backup(tweak: s => s.Table("Rules").Single(r => r.S("RuleType") == "Prior Day" && r.S("RuleSet") == "1")["NeverViolate"] = "00:50");
            imp.Update(newer, target, new NatMusUpdateOptions { ReimportRules = true });
            var after = StoredRules(env, res.StationId);
            Assert.Equal(2, after.Count(x => x["type"]!.GetValue<string>() == "artist_sep"));              // the untagged one is the user's as far as anyone can tell: kept, and the new one added
            Assert.Equal(1, after.Count(x => x["type"]!.GetValue<string>() == "yesterday_window" && x["is_hard"]!.GetValue<bool>()));
            Assert.Equal(50, after.Single(x => x["type"]!.GetValue<string>() == "yesterday_window" && x["is_hard"]!.GetValue<bool>())["minutes"]!.GetValue<int>());   // the nm_ rule was replaced
        }
    }

    // ── 7: clocks ──

    [Fact]
    public void Only_unchanged_imported_clocks_are_replaced_in_place_and_the_entries_that_lose_their_link_are_counted()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Clock c1, c2;
            using (var c = env.Db.Open())
            {
                var clocks = ClockService.LoadClocks(c, res.StationId);
                c1 = clocks.Single(x => x.Name.StartsWith("Test Clock")); c2 = clocks.Single(x => x.Name == "C2");
                c1.Rules = new JsonArray(new JsonObject { ["id"] = "r", ["type"] = "keyword_sep", ["minutes"] = 5 }); Db.Update(c, c1);            // clock-level rules the user set
                Db.Insert(c, new ClockPosition { ClockId = c2.Id, OrderIndex = 9, PositionType = "news", OffsetSeconds = 1000 });                   // C2 edited in the app
                var log = new ScheduleLog { StationId = res.StationId, StationName = "x", ScheduleDate = new DateOnly(2030, 1, 1), ClockId = c1.Id };
                Db.Insert(c, log); Db.Insert(c, new ScheduleEntry { LogId = log.Id, Position = 1, Hour = 1, ClockPositionId = c1.Positions[1].Id });
                Db.Insert(c, new Clock { StationId = res.StationId, Name = "Mine" });                                                                   // a clock made by hand
            }
            var newer = Backup(tweak: s => { s.Table("Clocks").Single(r => r.S("ClockID") == "C1" && r.S("EventID") == "6")["MinSec"] = "31:00"; s.Table("Clocks").Single(r => r.S("ClockID") == "C2")["MinSec"] = "06:00"; });
            var prev = imp.PreviewUpdate(newer, target, new NatMusUpdateOptions { ReimportClocks = true });
            Assert.True(prev.ClocksReplaced); Assert.Equal(1, prev.LogEntriesUnlinked); Assert.Contains("1 existing log entries lose their clock link", prev.Summary());
            Assert.Contains(prev.ClocksKept, x => x.StartsWith("C2") && x.Contains("changed in the app"));
            var r = imp.Update(newer, target, new NatMusUpdateOptions { ReimportClocks = true });
            using var c2db = env.Db.Open();
            var after = ClockService.LoadClocks(c2db, res.StationId);
            var a1 = after.Single(x => x.Id == c1.Id);                                                       // same clock, same id
            Assert.Equal(1860, a1.Positions.Max(p => p.OffsetSeconds));
            Assert.NotNull(a1.Rules); Assert.Equal(1, a1.Rules!.Count);                                      // its own rules are kept
            Assert.Equal(c2.Positions.Count + 1, after.Single(x => x.Id == c2.Id).Positions.Count);          // the edited clock is as the user left it
            Assert.Contains(after, x => x.Name == "Mine");
            Assert.Null(Db.Scalar(c2db, "SELECT clock_position_id FROM schedule_entries WHERE log_id IN (SELECT id FROM schedule_logs WHERE station_id = @s)", new { s = res.StationId }));
            // the same newer backup again: the clocks that were replaced are now the backup's, the edited one still kept, nothing more to do
            var again = imp.Update(newer, target, new NatMusUpdateOptions { ReimportClocks = true });
            Assert.False(again.ClocksReplaced);
        }
    }

    // ── 8: plays ──

    [Fact]
    public void A_play_a_reconciled_log_already_has_is_not_added_again_and_the_window_can_be_the_watermark_alone()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            using (var c = env.Db.Open())   // a reconciled log entry: it aired at 10:00:40 on 2024-11-20
            {
                var log = new ScheduleLog { StationId = res.StationId, StationName = "x", ScheduleDate = new DateOnly(2024, 11, 20) };
                Db.Insert(c, log);
                Db.Insert(c, new ScheduleEntry { LogId = log.Id, Position = 1, Hour = 10, SongId = dq.Id, ScheduledTime = new DateTime(2024, 11, 20, 10, 5, 0), PlayedAt = new DateTime(2024, 11, 20, 10, 0, 40), AirStatus = "played" });
            }
            var newer = Backup(tweak: s =>
            {
                s.Add("History", ("HistID", "a"), ("HistDateTime", "2024-11-20T10:00:00"), ("HistSongID", "1"));        // 40 seconds from the reconciled airing: the same airing
                s.Add("History", ("HistID", "b"), ("HistDateTime", "2024-11-22T10:00:00"), ("HistSongID", "1"));        // a new one
                s.Add("History", ("HistID", "f"), ("HistDateTime", "2999-01-01T00:00:00"), ("HistSongID", "1"));        // a typo of a date
            });
            var r = imp.Update(newer, target, new NatMusUpdateOptions { HistoryDays = 0 });                          // no window: everything after the newest recorded play
            Assert.Equal(1, r.PlaysToAdd);
            Assert.Contains(r.Warnings, w => w.Contains("impossible date"));
            using var c2 = env.Db.Open();
            Assert.Equal(0, Db.ScalarLong(c2, "SELECT COUNT(*) FROM air_extras WHERE station_id = @s AND played_at >= '2900-01-01'", new { s = res.StationId }));
            Assert.Equal(0, imp.Update(newer, target, new NatMusUpdateOptions { HistoryDays = 0 }).PlaysToAdd);
        }
    }

    [Fact]
    public void With_no_play_recorded_and_no_window_nothing_is_added_and_a_larger_play_count_is_never_reduced()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Sql(env, "DELETE FROM air_extras WHERE station_id = @s", new { s = res.StationId });
            var dq = ByTitle(env, res.GroupId, "DANCING QUEEN");
            Sql(env, "UPDATE songs SET play_count_total = 500 WHERE id = @id", new { id = dq.Id });
            var newer = Backup(tweak: s => s.Add("History", ("HistID", "b"), ("HistDateTime", "2024-11-22T10:00:00"), ("HistSongID", "1")));
            Assert.Equal(0, imp.Update(newer, target, new NatMusUpdateOptions { HistoryDays = 0 }).PlaysToAdd);
            Assert.Equal(3, imp.Update(newer, target, new NatMusUpdateOptions { HistoryDays = 30 }).PlaysToAdd);   // the three plays of the 30 days before the newest one (2024-11-22)
            Assert.Equal(500, ByTitle(env, res.GroupId, "DANCING QUEEN").PlayCountTotal);
        }
    }

    // ── 9: a busy database ──

    [Fact]
    public void A_busy_database_is_reported_plainly()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            imp.BusyTimeoutMs = 200;
            using var holder = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = env.Db.Path, Pooling = false }.ToString());
            holder.Open();
            using (var cmd = holder.CreateCommand()) { cmd.CommandText = "BEGIN IMMEDIATE"; cmd.ExecuteNonQuery(); }   // someone else is writing
            var ex = Assert.Throws<DomainException>(() => imp.PreviewUpdate(Backup(), target, new NatMusUpdateOptions()));
            Assert.Contains("busy", ex.Message);
            using (var cmd = holder.CreateCommand()) { cmd.CommandText = "ROLLBACK"; cmd.ExecuteNonQuery(); }
            Assert.NotNull(imp.PreviewUpdate(Backup(), target, new NatMusUpdateOptions()));                            // and it works once they are done
        }
    }

    // ── 10: links to local ids ──

    [Fact]
    public void Links_of_a_new_artist_point_at_the_library_s_own_ids()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            var newer = Backup(tweak: s =>
            {
                s.Add("Artists", ("ArtistID", "6"), ("Artist", "ELTON JOHN"));
                s.Add("Songs", ("SongID", "60"), ("Title", "ROCKET MAN"), ("Artist1ID", "6"), ("Artist2ID", "0"), ("AlsoProtect1ID", "SU"), ("Category", "A"), ("Source", "M000060"), ("Length", "04:41"));   // all of Elton's songs are in the Sugarland group
            });
            imp.Update(newer, target, new NatMusUpdateOptions());
            using var c = env.Db.Open();
            var arts = Db.Query<Artist>(c, "SELECT * FROM artists WHERE group_id = @g", new { g = res.GroupId });
            var ids = arts.Select(a => a.Id).ToHashSet();
            Assert.All(arts.SelectMany(a => a.LinkedArtistIds), id => Assert.Contains(id, ids));                   // no id of the plan is left in a link
            var elton = arts.Single(a => a.Name == "ELTON JOHN"); var sugar = arts.Single(a => a.Name == "SUGARLAND");
            Assert.Contains(sugar.Id, elton.LinkedArtistIds); Assert.Contains(elton.Id, sugar.LinkedArtistIds);
        }
    }

    // ── 11: legacy categories by name ──

    [Fact]
    public void A_category_you_gave_another_code_is_still_found_by_its_name()
    {
        var (env, res, target, imp) = Imported(); using (env)
        {
            Legacy(env, res.StationId);
            Sql(env, "UPDATE categories SET short_code = 'Z9' WHERE group_id = @g AND short_code = 'A'", new { g = res.GroupId });
            var catsBefore = Count(env, "SELECT COUNT(*) FROM categories WHERE group_id = @g", new { g = res.GroupId });
            var r = imp.Update(Backup(), target, new NatMusUpdateOptions());
            Assert.Equal(0, r.CategoriesAdded);
            Assert.Equal(catsBefore, Count(env, "SELECT COUNT(*) FROM categories WHERE group_id = @g", new { g = res.GroupId }));
        }
    }
}
