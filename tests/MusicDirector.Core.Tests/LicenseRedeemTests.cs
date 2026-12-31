using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MusicDirector.Core.Data;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

/// <summary>Activation codes: the request the program sends, how each kind of reply is read, the per-station source, and a redeemed station unlocking in the database.</summary>
public class LicenseRedeemTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Request; public string? Body;
        private readonly Func<HttpResponseMessage> _reply;
        public FakeHandler(Func<HttpResponseMessage> reply) => _reply = reply;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request; Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return _reply();
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Task<RedeemResult> Redeem(FakeHandler h, string? code = "  ABCD-1234  ")
        => LicenseRedeem.RedeemAsync(new HttpClient(h), "https://lic.example/", "musicdirector", "inst-1", "mach-1", "st-1", code);

    [Fact]
    public async Task Sends_the_product_ids_and_the_trimmed_code_to_the_redeem_endpoint()
    {
        var h = new FakeHandler(() => Json(HttpStatusCode.OK, """{"status":"ok","stations":[]}"""));
        await Redeem(h);
        Assert.Equal(HttpMethod.Post, h.Request!.Method);
        Assert.Equal("https://lic.example/api/install/redeem", h.Request.RequestUri!.ToString());
        using var doc = JsonDocument.Parse(h.Body!);
        var r = doc.RootElement;
        Assert.Equal("musicdirector", r.GetProperty("product").GetString());
        Assert.Equal("inst-1", r.GetProperty("installId").GetString());
        Assert.Equal("mach-1", r.GetProperty("machineId").GetString());
        Assert.Equal("st-1", r.GetProperty("stationId").GetString());
        Assert.Equal("ABCD-1234", r.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_ok_reply_carries_the_stations_sources_and_seats()
    {
        var h = new FakeHandler(() => Json(HttpStatusCode.OK, """{"status":"ok","stations":[{"id":"st-1","name":"Fox 99","status":"authorized","source":"subscription"},{"id":"st-2","name":"Two","status":"pending"}],"seats":3,"seatsUsed":1}"""));
        var r = await Redeem(h);
        Assert.True(r.Ok);
        Assert.Equal(3, r.Seats); Assert.Equal(1, r.SeatsUsed);
        Assert.Equal(2, r.Decisions!.Count);
        Assert.Equal("subscription", r.Decisions[0].Source);
        Assert.Null(r.Decisions[1].Source);   // an older server (or a pending station) names none
    }

    [Fact]
    public async Task An_error_reply_shows_the_servers_message_as_it_is()
    {
        var h = new FakeHandler(() => Json(HttpStatusCode.BadRequest, """{"status":"error","error":"That code has already been used."}"""));
        var r = await Redeem(h);
        Assert.False(r.Ok); Assert.Equal("That code has already been used.", r.Message); Assert.Null(r.Decisions);
    }

    [Fact]
    public async Task An_ok_status_on_a_failing_http_code_is_not_a_success()
    {
        var r = LicenseRedeem.ParseReply(500, """{"status":"ok","stations":[]}""");
        Assert.False(r.Ok);
        Assert.Contains("500", r.Message);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_reply_that_is_not_json_is_reported_by_its_http_status()
    {
        var r = await Redeem(new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>bad gateway</html>") }));
        Assert.False(r.Ok); Assert.Contains("502", r.Message);
    }

    [Fact]
    public async Task A_network_failure_says_the_server_could_not_be_reached()
    {
        var h = new FakeHandler(() => throw new HttpRequestException("No such host is known."));
        var r = await Redeem(h);
        Assert.False(r.Ok);
        Assert.StartsWith("Could not reach the licensing server", r.Message);
        Assert.Contains("No such host", r.Message);
    }

    [Fact]
    public async Task A_timeout_is_reported_as_one()
    {
        var h = new FakeHandler(() => throw new TaskCanceledException("timeout"));
        var r = await Redeem(h);
        Assert.False(r.Ok); Assert.Contains("timed out", r.Message);
    }

    [Fact]
    public async Task An_empty_code_is_refused_without_calling_the_server()
    {
        var h = new FakeHandler(() => Json(HttpStatusCode.OK, "{}"));
        var r = await Redeem(h, "   ");
        Assert.False(r.Ok); Assert.Null(h.Request);
    }

    [Fact]
    public void The_reply_parser_reads_source_and_tolerates_a_reply_without_it()
    {
        var withSource = StationLicensing.ParseReplyStations("""{"stations":[{"id":"a","name":"A","status":"authorized","source":" Admin "},{"name":"B","status":"authorized","source":5},{"name":"C","status":"pending"}]}""")!;
        Assert.Equal("Admin", withSource[0].Source);
        Assert.Null(withSource[1].Source);   // not a string: ignored
        Assert.Null(withSource[2].Source);
        Assert.Equal("Authorized by admin", StationLicensing.SourceLabel(withSource[0].Source));
    }

    [Theory]
    [InlineData("subscription", "Subscription")]
    [InlineData("included", "Included with this install")]
    [InlineData("grandfathered", "Included with this install")]
    [InlineData("admin", "Authorized by admin")]
    [InlineData("something-new", null)]
    [InlineData(null, null)]
    public void Source_labels(string? source, string? label) => Assert.Equal(label, StationLicensing.SourceLabel(source));

    [Fact]
    public void Sources_are_remembered_for_authorized_stations_and_forgotten_otherwise()
    {
        var map = new Dictionary<string, string>();
        StationLicensing.RememberSources(map, new[] { new StationLicensing.StationDecision("a", "A", "authorized", "subscription"), new StationLicensing.StationDecision(null, "Bee FM", "authorized", "admin") });
        Assert.Equal("Subscription", StationLicensing.SourceFor(map, "a", "A"));
        Assert.Equal("Authorized by admin", StationLicensing.SourceFor(map, "zzz", " bee fm "));
        StationLicensing.RememberSources(map, new[] { new StationLicensing.StationDecision("a", "A", "revoked", "subscription"), new StationLicensing.StationDecision("a2", "A2", "authorized") });
        Assert.Null(StationLicensing.SourceFor(map, "a", "A"));
        Assert.Null(StationLicensing.SourceFor(map, "a2", "A2"));
    }

    [Fact]
    public async Task A_redeemed_station_unlocks_in_the_database_and_a_sibling_stays_as_it_was()
    {
        using var env = new TestEnv();
        var other = env.OtherStation("Two", "TWO");
        using (var c = env.Db.Open()) Db.Execute(c, "UPDATE stations SET license_state = 'pending'");
        Assert.False(StationService.IsStationLicensed(env.Db, env.T.StationId));

        var json = $$"""{"status":"ok","stations":[{"id":"{{env.T.StationId}}","name":"{{env.T.StationName}}","status":"authorized","source":"subscription"},{"id":"{{other.StationId}}","name":"Two","status":"pending"}],"seats":1,"seatsUsed":1}""";
        var r = await Redeem(new FakeHandler(() => Json(HttpStatusCode.OK, json)));
        Assert.True(r.Ok);
        Assert.Equal(1, StationLicensing.ApplyDecisions(env.Db, r.Decisions));
        Assert.True(StationService.IsStationLicensed(env.Db, env.T.StationId));
        Assert.False(StationService.IsStationLicensed(env.Db, other.StationId));
        Assert.Equal("licensed", StationLicensing.LicenseRows(env.Db).Single(x => x.StationId == env.T.StationId).Kind);
    }
}
