using System.Net;
using System.Text;
using MusicDirector.Core.Data;
using MusicDirector.Core.Export;
using MusicDirector.Core.Models;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class FaaiTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public string Body = "[]"; public HttpStatusCode Status = HttpStatusCode.OK;
        public readonly List<HttpRequestMessage> Requests = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }
    }

    private static (FaaiService Svc, FakeHandler H) Make(TestEnv env)
    {
        var h = new FakeHandler();
        var svc = new FaaiService(env.Db, new SettingsService(env.Db), h);
        svc.SetConfig(env.T.StationId!, "https://faai.example.com", "secret-station-key");
        return (svc, h);
    }

    private static List<Event> FaaiEvents(TestEnv env) { using var c = env.Db.Open(); return Db.Query<Event>(c, "SELECT * FROM events WHERE event_type = 'faai' ORDER BY event_id"); }

    [Fact]
    public async Task BreaknotesBecomeFaaiEvents_WithTheirNameAndLength_AndTheKeyGoesOnlyInTheHeader()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        h.Body = """[{"id":"12","name":"Morning Weather","commands":[],"estimated_duration_seconds":42},{"id":"13","name":"Traffic","estimated_duration_seconds":30.4}]""";
        var r = await svc.SyncAsync(env.T);
        Assert.Equal(2, r.Added);
        var ev = FaaiEvents(env);
        Assert.Equal(new[] { "FA12", "FA13" }, ev.Select(e => e.EventId));
        Assert.Equal("Morning Weather", ev[0].Title); Assert.Equal(42000, ev[0].DurationMs); Assert.Equal(30000, ev[1].DurationMs);
        var req = Assert.Single(h.Requests);
        Assert.Equal("https://faai.example.com/api/v1/breaknotes", req.RequestUri!.ToString());
        Assert.Equal("secret-station-key", req.Headers.GetValues("X-Api-Key").Single());
        Assert.DoesNotContain("secret-station-key", req.RequestUri!.ToString());
        using var c = env.Db.Open();
        Assert.DoesNotContain("secret-station-key", Db.Scalar(c, "SELECT faai_key_encrypted FROM stations WHERE id = @i", new { i = env.T.StationId })!.ToString());
    }

    [Fact]
    public async Task ASecondPullUpdatesChanges_AndSwitchesOffWhatIsGone_WithoutDeleting()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        h.Body = """[{"id":"1","name":"A","estimated_duration_seconds":10},{"id":"2","name":"B","estimated_duration_seconds":20}]""";
        await svc.SyncAsync(env.T);
        h.Body = """[{"id":"1","name":"A renamed","estimated_duration_seconds":15}]""";
        var r = await svc.SyncAsync(env.T);
        Assert.Equal((0, 1, 1), (r.Added, r.Updated, r.Deactivated));
        var ev = FaaiEvents(env);
        Assert.Equal(2, ev.Count);
        Assert.Equal("A renamed", ev[0].Title); Assert.True(ev[0].IsActive);
        Assert.False(ev[1].IsActive);
        h.Body = """[{"id":"1","name":"A renamed","estimated_duration_seconds":15},{"id":"2","name":"B","estimated_duration_seconds":20}]""";
        await svc.SyncAsync(env.T);
        Assert.All(FaaiEvents(env), e => Assert.True(e.IsActive));
    }

    [Fact]
    public async Task ABadKeyAnOddAnswerAndAnUnsafeAddressAreReportedPlainly()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        h.Status = HttpStatusCode.Unauthorized;
        Assert.Contains("API key", (await Assert.ThrowsAsync<DomainException>(() => svc.SyncAsync(env.T))).Message);
        h.Status = HttpStatusCode.OK; h.Body = "<html>login</html>";
        Assert.Contains("not a list", (await Assert.ThrowsAsync<DomainException>(() => svc.SyncAsync(env.T))).Message);
        Assert.Throws<DomainException>(() => svc.SetConfig(env.T.StationId!, "http://faai.example.com", null));
        Assert.Throws<DomainException>(() => svc.SetConfig(env.T.StationId!, "https://user:pw@faai.example.com", null));
        Assert.Empty(FaaiEvents(env));
    }

    [Fact]
    public async Task OneStationsPullNeverSwitchesOffAnotherStationsBreaknotes()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        h.Body = """[{"id":"7","name":"Seven","estimated_duration_seconds":5}]""";
        await svc.SyncAsync(env.T);
        var other = env.T with { StationId = "another-station" };
        using (var c = env.Db.Open()) Db.Insert(c, new Station { Id = "another-station", Name = "Other", ShortCode = "OTH" });
        svc.SetConfig("another-station", "https://faai.example.com", "other-key");
        h.Body = "[]";
        var r = await svc.SyncAsync(other);
        Assert.Equal(0, r.Deactivated);
        Assert.True(FaaiEvents(env).Single().IsActive);
    }

    [Fact]
    public async Task TheStationIdentifierIsSentWithTheRequest_AndOnlyWhenSet()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        await svc.SyncAsync(env.T);
        Assert.Equal("", h.Requests.Last().RequestUri!.Query);
        svc.SetConfig(env.T.StationId!, "https://faai.example.com", null, "dick-fm_1");
        await svc.SyncAsync(env.T);
        Assert.Equal("?station_identifier=dick-fm_1", h.Requests.Last().RequestUri!.Query);
        Assert.Equal("dick-fm_1", svc.GetConfig(env.T.StationId!).StationIdentifier);
        Assert.Throws<DomainException>(() => svc.SetConfig(env.T.StationId!, "https://faai.example.com", null, "a&key=b"));
    }

    [Fact]
    public async Task AnEventWithTheSameIdThatIsNotFaaisIsLeftAlone_AndTheRestStillSyncs()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        using (var c = env.Db.Open()) Db.Insert(c, new Event { GroupId = env.T.GroupId, EventId = "FA12", EventType = "liner", Title = "My own liner" });
        h.Body = """[{"id":"12","name":"Clash","estimated_duration_seconds":5},{"id":"13","name":"Fine","estimated_duration_seconds":6}]""";
        var r = await svc.SyncAsync(env.T);
        Assert.Equal((1, 1), (r.Added, r.Conflicts));
        using var cc = env.Db.Open();
        Assert.Equal("My own liner", Db.QueryOne<Event>(cc, "SELECT * FROM events WHERE event_id = 'FA12'")!.Title);
    }

    [Fact]
    public async Task AnAddressAndKeyTriedInThePullAreNotSavedOverTheWorkingOnes()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        h.Status = HttpStatusCode.Unauthorized;
        await Assert.ThrowsAsync<DomainException>(() => svc.SyncAsync(env.T, default, "https://typo.example.com", "wrong"));
        Assert.Equal("https://faai.example.com", svc.GetConfig(env.T.StationId!).Url);
        h.Status = HttpStatusCode.OK; h.Body = "[]";
        await svc.SyncAsync(env.T);
        Assert.Equal("secret-station-key", h.Requests.Last().Headers.GetValues("X-Api-Key").Single());
    }

    [Fact]
    public async Task AGeneratedLogCarriesTheBreaknoteInTheFaaiExportButNotInOtherFormats()
    {
        using var env = new TestEnv();
        var (svc, h) = Make(env);
        h.Body = """[{"id":"12","name":"Break_07SM","estimated_duration_seconds":27}]""";
        await svc.SyncAsync(env.T);
        var mus = env.Cat("MUS", 0, 60);
        env.Song(mus, env.Artist("a"), "s1", s => s.CutId = "1001");
        var clk = env.Clock(new[] { ("faai", (Category?)null, 180), ("music", (Category?)mus, 0), ("timesync", (Category?)null, 1800), ("timesync", (Category?)null, 3450), ("timesync", (Category?)null, 0) });
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE clock_positions SET event_id = 'FA12' WHERE clock_id = @c AND position_type = 'faai'", new { c = clk.Id });
        using (var c2 = env.Db.Open()) Db.Execute(c2, "UPDATE clock_positions SET hard_sync = 1 WHERE clock_id = @c AND offset_seconds = 1800", new { c = clk.Id });
        var (log, _) = env.Gen(clk);
        var view = new ScheduleService(env.Db, new SettingsService(env.Db)).GetLog(env.T, log!.Id);
        var faai = ScheduleService.BuildExportEntries(view, includeBreaknotes: true);
        var plain = ScheduleService.BuildExportEntries(view);
        Assert.Contains(faai, e => e.Breaknote && e.Title == "Break_07SM" && e.DurationSec == 27);
        Assert.DoesNotContain(plain, e => e.Breaknote);
        var text = ExportEngines.EngineFaai(faai);
        Assert.Contains("00:03:00||Futuri AudioAI Breaknote: BreaknoteName=\"Break_07SM\"; PlaceholderDuration=27s|", text);
        Assert.Contains("|1001||", text);
        Assert.Contains("00:57:30||Fixed Time Marker: Type=Soft; TargetTime=57m30s|", text);
        Assert.Contains("00:30:00||Fixed Time Marker: Type=Hard; TargetTime=30m0s|", text);   // marked Hard
        Assert.Contains("00:00:00||Fixed Time Marker: Type=Soft; TargetTime=0m0s|", text);    // no target set: 0:00   // several syncs in one hour, each with its own target
        Assert.DoesNotContain(ScheduleService.BuildExportEntries(view), e => e.TimeMarker);
    }

    [Fact]
    public void TheListIsReadWhetherItIsAPlainArrayOrTheV2Shape_AndJunkEntriesAreSkipped()
    {
        Assert.Single(FaaiService.Parse("""{"records":[{"id":5,"name":"X","estimatedDurationSeconds":9}]}"""));
        var list = FaaiService.Parse("""[{"id":"a b","name":"bad id"},{"name":"no id"},{"id":"1","name":""},{"id":"1","name":"dup"},"junk",{"id":"2","name":"ok","estimated_duration_seconds":-5}]""");
        Assert.Equal(new[] { "1", "2" }, list.Select(b => b.Id));
        Assert.Equal("Breaknote 1", list[0].Name); Assert.Equal(0, list[1].EstimatedSeconds);
        Assert.Equal("https://h.example/x/api/v2/breaknotes", FaaiService.EndpointFor("https://h.example/x/api/v2/breaknotes/").ToString());
        Assert.Equal("https://radiogpt.futurimedia.com/api/v1/breaknotes", FaaiService.EndpointFor("https://radiogpt.futurimedia.com/api/v1").ToString());
        Assert.Equal("https://radiogpt.futurimedia.com/api/v1/breaknotes", FaaiService.EndpointFor("https://radiogpt.futurimedia.com/api/v1/").ToString());
        Assert.Equal("https://radiogpt.futurimedia.com/api/v1/breaknotes", FaaiService.EndpointFor("https://radiogpt.futurimedia.com").ToString());
        Assert.Equal("https://radiogpt.futurimedia.com/api/v1/breaknotes", FaaiService.EndpointFor("https://radiogpt.futurimedia.com/api").ToString());
    }
}
