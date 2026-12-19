using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class BulkEditTests
{
    private static Song Load(TestEnv env, string id)
    {
        using var c = env.Db.Open();
        return Db.Query<Song>(c, "SELECT * FROM songs WHERE id = @i", new { i = id }).Single();
    }

    [Fact]
    public void Only_the_chosen_fields_change_on_every_selected_song()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA"); var other = env.Cat("BBB");
        var a1 = env.Artist("One"); var a2 = env.Artist("Two");
        var s1 = env.Song(cat, a1, "Song A", s => { s.Album = "Old"; s.Bpm = 90; s.Notes = "keep me"; s.Genre = "rock"; });
        var s2 = env.Song(cat, a2, "Song B", s => { s.Album = "Old"; s.Bpm = 100; s.Notes = "keep me too"; s.Genre = "pop"; });
        var untouched = env.Song(cat, a1, "Song C", s => s.Album = "Old");
        var lib = new LibraryService(env.Db);

        var n = lib.BulkApplyFields(env.T, new[] { s1.Id, s2.Id }, new LibraryService.BulkFields
        {
            Album = "New Album", Energy = 8, Mood = "upbeat", CategoryId = other.Id, IsHoldback = true,
            Keywords = new() { "xmas", "holiday" }, ReleaseYear = 1984, Key = "F#",
        });

        Assert.Equal(2, n);
        foreach (var id in new[] { s1.Id, s2.Id })
        {
            var s = Load(env, id);
            Assert.Equal("New Album", s.Album); Assert.Equal(8, s.Energy); Assert.Equal("upbeat", s.Mood);
            Assert.Equal(other.Id, s.CategoryId); Assert.True(s.IsHoldback); Assert.Equal(1984, s.ReleaseYear);
            Assert.Equal(new[] { "xmas", "holiday" }, s.Keywords);
        }
        // fields that were not ticked are as they were
        var after1 = Load(env, s1.Id); var after2 = Load(env, s2.Id);
        Assert.Equal(90, after1.Bpm); Assert.Equal("keep me", after1.Notes); Assert.Equal("rock", after1.Genre); Assert.Equal(a1.Id, after1.ArtistId);
        Assert.Equal(100, after2.Bpm); Assert.Equal("pop", after2.Genre); Assert.Equal(a2.Id, after2.ArtistId);
        Assert.Equal("Old", Load(env, untouched.Id).Album);
    }

    [Fact]
    public void Artist_title_replace_and_clearing_text_fields()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("One"), "Song (Live)", s => s.Notes = "something");
        var s2 = env.Song(cat, env.Artist("Two"), "Other (Live)");
        var lib = new LibraryService(env.Db);
        lib.BulkApplyFields(env.T, new[] { s1.Id, s2.Id }, new LibraryService.BulkFields { ArtistName = "New Artist", TitleFind = " (Live)", TitleReplace = "", Notes = "" });
        var a = Load(env, s1.Id); var b = Load(env, s2.Id);
        Assert.Equal("Song", a.Title); Assert.Equal("Other", b.Title);
        Assert.Equal(a.ArtistId, b.ArtistId);
        Assert.Equal("", a.Notes);   // a ticked field with nothing entered clears it
    }

    [Fact]
    public void Bad_values_change_nothing()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("One"), "Song A", s => s.Album = "Old");
        var lib = new LibraryService(env.Db);
        Assert.Throws<DomainException>(() => lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { Album = "X", Energy = 11 }));
        Assert.Throws<DomainException>(() => lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { Album = "X", Bpm = 5 }));
        Assert.Throws<DomainException>(() => lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { Album = "X", Key = "H" }));
        Assert.Throws<DomainException>(() => lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { Album = "X", TitleFind = "" }));
        Assert.Throws<NotFoundException>(() => lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { Album = "X", CategoryId = "nope" }));
        Assert.Equal("Old", Load(env, s1.Id).Album);
    }

    [Fact]
    public void Unknown_song_ids_are_skipped()
    {
        using var env = new TestEnv();
        var lib = new LibraryService(env.Db);
        Assert.Equal(0, lib.BulkApplyFields(env.T, new[] { "no-such-song" }, new LibraryService.BulkFields { Album = "x" }));
        // ...and an artist typed into the card is not created when no song is changed
        lib.BulkApplyFields(env.T, new[] { "no-such-song" }, new LibraryService.BulkFields { ArtistName = "Ghost Artist" });
        Assert.DoesNotContain(lib.ListArtists(env.T), a => a.Name == "Ghost Artist");
    }

    [Fact]
    public void A_replacement_that_blanks_a_title_changes_nothing()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var ok = env.Song(cat, env.Artist("One"), "Song (Live)");
        var blank = env.Song(cat, env.Artist("Two"), "(Live)");
        var lib = new LibraryService(env.Db);
        Assert.Throws<DomainException>(() => lib.BulkApplyFields(env.T, new[] { ok.Id, blank.Id }, new LibraryService.BulkFields { TitleFind = "(Live)", TitleReplace = "" }));
        Assert.Equal("Song (Live)", Load(env, ok.Id).Title);   // all or nothing
        Assert.Equal("(Live)", Load(env, blank.Id).Title);
    }

    [Fact]
    public void Giving_songs_a_real_category_activates_them_like_assign_category()
    {
        using var env = new TestEnv();
        var gold = env.Cat("GLD");
        var s1 = env.Song(gold, env.Artist("One"), "Off", s => s.IsActive = false);
        var s2 = env.Song(gold, env.Artist("Two"), "Off too", s => s.IsActive = false);
        var lib = new LibraryService(env.Db);
        lib.BulkApplyFields(env.T, new[] { s1.Id }, new LibraryService.BulkFields { CategoryId = gold.Id });
        Assert.True(Load(env, s1.Id).IsActive);
        // an explicit Active choice wins
        lib.BulkApplyFields(env.T, new[] { s2.Id }, new LibraryService.BulkFields { CategoryId = gold.Id, IsActive = false });
        Assert.False(Load(env, s2.Id).IsActive);
    }
}
