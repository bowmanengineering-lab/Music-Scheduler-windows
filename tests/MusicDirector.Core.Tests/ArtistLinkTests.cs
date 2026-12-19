using MusicDirector.Core.Scheduler;
using MusicDirector.Core.Services;
using Xunit;
using MusicDirector.Core.Models;

namespace MusicDirector.Core.Tests;

public class ArtistLinkTests
{
    [Fact]
    public void Links_AreTwoWay_AnyNumber_AndRemovedLinksAreUnlinked()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var beatles = env.Artist("The Beatles"); var paul = env.Artist("Paul McCartney"); var john = env.Artist("John Lennon"); var george = env.Artist("George Harrison"); var ringo = env.Artist("Ringo Starr");
        lib.SetArtistLinks(env.T, beatles.Id, new[] { paul.Id, john.Id, george.Id, ringo.Id });
        var all = lib.ListArtists(env.T).ToDictionary(a => a.Name);
        Assert.Equal(4, all["The Beatles"].LinkedArtistIds.Count);                      // as many as wanted
        foreach (var m in new[] { "Paul McCartney", "John Lennon", "George Harrison", "Ringo Starr" })
            Assert.Equal(new[] { beatles.Id }, all[m].LinkedArtistIds);                    // each member's card is protected with the band
        Assert.DoesNotContain(john.Id, all["Paul McCartney"].LinkedArtistIds);            // members are not chained to each other

        lib.SetArtistLinks(env.T, beatles.Id, new[] { paul.Id });                         // unlink three
        all = lib.ListArtists(env.T).ToDictionary(a => a.Name);
        Assert.Equal(new[] { paul.Id }, all["The Beatles"].LinkedArtistIds);
        Assert.Empty(all["John Lennon"].LinkedArtistIds); Assert.Empty(all["Ringo Starr"].LinkedArtistIds);
        Assert.Equal(new[] { beatles.Id }, all["Paul McCartney"].LinkedArtistIds);

        // setting links from the other side keeps both in step, duplicates and itself are ignored
        lib.SetArtistLinks(env.T, paul.Id, new[] { beatles.Id, beatles.Id, paul.Id, john.Id });
        all = lib.ListArtists(env.T).ToDictionary(a => a.Name);
        Assert.Equal(2, all["Paul McCartney"].LinkedArtistIds.Count);
        Assert.Contains(paul.Id, all["John Lennon"].LinkedArtistIds);
    }

    [Fact]
    public void DeletingAnArtist_RemovesItFromEveryonesLinks_AndUnknownIdsAreRefused()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var a = env.Artist("Lionel Richie"); var b = env.Artist("The Commodores");
        lib.SetArtistLinks(env.T, a.Id, new[] { b.Id });
        lib.DeleteArtist(env.T, b.Id);
        Assert.Empty(lib.ListArtists(env.T).Single(x => x.Id == a.Id).LinkedArtistIds);
        Assert.Throws<DomainException>(() => lib.SetArtistLinks(env.T, a.Id, new[] { "no-such-artist" }));
        Assert.Throws<NotFoundException>(() => lib.SetArtistLinks(env.T, "missing", new string[0]));
    }

    [Fact]
    public void OneWayLinksWrittenElsewhere_CanBeRemovedFromTheOtherCard()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var beatles = env.Artist("The Beatles"); var paul = env.Artist("Paul McCartney");
        using (var c = env.Db.Open()) { beatles.LinkedArtistIds = new List<string> { paul.Id }; MusicDirector.Core.Data.Db.Update(c, beatles); }   // as the web API can store it: Beatles -> Paul only
        Assert.Contains(beatles.Id, Engine.LoadArtistLinks(env.Db.Open(), env.T.GroupId)[paul.Id]);                                           // and it is enforced both ways
        lib.SetArtistLinks(env.T, paul.Id, Array.Empty<string>());                                                                            // removing it from Paul's card must work
        Assert.Empty(lib.ListArtists(env.T).Single(a => a.Id == beatles.Id).LinkedArtistIds);
        Assert.False(Engine.LoadArtistLinks(env.Db.Open(), env.T.GroupId).ContainsKey(paul.Id));
    }

    [Fact]
    public void LinkedArtistsAreSeparatedLikeOneArtist_InTheHistory()
    {
        var map = History.ArtistLinkMap(new[] { ("beatles", (IEnumerable<string>)new[] { "paul" }) });
        Assert.Contains("beatles", map["paul"]);                                           // two-way from one side
        var t0 = new DateTime(2026, 12, 14, 8, 0, 0);
        var paulSong = new MusicDirector.Core.Models.Song { Id = "s-paul", ArtistId = "paul" };
        var hist = new History(null, map); hist.Add(t0, 0, paulSong, "cat");
        var plain = new History(null); plain.Add(t0, 0, paulSong, "cat");
        Assert.Equal(10, hist.NearestArtist("beatles", "s-beatles", t0.AddMinutes(10), 60)!.Value, 3);   // counts against the band
        Assert.Null(plain.NearestArtist("beatles", "s-beatles", t0.AddMinutes(10), 60));                  // no link: no effect
        Assert.Null(hist.NearestArtist("beatles", "s-beatles", t0.AddMinutes(90), 60));                   // outside the window
        Assert.Null(hist.NearestArtist("someone-else", "x", t0.AddMinutes(10), 60));
    }

    private static (int placed, bool both) GenerateWith(bool linked)
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        var cat = env.Cat("AAA", 0, 240);
        var beatles = env.Artist("The Beatles"); var paul = env.Artist("Paul McCartney"); var other = env.Artist("Someone Else");
        var sb = env.Song(cat, beatles, "Hey Jude"); var sp = env.Song(cat, paul, "Maybe I'm Amazed"); env.Song(cat, other, "Other Song");
        if (linked) lib.SetArtistLinks(env.T, beatles.Id, new[] { paul.Id });
        env.Rules(TestEnv.Rule("artist_sep", 1, hard: true, minutes: 60), TestEnv.Rule("title_sep", 2, hard: true, minutes: 240));
        var clk = env.Clock(new[] { ("music", (Category?)cat, 0), ("music", cat, 600), ("music", cat, 1200) });   // three songs in 20 minutes
        var hour = TestEnv.Day.ToDateTime(new TimeOnly(8, 0));
        var (log, _) = env.Gen(clk, start: hour, end: hour.AddHours(1));   // one hour only
        var ids = env.MusicEntries(log!.Id).Where(e => e.SongId is not null).Select(e => e.SongId!).ToList();
        return (ids.Count, ids.Contains(sb.Id) && ids.Contains(sp.Id));
    }

    [Fact]
    public void GeneratedLog_NeverPlaysLinkedActsWithinTheSeparation_ButDoesWithoutTheLink()
    {
        var plain = GenerateWith(linked: false);
        Assert.Equal(3, plain.placed); Assert.True(plain.both);                           // nothing stops the Beatles and Paul back to back
        var protectedRun = GenerateWith(linked: true);
        Assert.False(protectedRun.both);                                                  // linked: never both inside the hour
        Assert.True(protectedRun.placed >= 1);
    }
}
