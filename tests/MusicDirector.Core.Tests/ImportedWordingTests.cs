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
}
