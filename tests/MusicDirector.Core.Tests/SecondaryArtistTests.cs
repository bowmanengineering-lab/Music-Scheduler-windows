using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Secondary artists on a song (duets, features): the song counts as a play for every artist on it.</summary>
public class SecondaryArtistTests
{
    private static Song Load(TestEnv env, string id)
    {
        using var c = env.Db.Open();
        return Db.Query<Song>(c, "SELECT * FROM songs WHERE id = @i", new { i = id }).Single();
    }

    [Fact]
    public void ADuetCountsAgainstBothArtistsInTheHistory()
    {
        var t0 = new DateTime(2026, 12, 14, 8, 0, 0);
        var duet = new Song { Id = "duet", ArtistId = "kenny", SecondaryArtistIds = new() { "dolly" } };
        var hist = new History(null); hist.Add(t0, 0, duet, "cat");
        Assert.Equal(10, hist.NearestArtist("dolly", "other", t0.AddMinutes(10), 60)!.Value, 3);     // the secondary artist is protected too
        Assert.Equal(10, hist.NearestArtist("kenny", "other", t0.AddMinutes(10), 60)!.Value, 3);
        // a song by either artist, or another duet that shares one of them, is held back
        var dollySolo = new Song { Id = "solo", ArtistId = "dolly" };
        Assert.Equal(10, hist.NearestArtistOf(dollySolo, t0.AddMinutes(10), 60)!.Value, 3);
        var otherDuet = new Song { Id = "d2", ArtistId = "willie", SecondaryArtistIds = new() { "dolly" } };
        Assert.Equal(10, hist.NearestArtistOf(otherDuet, t0.AddMinutes(10), 60)!.Value, 3);
        Assert.Null(hist.NearestArtistOf(new Song { Id = "x", ArtistId = "willie" }, t0.AddMinutes(10), 60));
        Assert.Null(hist.NearestArtistOf(dollySolo, t0.AddMinutes(90), 60));
        // the song itself never blocks itself
        Assert.Null(hist.NearestArtistOf(duet, t0.AddMinutes(10), 60));
    }

    [Fact]
    public void SecondaryArtistsStillGetTheirArtistLinksToo()
    {
        var map = History.ArtistLinkMap(new[] { ("dolly", (IEnumerable<string>)new[] { "dolly-band" }) });
        var t0 = new DateTime(2026, 12, 14, 8, 0, 0);
        var duet = new Song { Id = "duet", ArtistId = "kenny", SecondaryArtistIds = new() { "dolly" } };
        var hist = new History(null, map); hist.Add(t0, 0, duet, "cat");
        Assert.NotNull(hist.NearestArtistOf(new Song { Id = "x", ArtistId = "dolly-band" }, t0.AddMinutes(5), 60));
    }

    private static bool BothPlayedWithinTheHour(bool duet)
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA", 0, 240);
        var kenny = env.Artist("Kenny Rogers"); var dolly = env.Artist("Dolly Parton"); var other = env.Artist("Someone Else");
        var s1 = env.Song(cat, kenny, "Islands in the Stream", s => { if (duet) s.SecondaryArtistIds = new() { dolly.Id }; });
        var s2 = env.Song(cat, dolly, "Jolene");
        env.Song(cat, other, "Other Song");
        env.Rules(TestEnv.Rule("artist_sep", 1, hard: true, minutes: 60), TestEnv.Rule("title_sep", 2, hard: true, minutes: 240));
        var clk = env.Clock(new[] { ("music", (Category?)cat, 0), ("music", cat, 600), ("music", cat, 1200) });
        var hour = TestEnv.Day.ToDateTime(new TimeOnly(8, 0));
        var (log, _) = env.Gen(clk, start: hour, end: hour.AddHours(1));
        var ids = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).Select(e => e.SongId!).ToList();
        return ids.Contains(s1.Id) && ids.Contains(s2.Id);
    }

    [Fact]
    public void AGeneratedLogNeverPlaysTheDuetAndASoloByItsPartnerInsideTheSeparation()
    {
        Assert.True(BothPlayedWithinTheHour(duet: false));    // without the secondary artist nothing stops them back to back
        Assert.False(BothPlayedWithinTheHour(duet: true));    // with it they are kept apart
    }

    [Fact]
    public void SecondaryArtistsAreValidated_Deduplicated_AndSurviveAReload()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var cat = env.Cat("AAA"); var a = env.Artist("A"); var b = env.Artist("B"); var c = env.Artist("C");
        var song = env.Song(cat, a, "Duet");
        var edit = Load(env, song.Id); var original = Load(env, song.Id);
        edit.SecondaryArtistIds = new() { b.Id, b.Id, a.Id, c.Id, "" };            // repeats, the main artist and blanks are dropped
        lib.UpdateSong(env.T, edit, original);
        Assert.Equal(new[] { b.Id, c.Id }, Load(env, song.Id).SecondaryArtistIds);
        var again = Load(env, song.Id); var orig2 = Load(env, song.Id);
        again.SecondaryArtistIds = new() { "no-such-artist" };
        Assert.Throws<DomainException>(() => lib.UpdateSong(env.T, again, orig2));
        Assert.Equal(new[] { b.Id, c.Id }, Load(env, song.Id).SecondaryArtistIds);
    }

    [Fact]
    public void ListLeftUnchangedInAnOpenEditor_DoesNotUndoABulkChangeMadeMeanwhile()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var cat = env.Cat("AAA"); var a = env.Artist("A"); var b = env.Artist("B");
        var song = env.Song(cat, a, "Duet");
        var open = Load(env, song.Id); var original = Load(env, song.Id);                 // editor opened with no secondary artists
        lib.BulkApplyFields(env.T, new[] { song.Id }, new LibraryService.BulkFields { SecondaryArtistNames = new() { "B" } });
        open.Title = "Duet (edited)";                                                       // the editor saves something else
        lib.UpdateSong(env.T, open, original);
        Assert.Equal(new[] { b.Id }, Load(env, song.Id).SecondaryArtistIds);
    }

    [Fact]
    public void DeletingAnArtist_TakesItOffEverySongsSecondaryList()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var cat = env.Cat("AAA"); var a = env.Artist("A"); var b = env.Artist("B");
        var song = env.Song(cat, a, "Duet", s => s.SecondaryArtistIds = new() { b.Id });
        lib.DeleteArtist(env.T, b.Id);                                                      // b has no songs of its own, so it can be deleted
        Assert.Empty(Load(env, song.Id).SecondaryArtistIds);
    }

    [Fact]
    public void BulkEdit_SetsAndClearsSecondaryArtistsByName_AndRefusesUnknownNames()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var cat = env.Cat("AAA"); var a = env.Artist("A"); var b = env.Artist("B"); var c = env.Artist("C");
        var s1 = env.Song(cat, a, "One"); var s2 = env.Song(cat, b, "Two");
        lib.BulkApplyFields(env.T, new[] { s1.Id, s2.Id }, new LibraryService.BulkFields { SecondaryArtistNames = new() { "b", " C " } });
        Assert.Equal(new[] { b.Id, c.Id }, Load(env, s1.Id).SecondaryArtistIds);
        Assert.Equal(new[] { c.Id }, Load(env, s2.Id).SecondaryArtistIds);                  // a song's own artist is never its own secondary
        Assert.Throws<DomainException>(() => lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { SecondaryArtistNames = new() { "Nobody" } }));
        Assert.Equal(new[] { b.Id, c.Id }, Load(env, s1.Id).SecondaryArtistIds);
        lib.BulkApplyFields(env.T, new[] { s1.Id, s2.Id }, new LibraryService.BulkFields { SecondaryArtistNames = new() });
        Assert.Empty(Load(env, s1.Id).SecondaryArtistIds);
    }
}
