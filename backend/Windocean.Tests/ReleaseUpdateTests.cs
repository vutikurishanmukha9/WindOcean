using System.Net;
using System.Net.Http;
using System.Text.Json;
using Windocean;
using Xunit;

namespace Windocean.Tests;

public sealed class ReleaseUpdateTests
{
    [Fact]
    public async Task ReadsTheOfficialWindowsReleaseAndBuildsItsReleasePage()
    {
        using var client = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com/repos/vutikurishanmukha9/WindOcean/releases/latest", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.Null(request.Content);
            return Published("v0.10.0");
        }));

        var version = Assert.IsType<Version>(await ReleaseUpdates.GetLatestAsync(client, CancellationToken.None));
        Assert.True(version > new Version(0, 9, 0));
        Assert.Equal("https://github.com/vutikurishanmukha9/WindOcean/releases/tag/v0.10.0", ReleaseUpdates.ReleasePage(version).AbsoluteUri);
    }

    [Theory]
    [InlineData("v0.3.0-preview", false, false, "Windocean.exe", "uploaded")]
    [InlineData("v0.3.0", false, true, "Windocean.exe", "uploaded")]
    [InlineData("v0.3.0", true, false, "Windocean.exe", "uploaded")]
    [InlineData("v0.3.0", false, false, "Windocean.dmg", "uploaded")]
    [InlineData("v0.3.0", false, false, "Windocean.exe", "open")]
    public async Task IgnoresUnpublishedOrIncompatibleUpdates(string tag, bool draft, bool prerelease, string asset, string state)
    {
        using var client = new HttpClient(new StubHandler(_ => Published(tag, draft, prerelease, asset, state)));
        Assert.Null(await ReleaseUpdates.GetLatestAsync(client, CancellationToken.None));
    }

    [Fact]
    public async Task DistinguishesMissingReleaseFromAnUnavailableFeed()
    {
        using var missing = new HttpClient(new StubHandler(_ => new(HttpStatusCode.NotFound)));
        using var limited = new HttpClient(new StubHandler(_ => new(HttpStatusCode.TooManyRequests)));
        Assert.Null(await ReleaseUpdates.GetLatestAsync(missing, CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => ReleaseUpdates.GetLatestAsync(limited, CancellationToken.None));
    }

    private static HttpResponseMessage Published(string tag, bool draft = false, bool prerelease = false,
        string asset = "Windocean.exe", string state = "uploaded") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                tag_name = tag,
                draft,
                prerelease,
                html_url = "https://example.com/untrusted",
                assets = new[] { new { name = asset, state, size = 65000000 } }
            }))
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(reply(request));
    }
}
