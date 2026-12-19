using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Windocean;

internal static class ReleaseUpdates
{
    private const string Repository = "vutikurishanmukha9/WindOcean";
    private static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 512 * 1024
    };

    internal static Version InstalledVersion { get; } = ReadInstalledVersion();

    private static Version ReadInstalledVersion()
    {
        var version = typeof(ReleaseUpdates).Assembly.GetName().Version!;
        return new(version.Major, version.Minor, version.Build);
    }

    internal static Uri ReleasePage(Version version) => new($"https://github.com/{Repository}/releases/tag/v{version.ToString(3)}");

    internal static Task<Version?> GetLatestAsync(CancellationToken cancellation) => GetLatestAsync(Client, cancellation);

    internal static async Task<Version?> GetLatestAsync(HttpClient client, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("WindoceanClean");
        using var response = await client.SendAsync(request, cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var content = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        var release = await JsonSerializer.DeserializeAsync<Release>(content, cancellationToken: cancellation).ConfigureAwait(false);
        if (release is not { Draft: false, Prerelease: false, Tag: { Length: > 1 } tag } || tag[0] != 'v' ||
            !Version.TryParse(tag.AsSpan(1), out var version) || version.Build < 0 || version.Revision >= 0 ||
            tag != $"v{version}" || release.Assets?.Any(asset => asset is { Name: "Windocean.exe", State: "uploaded", Size: > 0 }) != true)
            return null;
        return version;
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("prerelease")] bool? Prerelease,
        [property: JsonPropertyName("assets")] Asset?[]? Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("size")] long Size);
}
