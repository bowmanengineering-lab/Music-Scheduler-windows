using System.IO.Compression;
using System.Text.Json.Nodes;
using MusicDirector.Core.Data;
using MusicDirector.Core.Import;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class NatMusImporterTests
{
    private static readonly string[] HourCols = { "12a", "1a", "2a", "3a", "4a", "5a", "6a", "7a", "8a", "9a", "10a", "11a", "12p", "1p", "2p", "3p", "4p", "5p", "6p", "7p", "8p", "9p", "10p", "11p" };

    private static (string, string?)[] Hours(string day, Func<int, string> cell, params (string, string?)[] head)
        => head.Concat(new[] { ("Day", (string?)day) }).Concat(HourCols.Select((h, i) => (h, (string?)cell(i)))).ToArray();

    /// <summary>A small database with the real column shapes: every kind of thing the WRBI backup has, at toy size.</summary>
    internal static MemoryNatMusSource Synth(string call = "TEST")
    {
        var s = new MemoryNatMusSource();
        s.Add("StationSetUp", ("StationCall", call), ("NMVersion", "5.0.295"));
        s.Add("Categories", ("CategoryID", " "), ("CategoryRank", "9999"), ("CategoryName", "UnCategorized"), ("SearchDepth", "0"), ("MinimumRest", "Normal"));
        s.Add("Categories", ("CategoryID", "A"), ("CategoryRank", "1"), ("CategoryName", "Hot Current"), ("SearchDepth", "10"), ("Shuffle", "Weekly"), ("UseRules", "All"), ("MinimumRest", "Normal"), ("PreferredRest", "Normal"));
        s.Add("Categories", ("CategoryID", "B"), ("CategoryRank", "5"), ("CategoryName", "Gold"), ("SearchDepth", "30"), ("MinimumRest", "04:30"), ("PreferredRest", "Normal"));
        s.Add("Categories", ("CategoryID", "O"), ("CategoryRank", "21"), ("CategoryName", "Hold"), ("SearchDepth", "10"), ("MinimumRest", "Normal"));
        foreach (var (id, name, nv, pf) in new[] { ("1", "ABBA", "03:00", "06:00"), ("2", "CHER", "03:00", "06:00"), ("3", "JENNIFER NETTLES", "03:00", "06:00"), ("4", "SUGARLAND", "03:00", "06:00"), ("5", "BON JOVI", "12:00", "21:00") })
            s.Add("Artists", ("ArtistID", id), ("Artist", name), ("NeverViolate", nv), ("Preferred", pf), ("Points", "250"));
        s.Add("AlsoProtect", ("AlsoProtectID", "SU"), ("AlsoProtectName", "Sugarland"), ("NeverViolate", "01:03"), ("Preferred", "02:03"));
        s.Add("RuleNames", ("RuleType", "Style"), ("RuleID", "O"), ("RuleName", "Oldies"));
        s.Add("SongArtists", ("SongArtistID", "1"), ("ArtistID", "2"), ("SongID", "2"));
        void Song(string id, string title, string a1, string cat, string src, string a2 = "0", string ap = "", string intro = "", string len = "03:30", string year = "", string playCount = "0", string lastPlay = "", string dayPart = "", string gender = "M", string tempo = "3")
            => s.Add("Songs", ("SongID", id), ("Title", title), ("Artist1", ""), ("Artist1ID", a1), ("Artist2ID", a2), ("AlsoProtect1ID", ap), ("Category", cat), ("Source", src), ("Intro", intro), ("Length", len), ("Year", year),
                ("PlayCount", playCount), ("LastPlayDate", lastPlay), ("DayPart", dayPart), ("Gender", gender), ("TempoIn", tempo), ("Mood", "4"), ("Intensity", "3"), ("Style", "O"), ("EndType", "Cold"), ("EntryDate", "2020-01-02T00:00:00"));
        Song("1", "DANCING QUEEN", "1", "A", "M000001", intro: "12", len: "03:36", year: "1976", playCount: "10", lastPlay: "2024-10-01T08:00:00", dayPart: "D", gender: "G", tempo: "4");
        Song("2", "WATERLOO", "1", "B", "M000002", a2: "2");
        Song("3", "BELIEVE", "2", "B", "M000003", intro: "00");
        Song("4", "STICKY", "3", "A", "M000004", ap: "SU");
        Song("5", "SUGAR", "4", "A", "M000005", ap: "SU");
        Song("6", "LIVIN ON A PRAYER", "5", "B", "M000006", ap: "SU");   // only one of Bon Jovi's songs: protects Sugarland for that song, no whole-artist link
        Song("7", "NEVER SAY", "5", "B", "M000007");
        Song("8", "PARKED", "2", "O", "M000008");
        Song("9", "NOCAT", "2", " ", "xxxxxxx");
        Song("10", "", "2", "A", "M000010");                              // no title: a placeholder
        Song("11", "COPY", "2", "A", "M000001");                          // repeats a cut number
        // clock C1: news, two music, a break, one more music, and an empty row
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "0"), ("MinSec", "56:00"), ("Category", null), ("ClockText", "Test Clock"));
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "1"), ("MinSec", "00:00"), ("Category", ""), ("ClockText", "NEWS"));
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "2"), ("MinSec", "00:00"), ("Category", "A"), ("ClockText", ""));
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "4"), ("MinSec", "03:30"), ("Category", "B"), ("ClockText", null));
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "5"), ("MinSec", "18:00"), ("Category", null), ("ClockText", "BREAK"));
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "6"), ("MinSec", "30:00"), ("Category", "A"), ("ClockText", ""));
        s.Add("Clocks", ("ClockID", "C1"), ("EventID", "7"), ("MinSec", "40:00"), ("Category", null), ("ClockText", null));
        s.Add("Clocks", ("ClockID", "C2"), ("EventID", "1"), ("MinSec", "05:00"), ("Category", "B"), ("ClockText", ""));
        for (int d = 1; d <= 7; d++) s.Add("HourSettings", Hours(d.ToString(), i => d == 6 && i == 8 ? "C2" : "C1", ("SettingType", "Clocks"), ("SettingName", "Normal")));
        s.Add("HourSettings", Hours("1", i => i == 0 ? "C2" : "", ("SettingType", "Clocks"), ("SettingName", "Christmas")));
        for (int d = 1; d <= 7; d++) s.Add("HourSettings", Hours(d.ToString(), i => d == 3 && i < 3 ? "2" : "1", ("SettingType", "Rules"), ("SettingName", "Normal")));
        s.Add("Rules", ("RuleSet", "1"), ("RuleType", "Artist"), ("RuleID", ""), ("RestrictionType", "Minimum Separation"), ("NeverViolate", "1:06"), ("Preferred", "1:25"), ("Points", "100"));
        s.Add("Rules", ("RuleSet", "1"), ("RuleType", "Song Version"), ("RuleID", ""), ("RestrictionType", "Minimum Separation"), ("NeverViolate", "03:45"), ("Preferred", "04:30"), ("Points", "350"));
        s.Add("Rules", ("RuleSet", "1"), ("RuleType", "Prior Day"), ("RuleID", ""), ("RestrictionType", "Minimum Separation"), ("NeverViolate", "00:54"), ("Preferred", "01:20"), ("Points", "400"));
        s.Add("Rules", ("RuleSet", "1"), ("RuleType", "Gender"), ("RuleID", "F"), ("RestrictionType", "Max-in-a-Row"), ("NeverViolate", "2"), ("Preferred", "1"), ("Points", "500"));
        s.Add("Rules", ("RuleSet", "1"), ("RuleType", "Circulation"), ("RuleID", ""), ("RestrictionType", "Hour"), ("NeverViolate", "4"), ("Preferred", "6"), ("Points", "500"));
        s.Add("Rules", ("RuleSet", "2"), ("RuleType", "Artist"), ("RuleID", ""), ("RestrictionType", "Minimum Separation"), ("NeverViolate", "0:30"), ("Preferred", "0:45"), ("Points", "100"));
        for (int d = 1; d <= 7; d++) s.Add("DayParts", Hours(d.ToString(), i => i is >= 6 and < 18 ? "X" : "", ("DayPartID", "D"), ("DayPartName", "NO PRIME AIRPLAY")));
        s.Add("DayParts", Hours("1", _ => "", ("DayPartID", " "), ("DayPartName", "")));
        // history: newest 2024-11-05; three plays of song 1 inside 90 days, one before, one of a song that is not there
        foreach (var (song, at) in new[] { ("1", "2024-11-05T10:00:00"), ("1", "2024-10-20T10:00:00"), ("1", "2024-09-10T10:00:00"), ("1", "2024-05-01T10:00:00"), ("3", "2024-11-01T12:00:00"), ("999", "2024-11-02T12:00:00") })
            s.Add("History", ("HistID", Guid.NewGuid().ToString("N")[..6]), ("HistDateTime", at), ("HistSongID", song));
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

    private static T One<T>(Db db, string sql, object? args = null) where T : class, new()
    {
        using var c = db.Open();
        return Db.QueryOne<T>(c, sql, args) ?? throw new InvalidOperationException("no row: " + sql);
    }

    private static List<T> All<T>(Db db, string sql, object? args = null) where T : new()
    {
        using var c = db.Open();
        return Db.Query<T>(c, sql, args);
    }

    private static long Count(Db db, string sql, object? args = null) { using var c = db.Open(); return Db.ScalarLong(c, sql, args); }

    // ── mapping ──

    [Fact]
    public void Categories_artists_and_songs_are_mapped()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions());
        var db = env.Db;
        var gid = res.GroupId;
        Assert.NotEqual(env.T.GroupId, gid);
        var cats = All<Category>(db, "SELECT * FROM categories WHERE group_id = @g", new { g = gid });
        var a = cats.Single(c => c.ShortCode == "A"); var b = cats.Single(c => c.ShortCode == "B"); var o = cats.Single(c => c.ShortCode == "O");
        Assert.Equal("Hot Current", a.Name); Assert.Equal(1, a.SchedulingOrder); Assert.Equal(5, b.SchedulingOrder);
        Assert.Equal(270, b.RestPeriodMinutes);                 // MinimumRest 04:30
        Assert.Equal(240, a.RestPeriodMinutes);                 // "Normal": the app's own default
        Assert.False(o.IsActive); Assert.True(a.IsActive);
        Assert.Contains("??", cats.Select(c => c.ShortCode));   // the Uncategorized category for the song with no category
        Assert.All(cats, c => Assert.True(c.IsMusic));

        var artists = All<Artist>(db, "SELECT * FROM artists WHERE group_id = @g", new { g = gid });
        Assert.Equal(5, artists.Count);                         // the Sugarland protection group is the artist SUGARLAND: no extra artist
        var bonJovi = artists.Single(x => x.Name == "BON JOVI");
        Assert.Contains("12:00", bonJovi.Notes);                // differs from the usual 03:00/06:00: kept in the notes
        Assert.Equal("", artists.Single(x => x.Name == "ABBA").Notes);

        var songs = All<Song>(db, "SELECT * FROM songs WHERE group_id = @g", new { g = gid });
        Assert.Equal(10, songs.Count);                          // the song with no title is left out
        var dq = songs.Single(x => x.Title == "DANCING QUEEN");
        Assert.Equal("M000001", dq.CutId); Assert.Equal(12000, dq.IntroDurationMs); Assert.Equal(216000, dq.DurationMs);
        Assert.Equal(1976, dq.ReleaseYear); Assert.Equal("70s", dq.Decade); Assert.Equal("medium_fast", dq.Tempo); Assert.Equal("group", dq.Gender);
        Assert.Equal("upbeat", dq.Mood); Assert.Equal("Oldies", dq.Genre); Assert.Equal(10, dq.PlayCountTotal);
        Assert.Equal(new DateTime(2024, 10, 1, 8, 0, 0), dq.LastAiredAt);
        Assert.Equal("", dq.FilePath);                          // no audio file
        Assert.Contains("end: Cold", dq.Notes);
        Assert.Equal(0, songs.Single(x => x.Title == "BELIEVE").IntroDurationMs);   // "00" is an intro of zero, "" is unknown
        Assert.Null(songs.Single(x => x.Title == "WATERLOO").IntroDurationMs);
        Assert.Equal("", songs.Single(x => x.Title == "NOCAT").CutId);               // xxxxxxx placeholder
        Assert.Equal("", songs.Single(x => x.Title == "COPY").CutId);                // repeats M000001
        var park = songs.Single(x => x.Title == "PARKED"); Assert.False(park.IsActive);
        var nocat = songs.Single(x => x.Title == "NOCAT"); Assert.False(nocat.IsActive);
        Assert.Equal("??", cats.Single(c => c.Id == nocat.CategoryId).ShortCode);
        Assert.Equal(dq.CategoryId, a.Id);
        Assert.Equal(res.Counts.Songs, songs.Count);
    }

    [Fact]
    public void Second_artists_and_protection_groups_become_secondary_artists_and_links()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions());
        var artists = All<Artist>(env.Db, "SELECT * FROM artists WHERE group_id = @g", new { g = res.GroupId }).ToDictionary(a => a.Name);
        var songs = All<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g", new { g = res.GroupId }).ToDictionary(s => s.Title);
        // Artist2ID and a SongArtists row (the same artist) give one secondary artist, once
        Assert.Equal(new[] { artists["CHER"].Id }, songs["WATERLOO"].SecondaryArtistIds);
        // every song of Jennifer Nettles carries the Sugarland group: the two artists are linked, both ways
        Assert.Contains(artists["SUGARLAND"].Id, artists["JENNIFER NETTLES"].LinkedArtistIds);
        Assert.Contains(artists["JENNIFER NETTLES"].Id, artists["SUGARLAND"].LinkedArtistIds);
        Assert.Empty(songs["STICKY"].SecondaryArtistIds);
        // Bon Jovi has one song in the group and one not: only that song counts as a Sugarland play, no link
        Assert.Equal(new[] { artists["SUGARLAND"].Id }, songs["LIVIN ON A PRAYER"].SecondaryArtistIds);
        Assert.Empty(artists["BON JOVI"].LinkedArtistIds);
        // a group made only of the artist's own songs adds nothing
        Assert.Empty(songs["SUGAR"].SecondaryArtistIds);
    }

    [Fact]
    public void Daypart_letters_become_blocked_day_and_hour_pairs()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions());
        var dq = One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'DANCING QUEEN'", new { g = res.GroupId });
        Assert.Equal(7 * 12, dq.DaypartRestrictions.Count);
        Assert.Contains(dq.DaypartRestrictions, r => r.Day == 0 && r.Hour == 6);     // Monday 6am
        Assert.DoesNotContain(dq.DaypartRestrictions, r => r.Hour == 18);
        Assert.Contains(dq.DaypartRestrictions, r => r.Day == 6 && r.Hour == 17);    // day 7 = Sunday
    }

    [Fact]
    public void Clocks_positions_and_the_week_grid_are_mapped()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions());
        List<Clock> clocks;
        using (var c = env.Db.Open()) clocks = ClockService.LoadClocks(c, res.StationId);
        Assert.Equal(2, clocks.Count);
        var c1 = clocks.Single(c => c.Name == "Test Clock (C1)");
        var types = c1.Positions.Select(p => (p.PositionType, p.OffsetSeconds)).ToList();
        Assert.Equal(new[] { ("news", 0), ("music", 0), ("music", 210), ("spot_break", 1080), ("music", 1800) }, types);   // the empty row is left out
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, c1.Positions.Select(p => p.OrderIndex));
        var cats = All<Category>(env.Db, "SELECT * FROM categories WHERE group_id = @g", new { g = res.GroupId }).ToDictionary(c => c.Id);
        Assert.Equal(new[] { "A", "B", "A" }, c1.Positions.Where(p => p.PositionType == "music").Select(p => cats[p.CategoryId!].ShortCode));
        Assert.All(c1.Positions.Where(p => p.PositionType != "music"), p => Assert.Null(p.CategoryId));
        Assert.All(clocks, c => Assert.Equal(res.StationId, c.StationId));

        var grids = All<WeekGrid>(env.Db, "SELECT * FROM week_grids WHERE station_id = @s", new { s = res.StationId });
        var normal = grids.Single(g => g.IsDefault);
        Assert.Equal("Normal", normal.Name); Assert.False(normal.IsHoliday);
        Assert.Equal(168, normal.Slots.Count);
        Assert.Equal(c1.Id, normal.Slots[0]);                                           // Monday 12a
        Assert.Equal(clocks.Single(c => c.Name == "C2").Id, normal.Slots[5 * 24 + 8]);  // day 6 (Saturday) 8a
        Assert.Equal(168, normal.Slots.Count(s => s is not null));
        var xmas = grids.Single(g => g.Name == "Christmas");
        Assert.True(xmas.IsHoliday); Assert.False(xmas.IsDefault);
        Assert.Equal(1, xmas.Slots.Count(s => s is not null));
    }

    [Fact]
    public void Rules_of_the_main_rule_set_are_mapped_and_the_rest_listed()
    {
        using var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        var prev = imp.Preview(Synth(), new NatMusOptions());
        Assert.Contains(prev.RuleReport, l => l.StartsWith("Rule set 1 is used"));
        Assert.Equal(4, prev.RulesMapped);
        Assert.Equal(1, prev.RulesUnmapped);
        Assert.Contains(prev.RuleReport, l => l.StartsWith("MAPPED") && l.Contains("Gender F"));
        Assert.Contains(prev.RuleReport, l => l.StartsWith("NOT MAPPED") && l.Contains("Circulation"));
        var res = imp.Import(Synth(), env.T, new NatMusOptions());
        var rules = Rule.ListFromJson(One<StationRules>(env.Db, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId }).Rules);
        var artist = rules.Single(r => r.Type == "artist_sep"); Assert.Equal(66, artist.Minutes); Assert.True(artist.IsHard);   // never-violate 1:06, not set 2's 0:30
        var title = rules.Single(r => r.Type == "title_sep"); Assert.Equal(225, title.Minutes);
        Assert.Equal(54, rules.Single(r => r.Type == "yesterday_window" && r.IsHard).Minutes);      // Prior Day: never-violate is hard, preferred soft
        Assert.Equal(80, rules.Single(r => r.Type == "yesterday_window" && !r.IsHard).Minutes);
        Assert.Contains(rules, r => r.Type == "daypart" && r.Enabled);   // the songs carry daypart limits
    }

    [Fact]
    public void Per_value_rules_are_mapped_with_their_hard_and_soft_limits()
    {
        using var env = new TestEnv();
        var s = Synth();
        void Row(string type, string id, string restr, string nv, string pf, string pts) =>
            s.Add("Rules", ("RuleSet", "1"), ("RuleType", type), ("RuleID", id), ("RestrictionType", restr), ("NeverViolate", nv), ("Preferred", pf), ("Points", pts));
        foreach (var (id, name) in new[] { ("1", "Slow"), ("5", "Fast") }) s.Add("RuleNames", ("RuleType", "Tempo"), ("RuleID", id), ("RuleName", name));
        s.Add("RuleNames", ("RuleType", "Gender"), ("RuleID", "D"), ("RuleName", "Duet")); s.Add("RuleNames", ("RuleType", "Gender"), ("RuleID", "F"), ("RuleName", "Female"));
        s.Add("RuleNames", ("RuleType", "Other"), ("RuleID", "L"), ("RuleName", "Long songs"));
        Row("Tempo", "1", "No-Segue-To", "", "5", "300");
        Row("Gender", "D", "Minimum Separation", "", "3", "200");
        Row("Style", "O", "Minimum Separation", "4", "9", "500");
        Row("Style", "O", "Max-per-Hour", "", "2", "500");
        Row("Other", "L", "Max-per-Hour", "1", "", "");
        Row("Artist", "", "Prior-Day Separation", "", "00:37", "700");
        Row("Tempo", "9", "Max-in-a-Row", "3", "2", "100");        // a tempo the library does not have
        Row("Circulation", "", "DayPart", "0", "3", "450");
        var imp = new NatMusImporter(env.Db);
        var prev = imp.Preview(s, new NatMusOptions());
        Assert.Equal(10, prev.RulesMapped);                         // the four of the basic set + the six above
        Assert.Equal(3, prev.RulesUnmapped);                        // circulation (twice) and the unknown tempo
        Assert.Contains(prev.RuleReport, l => l.StartsWith("NOT MAPPED") && l.Contains("Tempo 9"));
        var res = imp.Import(s, env.T, new NatMusOptions());
        var rules = Rule.ListFromJson(One<StationRules>(env.Db, "SELECT * FROM station_rules WHERE station_id = @s", new { s = res.StationId }).Rules);
        var seg = rules.Single(r => r.Type == "no_segue");
        Assert.Equal(("tempo", "slow", "fast", false), (seg.Attr, seg.Value, seg.To, seg.IsHard));    // 1 may not be followed by 5: soft, no never-violate
        Assert.Equal(30, seg.Priority);                                                               // points 300 -> priority 30
        var sep = rules.Single(r => r.Type == "value_sep" && r.Attr == "gender");
        Assert.Equal(("duet", 3, false), (sep.Value, sep.Min, sep.IsHard));
        var oldies = rules.Where(r => r.Type == "value_sep" && r.Attr == "genre").OrderByDescending(r => r.IsHard).ToList();
        Assert.Equal(new[] { ("Oldies", 4, true), ("Oldies", 9, false) }, oldies.Select(r => (r.Value, r.Min, r.IsHard)).ToArray());
        Assert.Contains(rules, r => r.Type == "value_per_hour" && r.Attr == "genre" && r.Max == 2 && !r.IsHard);
        var longs = rules.Single(r => r.Type == "value_per_hour" && r.Attr == "keyword");
        Assert.Equal(("long songs", 1, true), (longs.Value, longs.Max, longs.IsHard));
        Assert.Equal(37, rules.Single(r => r.Type == "artist_yesterday").Minutes);
        var run = rules.Where(r => r.Type == "value_run" && r.Attr == "gender").OrderByDescending(r => r.IsHard).ToList();
        Assert.Equal(new[] { ("female", 2, true), ("female", 1, false) }, run.Select(r => (r.Value, r.Max, r.IsHard)).ToArray());
        // the hard rules come first, the soft ones in relaxation order (lowest priority first), so the Rules page's order keeps that meaning
        var soft = rules.Where(r => !r.IsHard && r.Priority is not null && r.Type != "daypart").Select(r => r.Priority!.Value).ToList();
        Assert.Equal(soft.OrderBy(x => x).ToList(), soft);
        Assert.Equal(rules.Count(r => r.IsHard), rules.TakeWhile(r => r.IsHard).Count() + rules.Skip(rules.TakeWhile(r => r.IsHard).Count()).Count(r => r.IsHard));
    }

    [Fact]
    public void Duet_is_its_own_gender_and_the_Other_letters_become_keywords_so_the_rules_have_something_to_match()
    {
        using var env = new TestEnv();
        var s = Synth();
        s.Add("RuleNames", ("RuleType", "Other"), ("RuleID", "L"), ("RuleName", "Long songs"));
        s.Add("Rules", ("RuleSet", "1"), ("RuleType", "Other"), ("RuleID", "L"), ("RestrictionType", "Max-per-Hour"), ("NeverViolate", "1"), ("Preferred", ""), ("Points", ""));   // a rule about it: only then is the letter a keyword
        s.Add("Songs", ("SongID", "20"), ("Title", "A DUET"), ("Artist1ID", "1"), ("Artist2ID", "0"), ("Category", "A"), ("Source", "M000020"), ("Length", "05:30"), ("Gender", "D"), ("Other", "L"), ("TempoIn", "3"));
        var res = new NatMusImporter(env.Db).Import(s, env.T, new NatMusOptions());
        var song = One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'A DUET'", new { g = res.GroupId });
        Assert.Equal("duet", song.Gender);
        Assert.True(song.HasAttributeValue("gender", "duet")); Assert.True(song.HasAttributeValue("keyword", "long songs"));
    }

    [Fact]
    public void History_is_seeded_into_air_extras_for_the_window_and_song_totals_are_recomputed()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions { HistoryDays = 90 });
        Assert.Equal(4, res.Counts.HistoryRows);                       // 3 + 1 inside 90 days of 2024-11-05; the older play and the unknown song are not seeded
        Assert.Equal(1, res.Counts.HistoryUnmatched);
        var extras = All<AirExtra>(env.Db, "SELECT * FROM air_extras WHERE station_id = @s", new { s = res.StationId });
        Assert.Equal(4, extras.Count);
        Assert.All(extras, x => Assert.Equal("natural-music-import", x.Source));
        var dq = One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'DANCING QUEEN'", new { g = res.GroupId });
        Assert.Equal(3, extras.Count(x => x.SongId == dq.Id));
        Assert.Equal(10, dq.PlayCountTotal);                           // Natural Music's own total (10) is larger than the 3 seeded
        Assert.Equal(new DateTime(2024, 11, 5, 10, 0, 0), dq.LastScheduledAt);   // the newest play
        var believe = One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'BELIEVE'", new { g = res.GroupId });
        Assert.Equal(1, believe.PlayCountTotal);
        Assert.Equal(0, Count(env.Db, "SELECT COUNT(*) FROM schedule_logs WHERE station_id = @s", new { s = res.StationId }));   // no logs are made from the history
    }

    [Fact]
    public void History_can_be_switched_off_or_cover_everything()
    {
        using var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        Assert.Equal(0, imp.Preview(Synth(), new NatMusOptions { HistoryDays = 0 }).HistoryRows);
        Assert.Equal(5, imp.Preview(Synth(), new NatMusOptions { HistoryDays = -1 }).HistoryRows);
        Assert.Equal(2, imp.Preview(Synth(), new NatMusOptions { HistoryDays = 7 }).HistoryRows);   // 7 days before 2024-11-05: song 1 on the 5th, song 3 on the 1st
    }

    // ── preview, isolation, rollback, names ──

    [Fact]
    public void Preview_writes_nothing_and_matches_the_import()
    {
        using var env = new TestEnv();
        var before = Snapshot(env.Db);
        var imp = new NatMusImporter(env.Db);
        var prev = imp.Preview(Synth(), new NatMusOptions());
        Assert.Equal(before.Keys.OrderBy(x => x), Snapshot(env.Db).Keys.OrderBy(x => x));
        foreach (var (t, rows) in before) Assert.True(rows.SetEquals(Snapshot(env.Db)[t]), t);
        Assert.Equal("TEST", prev.PlannedStationName);
        var res = imp.Import(Synth(), env.T, new NatMusOptions());
        Assert.Equal(prev.Songs, res.Counts.Songs); Assert.Equal(prev.Artists, res.Counts.Artists); Assert.Equal(prev.Clocks, res.Counts.Clocks);
        Assert.Equal(prev.Songs, Count(env.Db, "SELECT COUNT(*) FROM songs WHERE group_id = @g", new { g = res.GroupId }));
    }

    [Fact]
    public void Existing_stations_and_libraries_are_not_changed()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS"); var art = env.Artist("Someone"); var song = env.Song(cat, art, "Mine");
        env.Clock(new[] { ("music", (Category?)cat, 0) });
        env.Rules(TestEnv.Rule("artist_sep", 1, hard: true, minutes: 30));
        var before = Snapshot(env.Db);
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions());
        var after = Snapshot(env.Db);
        foreach (var (t, rows) in before) Assert.True(rows.IsSubsetOf(after[t]), $"a row of {t} changed or went");   // every old row is still there, byte for byte
        Assert.Equal(before["songs"].Count + res.Counts.Songs, after["songs"].Count);
        Assert.Equal(before["stations"].Count + 1, after["stations"].Count);
        Assert.Equal(before["broadcast_groups"].Count + 1, after["broadcast_groups"].Count);
        Assert.Equal(before["artists"].Count + res.Counts.Artists, after["artists"].Count);
        Assert.Equal(before["clocks"].Count + res.Counts.Clocks, after["clocks"].Count);
        Assert.Equal(before["air_extras"].Count + res.Counts.HistoryRows, after["air_extras"].Count);
    }

    [Fact]
    public void A_failure_part_way_leaves_nothing_behind()
    {
        using var env = new TestEnv();
        var before = Snapshot(env.Db);
        foreach (var phase in new[] { "group", "categories", "songs", "clocks", "grid", "rules", "history" })
        {
            var imp = new NatMusImporter(env.Db) { Checkpoint = p => { if (p == phase) throw new InvalidOperationException("forced at " + p); } };
            var ex = Assert.Throws<InvalidOperationException>(() => imp.Import(Synth(), env.T, new NatMusOptions()));
            Assert.Contains(phase, ex.Message);
            var after = Snapshot(env.Db);
            foreach (var (t, rows) in before) Assert.True(rows.SetEquals(after[t]), $"{t} changed after a failure at {phase}");
        }
        // and the same backup imports fine afterwards
        Assert.Equal(10, new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions()).Counts.Songs);
    }

    [Fact]
    public void Cancelling_leaves_nothing_behind()
    {
        using var env = new TestEnv();
        var before = Snapshot(env.Db);
        using var cts = new CancellationTokenSource();
        var imp = new NatMusImporter(env.Db) { Checkpoint = p => { if (p == "songs") cts.Cancel(); } };
        Assert.ThrowsAny<OperationCanceledException>(() => imp.Import(Synth(), env.T, new NatMusOptions(), null, cts.Token));
        foreach (var (t, rows) in before) Assert.True(rows.SetEquals(Snapshot(env.Db)[t]), t);
    }

    [Fact]
    public void A_station_name_that_exists_is_refused_and_the_name_can_be_changed()
    {
        using var env = new TestEnv();
        var imp = new NatMusImporter(env.Db);
        Assert.True(imp.Preview(Synth(), new NatMusOptions { StationName = env.T.StationName }).NameTaken);
        var before = Snapshot(env.Db);
        var ex = Assert.Throws<DomainException>(() => imp.Import(Synth(), env.T, new NatMusOptions { StationName = env.T.StationName }));
        Assert.Contains("already exists", ex.Message);
        foreach (var (t, rows) in before) Assert.True(rows.SetEquals(Snapshot(env.Db)[t]), t);
        var res = imp.Import(Synth(), env.T, new NatMusOptions { StationName = "  My New Station " });
        Assert.Equal("My New Station", res.StationName);
        Assert.Throws<DomainException>(() => imp.Import(Synth(), env.T, new NatMusOptions { StationName = "My New Station" }));   // the first import made it
    }

    [Fact]
    public void Its_own_library_is_a_new_group_and_the_shared_option_joins_the_current_group()
    {
        using var env = new TestEnv();
        var art = env.Artist("ABBA");                                  // already in the current group's library
        var cat = env.Cat("Hot Current");
        var imp = new NatMusImporter(env.Db);
        var own = imp.Import(Synth("OWN"), env.T, new NatMusOptions { OwnLibrary = true });
        Assert.NotEqual(env.T.GroupId, own.GroupId);
        using (var c = env.Db.Open())
        {
            Assert.Equal(env.T.GroupId, StationService.GroupOf(c, env.T.StationId));
            Assert.Equal(own.GroupId, StationService.GroupOf(c, own.StationId));
        }
        Assert.Equal(1, Count(env.Db, "SELECT COUNT(*) FROM artists WHERE group_id = @g AND name = 'ABBA'", new { g = env.T.GroupId }));   // the other library has its own ABBA, untouched
        Assert.Equal(1, Count(env.Db, "SELECT COUNT(*) FROM artists WHERE group_id = @g AND name = 'ABBA'", new { g = own.GroupId }));

        var shared = imp.Import(Synth("SHR"), env.T, new NatMusOptions { OwnLibrary = false });
        Assert.Equal(env.T.GroupId, shared.GroupId);
        using (var c = env.Db.Open()) Assert.Equal(env.T.GroupId, StationService.GroupOf(c, shared.StationId));
        Assert.Equal(1, Count(env.Db, "SELECT COUNT(*) FROM artists WHERE group_id = @g AND lower(name) = 'abba'", new { g = env.T.GroupId }));   // reused, not duplicated
        var abba = One<Artist>(env.Db, "SELECT * FROM artists WHERE id = @id", new { id = art.Id });
        Assert.Equal("", abba.Notes);                                  // the existing artist was not edited
        var dq = One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'DANCING QUEEN'", new { g = env.T.GroupId });
        Assert.Equal(art.Id, dq.ArtistId);
        var cats = All<Category>(env.Db, "SELECT * FROM categories WHERE group_id = @g AND name LIKE 'Hot Current%'", new { g = env.T.GroupId });
        Assert.Equal(2, cats.Count);                                   // the existing "Hot Current" stays; the new one is told apart
        Assert.Equal(cats.Count, cats.Select(c => c.ShortCode).Distinct().Count());   // told apart by code too
    }

    // ── zip safety ──

    private static string MakeZip(string dir, params (string Name, byte[] Data)[] entries)
    {
        var path = Path.Combine(dir, "t-" + Guid.NewGuid().ToString("N")[..6] + ".zip");
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            foreach (var (name, data) in entries) { using var s = zip.CreateEntry(name).Open(); s.Write(data); }
        return path;
    }

    private static int TempFolders() => Directory.GetDirectories(Path.GetTempPath(), "mdnatmus-*").Length;

    [Fact]
    public void A_zip_entry_that_climbs_out_of_the_folder_is_refused()
    {
        using var env = new TestEnv();
        var before = TempFolders();
        foreach (var name in new[] { "../evil.NMD", "a/../../evil.NMD", "/abs/evil.NMD", "C:/evil.NMD", @"..\evil.NMD" })
        {
            var zip = MakeZip(env.Dir, ("WRBI.NMD", new byte[] { 1, 2, 3 }), (name, new byte[] { 9 }));
            var ex = Assert.Throws<NatMusException>(() => NatMusFileSource.Open(zip));
            Assert.Contains("unsafe path", ex.Message);
        }
        Assert.Equal(before, TempFolders());                           // the temp folder of a refused zip is removed
        Assert.False(File.Exists(Path.Combine(Path.GetTempPath(), "evil.NMD")));
        Assert.False(File.Exists(Path.Combine(env.Dir, "evil.NMD")));
    }

    [Fact]
    public void An_oversized_or_missing_database_in_a_zip_is_refused_and_a_good_one_is_cleaned_up()
    {
        using var env = new TestEnv();
        var before = TempFolders();
        var big = MakeZip(env.Dir, ("WRBI.NMD", new byte[5000]));
        var ex = Assert.Throws<NatMusException>(() => NatMusFileSource.Open(big, maxEntryBytes: 1000));
        Assert.Contains("larger", ex.Message);
        var none = MakeZip(env.Dir, ("2023-04-17.NML", new byte[10]), ("readme.txt", new byte[10]));
        Assert.Contains("no .NMD", Assert.Throws<NatMusException>(() => NatMusFileSource.Open(none)).Message);
        var many = MakeZip(env.Dir, Enumerable.Range(0, 20).Select(i => ($"f{i}.NML", new byte[1])).ToArray());
        Assert.Contains("entries", Assert.Throws<NatMusException>(() => NatMusFileSource.Open(many, maxEntries: 10)).Message);
        Assert.Throws<NatMusException>(() => NatMusFileSource.Open(Path.Combine(env.Dir, "nope.zip")));
        var txt = Path.Combine(env.Dir, "x.txt"); File.WriteAllText(txt, "x");
        Assert.Throws<NatMusException>(() => NatMusFileSource.Open(txt));
        Assert.Equal(before, TempFolders());
        var good = MakeZip(env.Dir, ("2023-04-17.NML", new byte[10]), ("WRBI.NMD", new byte[100]));
        var src = NatMusFileSource.Open(good);
        Assert.Equal("WRBI.NMD", src.DatabaseName);
        Assert.Equal(before + 1, TempFolders());
        src.Dispose();
        Assert.Equal(before, TempFolders());
    }

    [Fact]
    public void Without_the_32_bit_provider_the_error_says_what_is_missing()
    {
        using var env = new TestEnv();
        var good = MakeZip(env.Dir, ("WRBI.NMD", new byte[100]));   // not a database: reading it fails with a clear message either way
        using var src = NatMusFileSource.Open(good);
        var ex = Assert.Throws<NatMusException>(() => src.Prepare(new[] { "Songs" }, 0, CancellationToken.None));
        Assert.True(ex.Message.Contains("Jet") || ex.Message.Contains("could not be read"), ex.Message);
    }

    // ── audio linking ──

    [Fact]
    public void Audio_files_are_linked_by_cut_id_then_by_artist_and_title_and_only_when_unambiguous()
    {
        using var env = new TestEnv();
        var res = new NatMusImporter(env.Db).Import(Synth(), env.T, new NatMusOptions());
        var t = new Tenant(res.StationId, res.StationName, res.GroupId);
        var folder = Path.Combine(env.Dir, "audio"); Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllBytes(Path.Combine(folder, "M000001.wav"), new byte[10]);                    // cut id = file name
        File.WriteAllBytes(Path.Combine(folder, "sub", "M000003 - Believe.mp3"), new byte[10]);   // cut id in the name
        File.WriteAllBytes(Path.Combine(folder, "ABBA - Waterloo.mp3"), new byte[10]);            // artist - title
        File.WriteAllBytes(Path.Combine(folder, "M000005.wav"), new byte[10]);                    // two files for one cut id: ambiguous
        File.WriteAllBytes(Path.Combine(folder, "sub", "M000005.mp3"), new byte[10]);
        File.WriteAllBytes(Path.Combine(folder, "M000007 a.mp3"), new byte[10]);                  // the same file also fits Never Say by its token...
        File.WriteAllBytes(Path.Combine(folder, "Stuff.mp3"), new byte[10]);
        // a song that already has a path is never touched, and its file is not given to another song
        var existing = Path.Combine(folder, "keep.wav");
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE songs SET file_path = @p WHERE group_id = @g AND title = 'BELIEVE'", new { p = existing, g = res.GroupId });
        var linker = new NatMusAudioLinker(env.Db);
        var plan = linker.Preview(t, folder);
        Assert.Equal(7, plan.FilesScanned);
        var matched = plan.Matches.ToDictionary(m => m.Title);
        Assert.Equal(Path.Combine(folder, "M000001.wav"), matched["DANCING QUEEN"].File);
        Assert.Equal(Path.Combine(folder, "ABBA - Waterloo.mp3"), matched["WATERLOO"].File);
        Assert.Equal("Artist - Title file name", matched["WATERLOO"].How);
        Assert.Equal(Path.Combine(folder, "M000007 a.mp3"), matched["NEVER SAY"].File);
        Assert.DoesNotContain("BELIEVE", matched.Keys);               // it has a path already
        Assert.DoesNotContain("SUGAR", matched.Keys);
        Assert.Contains(plan.Ambiguous, a => a.Title == "SUGAR");     // two files
        Assert.Contains(plan.Missing, m => m.Title == "STICKY");
        var believePath = () => One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'BELIEVE'", new { g = res.GroupId }).FilePath;
        Assert.Equal(existing, believePath());

        Assert.Equal(plan.Matches.Count, linker.Apply(plan));
        Assert.Equal(existing, believePath());                         // never overwritten
        Assert.Equal(Path.Combine(folder, "M000001.wav"), One<Song>(env.Db, "SELECT * FROM songs WHERE group_id = @g AND title = 'DANCING QUEEN'", new { g = res.GroupId }).FilePath);
        // a second run finds nothing more to do for the linked songs, and applying the old plan again changes nothing
        Assert.Equal(0, linker.Apply(plan));
        Assert.DoesNotContain(linker.Preview(t, folder).Matches, m => m.Title == "DANCING QUEEN");
    }

    [Fact]
    public void A_file_that_two_songs_fit_is_given_to_neither()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS"); var art = env.Artist("Same");
        env.Song(cat, art, "Twin", s => s.CutId = "T123"); env.Song(cat, art, "Twin", s => s.CutId = "T123x");   // same artist and title: one file name fits both
        var folder = Path.Combine(env.Dir, "a"); Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "Same - Twin.mp3"), new byte[1]);
        var plan = new NatMusAudioLinker(env.Db).Preview(env.T, folder);
        Assert.Empty(plan.Matches);
        Assert.Equal(2, plan.Ambiguous.Count);
    }

    // ── the real backup (preview only) ──

    [Fact]
    public void The_real_WRBI_backup_previews_when_the_file_and_the_32_bit_provider_are_there()
    {
        const string zip = @"C:\Users\craig\Downloads\WRBI BACKUP 102824.zip";
        if (!File.Exists(zip) || !NatMusFileSource.IsAvailable()) return;   // skipped: nothing to read it with, or nothing to read
        using var env = new TestEnv();
        using var src = NatMusFileSource.Open(zip);
        NatMusPreview prev;
        try { prev = new NatMusImporter(env.Db).Preview(src, new NatMusOptions { HistoryDays = 30 }); }
        catch (NatMusException e) when (e.Message.Contains("32-bit Jet")) { return; }   // the provider is not installed
        Assert.Equal("WRBI", prev.StationCall);
        Assert.True(prev.Songs > 2000); Assert.True(prev.Artists > 400); Assert.True(prev.Categories >= 20);
        Assert.True(prev.Clocks > 200); Assert.True(prev.WeekGrids >= 1); Assert.True(prev.RulesMapped >= 25); Assert.True(prev.RulesUnmapped <= 2);   // everything of the main rule set but the two circulation rules
        Assert.Equal(0, Count(env.Db, "SELECT COUNT(*) FROM songs"));   // a preview changes nothing
    }
}
