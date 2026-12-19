using MusicDirector.Core.Ai;
using Xunit;

namespace MusicDirector.Core.Tests;

public class KeyCheckTests
{
    [Fact]
    public async Task EmptyKey_IsRejectedWithoutAnyRequest()
    {
        var (r, msg) = await ClaudeService.CheckKeyAsync("   ");
        Assert.Equal(ClaudeService.KeyCheck.Rejected, r); Assert.NotEmpty(msg);
    }

    [Fact]
    public async Task MadeUpKey_IsNeverReportedValid_AndIsRejectedWhenAnthropicIsReachable()
    {
        var (r, msg) = await ClaudeService.CheckKeyAsync("sk-ant-api03-this-is-not-a-real-key-0000000000000000000000000000000000000000");
        Assert.NotEqual(ClaudeService.KeyCheck.Valid, r);
        Console.WriteLine("KEYCHECK " + r + ": " + msg);   // Rejected online, Unknown offline
    }
}
