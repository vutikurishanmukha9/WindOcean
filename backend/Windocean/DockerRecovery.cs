using System.IO.Pipes;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Windocean;

internal sealed class DockerRecovery(HttpMessageHandler? transport = null) : IRecoveryProvider
{
    private const string EngineName = "Docker Desktop local Linux engine";
    private const string Api = "v1.47/";
    private static readonly Regex CacheId = new(@"\A[a-z0-9]{20,40}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public async Task<RecoveryInventory> InspectAsync(CancellationToken cancellation)
    {
        using var client = OpenClient();
        return await InspectAsync(client, cancellation);
    }

    public async Task<int> RecoverAsync(RecoveryInventory inventory, CancellationToken cancellation)
    {
        using var client = OpenClient();
        var removed = 0;
        foreach (var batch in inventory.Items.Chunk(50))
        {
            var current = await InspectAsync(client, cancellation);
            if (!RecoveryService.MatchesPreview(inventory with { Items = batch }, current))
                throw new IOException("Docker cache changed during recovery. Unprocessed items were left alone.");
            var path = PrunePath(batch.Select(item => item.Id));
            var result = await RequestAsync<PruneResult>(client, HttpMethod.Post, path, cancellation);
            var confirmed = (result.CachesDeleted ?? []).ToHashSet(StringComparer.Ordinal);
            if (confirmed.Except(batch.Select(item => item.Id), StringComparer.Ordinal).Any())
                throw new IOException("Docker reported an unexpected change. Remaining batches were stopped.");
            removed += confirmed.Count;
        }
        return removed;
    }

    internal static string PrunePath(IEnumerable<string> ids)
    {
        var selected = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (selected.Length == 0 || selected.Any(id => !CacheId.IsMatch(id)))
            throw new IOException("Docker did not provide valid build-cache identifiers.");
        // The Engine translates the id filter into a BuildKit regular expression.
        var filters = new Dictionary<string, Dictionary<string, bool>>
        {
            ["id"] = new() { ["^(" + string.Join('|', selected) + ")$"] = true },
            ["type"] = new() { ["regular"] = true },
            // Moby maps the empty value set to BuildKit's bare private predicate.
            ["private"] = new()
        };
        return Api + "build/prune?filters=" + Uri.EscapeDataString(JsonSerializer.Serialize(filters));
    }

    private static async Task<RecoveryInventory> InspectAsync(HttpClient client, CancellationToken cancellation)
    {
        var info = await RequestAsync<EngineInfo>(client, HttpMethod.Get, Api + "info", cancellation);
        if (string.IsNullOrWhiteSpace(info.ID) || info.OSType != "linux")
            throw new IOException("WindOcean could not verify the Docker Desktop Linux engine.");
        var usage = await RequestAsync<DiskUsage>(client, HttpMethod.Get, Api + "system/df?type=build-cache", cancellation);
        if (!usage.HasBuildCache) throw new IOException("This Docker engine did not provide individual build-cache records.");
        var rows = usage.BuildCache ?? [];
        if (rows.Any(row => row is null || row.Size is null || row.InUse is null || row.Shared is null ||
            row.Type is null || string.IsNullOrWhiteSpace(row.ID)) ||
            rows.DistinctBy(row => row.ID, StringComparer.Ordinal).Count() != rows.Length)
            throw new IOException("Docker returned an incomplete build-cache inventory.");
        // The inventory may include cache formats this version cannot safely select for pruning.
        var eligible = rows.Where(row => row is { Type: "regular", InUse: false, Shared: false, Size: > 0 } &&
            CacheId.IsMatch(row.ID!))
            .OrderByDescending(row => row.Size).ThenBy(row => row.ID, StringComparer.Ordinal).ToArray();
        var items = eligible.Take(200).Select(row => new RecoveryItem(row.ID!,
            string.IsNullOrWhiteSpace(row.Description) ? row.ID! : $"{row.Description} ({row.ID})", row.Size!.Value,
            $"{row.CreatedAt}|{row.LastUsedAt}|{row.UsageCount}")).ToArray();
        return new(EngineName, info.ID, rows.Where(row => row.Size > 0 && row.Shared == false).Sum(row => row.Size!.Value),
            rows.Length - eligible.Length, rows.Count(row => row.Size < 0 && row.Shared == false), items,
            rows.Select(row => row.ID!).ToHashSet(StringComparer.Ordinal), eligible.Length - items.Length);
    }

    private HttpClient OpenClient() => new(transport ?? new SocketsHttpHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ConnectCallback = async (_, cancellation) =>
        {
            var pipe = new NamedPipeClientStream(".", "dockerDesktopLinuxEngine", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(1500, cancellation);
                return pipe;
            }
            catch
            {
                await pipe.DisposeAsync();
                throw;
            }
        }
    }, disposeHandler: transport is null)
    {
        BaseAddress = new Uri("http://docker-local/"),
        Timeout = TimeSpan.FromSeconds(20),
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    private static async Task<T> RequestAsync<T>(HttpClient client, HttpMethod method, string path, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(method, path);
        HttpResponseMessage response;
        try { response = await client.SendAsync(request, cancellation); }
        catch (HttpRequestException ex) when (method == HttpMethod.Get)
        {
            throw new IOException("Could not read the local Docker Desktop Linux engine. Check that Docker Desktop is running in Linux containers mode.", ex);
        }
        using var message = response;
        if (!message.IsSuccessStatusCode)
            throw new IOException($"Docker could not complete the request (HTTP {(int)message.StatusCode}).");
        await using var body = await message.Content.ReadAsStreamAsync(cancellation);
        return await JsonSerializer.DeserializeAsync<T>(body, cancellationToken: cancellation)
            ?? throw new IOException("Docker returned an empty response.");
    }

    private sealed record EngineInfo(string? ID, string? OSType);
    private sealed class DiskUsage
    {
        public bool HasBuildCache { get; private set; }
        private CacheEntry[]? buildCache;
        public CacheEntry[]? BuildCache
        {
            get => buildCache;
            init { buildCache = value; HasBuildCache = true; }
        }
    }
    private sealed record CacheEntry(string? ID, string? Type, string? Description, long? Size, bool? InUse, bool? Shared,
        string? CreatedAt, string? LastUsedAt, long? UsageCount);
    private sealed record PruneResult(string[]? CachesDeleted);
}
