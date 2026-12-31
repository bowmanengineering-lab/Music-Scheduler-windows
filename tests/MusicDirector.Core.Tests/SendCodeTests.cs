using System.Net;
using System.Net.Http;
using MusicDirector.Core.Services;
using Xunit;

namespace MusicDirector.Core.Tests;

public class SendCodeTests
{
    private sealed class Fake : HttpMessageHandler
    {
        public string? Url; public string? Body; public HttpStatusCode Status = HttpStatusCode.OK;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        { Url = r.RequestUri!.ToString(); Body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct); return new HttpResponseMessage(Status) { Content = new StringContent("{}") }; }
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
    public async Task NoAddressNoRequest_AndAServerErrorIsSaid()
    {
        var fake = new Fake();
        var (ok, msg) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "  ");
        Assert.False(ok); Assert.Null(fake.Url); Assert.Contains("email", msg);
        fake.Status = HttpStatusCode.TooManyRequests;
        var (ok2, msg2) = await LicenseRedeem.SendCodeAsync(new HttpClient(fake), "https://lic.example", "musicdirector", "inst-1234567", "mach-12345678", "me@example.com");
        Assert.False(ok2); Assert.Contains("429", msg2);
    }
}
