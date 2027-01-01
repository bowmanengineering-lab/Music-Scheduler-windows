using System.Net;
using System.Net.Http;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class SendCodeTests
{
    private sealed class Fake : HttpMessageHandler
    {
        public string? Url; public string? Body; public HttpStatusCode Status = HttpStatusCode.OK; public string Reply = "{}";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        { Url = r.RequestUri!.ToString(); Body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct); return new HttpResponseMessage(Status) { Content = new StringContent(Reply) }; }
    }

    [Fact]
    public async Task AsksTheServerToMailTheCodeAndNeverClaimsItWasSent()
    {
        var fake = new Fake();
        var (ok, msg) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example/", "musicdirector", "inst-1234567", "mach-12345678", " me@example.com ");
        Assert.True(ok);
        Assert.Equal("https://lic.example/api/install/send-code", fake.Url);
        Assert.Contains("\"email\":\"me@example.com\"", fake.Body);
        Assert.Contains("If that address", msg);   // the server says the same about every address, so the program does too
    }

    [Fact]
    public async Task TickedStationsGoToTheServerAndTheMessageSaysWhatTheServerDid()
    {
        var fake = new Fake { Reply = "{\"status\":\"ok\",\"scopedCount\":2}" };
        var (ok, msg) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com", new[] { "st-1", "st-2" });
        Assert.True(ok);
        Assert.Contains("\"stationIds\":[\"st-1\",\"st-2\"]", fake.Body);
        Assert.Contains("for only the 2 stations you ticked", msg);
        fake.Reply = "{\"scopedCount\":1}";   // one of the two is not known to the server yet
        Assert.Contains("1 of the 2 stations you ticked", (await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com", new[] { "st-1", "st-2" })).Message);
        fake.Reply = "{\"scopedCount\":0}";   // none known: nothing was sent, and the message must not say it was
        Assert.Contains("no code was sent", (await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com", new[] { "st-1" })).Message);
        fake.Reply = "{}";                       // an older server ignores the list: the code is for any station and the message says so
        Assert.Contains("cannot limit a code", (await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com", new[] { "st-1" })).Message);
        await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com");
        Assert.DoesNotContain("stationIds", fake.Body);   // no list: the code is for any station, as before
    }

    [Fact]
    public async Task ABlankAddressAsksTheServerForTheOneOnFile_AMalformedOneIsRefusedAtOnce_AndAServerErrorIsSaid()
    {
        var fake = new Fake { Reply = "{\"status\":\"ok\",\"onFile\":true}" };
        var (okFile, msgFile) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "  ");
        Assert.True(okFile); Assert.Contains("address on file", msgFile); Assert.Contains("\"email\":\"\"", fake.Body);
        fake.Reply = "{\"status\":\"ok\",\"onFile\":false}";   // the server holds no address for this PC: the user is asked to type one
        var (okNone, msgNone) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "");
        Assert.False(okNone); Assert.Contains("no email address on file", msgNone);
        fake.Reply = "{}";                                      // an older server cannot look one up
        Assert.Contains("cannot look up", (await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "")).Message);
        fake.Reply = "{\"scopedCount\":0}";   // a blank address with ticked stations the server does not know: the station message, not "cannot look up"
        Assert.Contains("None of the ticked stations", (await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "", new[] { "st-1" })).Message);
        fake.Reply = "{\"onFile\":true,\"claimedCount\":0}";   // an address is on file but the hourly limit held the mail back: it must not say a code is on its way
        Assert.Contains("already sent in the last hour", (await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "")).Message);
        fake.Url = null;
        var (ok, msg) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "not an address");
        Assert.False(ok); Assert.Null(fake.Url); Assert.Contains("not an email", msg);
        fake.Status = HttpStatusCode.TooManyRequests;
        var (ok2, msg2) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com");
        Assert.False(ok2); Assert.Contains("429", msg2);
    }
}
