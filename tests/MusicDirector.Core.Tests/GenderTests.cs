using MusicDirector.Core.Ai;
using MusicDirector.Core.Data;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class GenderTests
{
    private static Song Load(TestEnv env, string id)
    {
        using var c = env.Db.Open();
        return Db.Query<Song>(c, "SELECT * FROM songs WHERE id = @i", new { i = id }).Single();
    }

    [Fact]
    public void AiChanges_StoreMaleFemaleOrGroup_AndLeaveEverythingElseAlone()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var s1 = env.Song(cat, env.Artist("Aretha"), "Respect", s => { s.Bpm = 115; s.Key = "C"; });
        var s2 = env.Song(cat, env.Artist("Queen"), "Radio Ga Ga");
        var s3 = env.Song(cat, env.Artist("Elvis"), "Hound Dog", s => s.Gender = "group");   // wrong today, fixed by the run
        var svc = new AiApplyService(env.Db);
        var n = svc.Apply(env.T, new[]
        {
            new AiApplyService.Change(s1.Id, null, null, null, "female"),
            new AiApplyService.Change(s2.Id, null, null, null, "group"),
            new AiApplyService.Change(s3.Id, null, null, null, "male"),
        });
        Assert.Equal(3, n);
        Assert.Equal("female", Load(env, s1.Id).Gender); Assert.Equal("group", Load(env, s2.Id).Gender); Assert.Equal("male", Load(env, s3.Id).Gender);
        Assert.Equal(115, Load(env, s1.Id).Bpm); Assert.Equal("C", Load(env, s1.Id).Key);
    }

    [Fact]
    public void AnythingOtherThanMaleFemaleGroup_RejectsTheWholeRequest()
    {
        using var env = new TestEnv();
        var cat = env.Cat("AAA");
        var ok = env.Song(cat, env.Artist("A"), "One"); var other = env.Song(cat, env.Artist("B"), "Two");
        var svc = new AiApplyService(env.Db);
        Assert.Throws<DomainException>(() => svc.Apply(env.T, new[]
        {
            new AiApplyService.Change(ok.Id, null, null, null, "male"),
            new AiApplyService.Change(other.Id, null, null, null, "instrumental"),
        }));
        Assert.Equal("", Load(env, ok.Id).Gender ?? "");   // nothing was applied
        // a change with no gender does not touch the field
        svc.Apply(env.T, new[] { new AiApplyService.Change(ok.Id, null, 100, null) });
        Assert.Equal("", Load(env, ok.Id).Gender ?? "");
    }
}
