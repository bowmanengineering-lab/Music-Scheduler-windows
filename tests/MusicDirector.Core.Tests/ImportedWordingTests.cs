using MusicDirector.Core.Data;
using Xunit;

namespace MusicDirector.Core.Tests;

public class ImportedWordingTests
{
    [Fact]
    public void NotesWrittenByAnEarlierImportLoseTheSchedulersName_WhenTheDatabaseIsOpened()
    {
        using var env = new TestEnv();
        var a = env.Artist("The Band");
        using (var c = env.Db.Open())
        {
            Db.Execute(c, "UPDATE artists SET notes = 'Natural Music artist separation: never violate 5, preferred 3.' WHERE id = @id", new { id = a.Id });
        }
        Schema.Initialize(env.Db);   // what every start does
        using var c2 = env.Db.Open();
        var notes = Db.Scalar(c2, "SELECT notes FROM artists WHERE id = '" + a.Id + "'")?.ToString();
        Assert.Equal("Artist separation: never violate 5, preferred 3.", notes);
    }

    [Fact]
    public void CategoryNotesFromAnEarlierImportAreRewrittenToo()
    {
        using var env = new TestEnv();
        var cat = env.Cat("MUS", 0, 60);
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE categories SET notes = 'Imported from Natural Music (shuffle on)' WHERE id = @id", new { id = cat.Id });
        Schema.Initialize(env.Db);
        using var c2 = env.Db.Open();
        Assert.Equal("Imported (shuffle on)", Db.Scalar(c2, "SELECT notes FROM categories WHERE id = '" + cat.Id + "'")?.ToString());
    }
}
