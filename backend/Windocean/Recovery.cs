namespace Windocean;

internal enum RecoveryTool { NuGet, Docker }

internal sealed record RecoveryItem(string Id, string Label, long Bytes, string Revision);
internal sealed record RecoveryInventory(string Target, string Identity, long TotalBytes, int Excluded,
    int Unreadable, IReadOnlyList<RecoveryItem> Items, IReadOnlySet<string> PresentIds, int Deferred = 0);
internal sealed record RecoveryPreview(RecoveryTool Tool, string Root, string? WindowsDrive, string? VolumeKey,
    RecoveryInventory Inventory)
{
    public long EstimatedBytes => Inventory.Items.Sum(item => item.Bytes);
}

internal interface IRecoveryProvider
{
    Task<RecoveryInventory> InspectAsync(CancellationToken cancellation);
    Task<int> RecoverAsync(RecoveryInventory inventory, CancellationToken cancellation);
}

internal sealed class RecoveryService(StorageSession session, Func<RecoveryTool, IRecoveryProvider>? providerOverride = null)
{
    public static string Name(RecoveryTool tool) => tool == RecoveryTool.Docker ? "Docker build cache" : "NuGet HTTP cache";

    public static string Consequence(RecoveryTool tool) => tool == RecoveryTool.Docker
        ? "Future builds may take longer and download layers again. Containers, images and volumes are outside this action."
        : "NuGet may download package metadata and archives again. The global packages folder, source code and configuration are outside this action.";

    public async Task<RecoveryPreview> PreviewAsync(RecoveryTool tool, ScanScope scope, CancellationToken cancellation)
    {
        var provider = Provider(tool);
        var inventory = await provider.InspectAsync(cancellation);
        if (tool == RecoveryTool.Docker)
            return new(tool, scope.Root, null, null, inventory);

        var measurementRoot = Path.GetPathRoot(inventory.Target)!;
        var drive = WindowsStorage.GetScope(measurementRoot, session.DataDirectory);
        if (drive.VolumeKey is null) throw new IOException("WindOcean could not verify the Windows drive identity.");
        return new(tool, scope.Root, drive.Drive.Root, drive.VolumeKey, inventory);
    }

    public async Task<RecoveryResult> ApplyAsync(RecoveryPreview preview, CancellationToken cancellation)
    {
        if (preview.Inventory.Items.Count == 0) throw new IOException("There are no reviewed cache items to recover.");
        var provider = Provider(preview.Tool);
        var before = await provider.InspectAsync(cancellation);
        if (!MatchesPreview(preview.Inventory, before))
            throw new IOException("The cache changed after the preview. Refresh it before recovering space.");

        var drive = preview.WindowsDrive is { } root ? WindowsStorage.GetScope(root, session.DataDirectory) : null;
        if (drive?.VolumeKey != preview.VolumeKey) throw new IOException("The Windows drive changed. Create a new preview.");
        cancellation.ThrowIfCancellationRequested();
        var result = new RecoveryResult(Guid.NewGuid().ToString("N"), preview.Root, Name(preview.Tool),
            DateTime.UtcNow.ToString("O"), null, "Running", preview.EstimatedBytes, null, preview.WindowsDrive, null,
            preview.Inventory.Items.Count, null, "");
        session.Store.StartRecovery(result);
        try
        {
            result = await ExecuteRecoveryAsync(provider, preview, before, drive, result, cancellation);
        }
        catch (Exception ex)
        {
            session.Store.FinishRecovery(result with
            {
                FinishedAt = DateTime.UtcNow.ToString("O"),
                State = "Unverified",
                Detail = $"Recovery stopped unexpectedly. Some items may have been removed. {ex.Message}"
            });
            throw;
        }

        session.Store.FinishRecovery(result);
        return result;
    }

    private async Task<RecoveryResult> ExecuteRecoveryAsync(IRecoveryProvider provider, RecoveryPreview preview,
        RecoveryInventory before, ScanScope? drive, RecoveryResult result, CancellationToken cancellation)
    {
        int? removed = null;
        string? actionIssue = null;
        try { removed = await provider.RecoverAsync(preview.Inventory, cancellation); }
        catch (OperationCanceledException) { actionIssue = "The action was interrupted. Some items may have been removed."; }
        catch (Exception ex) when (IsRecoveryError(ex)) { actionIssue = ex.Message; }

        RecoveryInventory? after = null;
        string? verificationIssue = null;
        try
        {
            using var verification = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            after = await provider.InspectAsync(verification.Token);
            if (after.Target != before.Target || after.Identity != before.Identity)
            {
                after = null;
                verificationIssue = "The cache location or Docker engine changed during verification.";
            }
            else if (before.Unreadable != 0 || after.Unreadable != 0)
            {
                after = null;
                verificationIssue = "Some cache items could not be measured consistently.";
            }
        }
        catch (Exception ex) when (IsRecoveryError(ex) || ex is OperationCanceledException)
        {
            verificationIssue = "The target could not be remeasured.";
        }

        long? freeChange = null;
        try
        {
            if (drive is not null)
            {
                var end = WindowsStorage.GetScope(drive.Drive.Root, session.DataDirectory);
                if (end.VolumeKey == drive.VolumeKey) freeChange = end.Drive.FreeBytes - drive.Drive.FreeBytes;
            }
        }
        catch (Exception ex) when (IsRecoveryError(ex)) { }

        int? remaining = after is null ? null : preview.Inventory.Items.Count(item => after.PresentIds.Contains(item.Id));
        var detail = string.Join(" ", new[] { actionIssue, verificationIssue,
            remaining > 0 ? $"{remaining:N0} reviewed item(s) were skipped or still in use." : null,
            removed is not null && remaining is not null && removed + remaining != result.SelectedItems
                ? "The inventory also changed outside this action." : null,
            drive is not null && freeChange is null ? "Windows free-space change is unavailable." : null }.OfType<string>());
        var state = after is null ? "Unverified"
            : actionIssue is not null && removed is null or 0 && remaining == result.SelectedItems ? "Failed"
            : actionIssue is not null || removed != result.SelectedItems || remaining != 0 ||
                (drive is not null && freeChange is null) ? "Partial" : "Verified";
        return result with
        {
            FinishedAt = DateTime.UtcNow.ToString("O"),
            State = state,
            TargetChange = after is null ? null : before.TotalBytes - after.TotalBytes,
            WindowsFreeChange = freeChange,
            RemainingItems = remaining,
            Detail = detail
        };
    }

    internal static bool MatchesPreview(RecoveryInventory preview, RecoveryInventory current)
    {
        if (preview.Identity != current.Identity || preview.Target != current.Target) return false;
        var byId = new Dictionary<string, RecoveryItem>(StringComparer.Ordinal);
        foreach (var item in current.Items)
            if (!byId.TryAdd(item.Id, item)) return false;

        var reviewed = new HashSet<string>(StringComparer.Ordinal);
        return preview.Items.All(item => reviewed.Add(item.Id) && byId.TryGetValue(item.Id, out var fresh) && fresh == item);
    }

    private IRecoveryProvider Provider(RecoveryTool tool) => providerOverride?.Invoke(tool) ?? (tool switch
    {
        RecoveryTool.Docker => new DockerRecovery(),
        RecoveryTool.NuGet => NuGetRecovery.ForCurrentUser(session.DataDirectory),
        _ => throw new ArgumentOutOfRangeException(nameof(tool))
    });

    internal static bool IsRecoveryError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        System.Net.Http.HttpRequestException or System.Text.Json.JsonException or TimeoutException;
}
