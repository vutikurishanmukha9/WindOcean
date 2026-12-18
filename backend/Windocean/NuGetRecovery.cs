namespace Windocean;

internal sealed class NuGetRecovery(string cacheRoot) : IRecoveryProvider
{
    private const FileAttributes LinkedOrOffline = WindowsStorage.SkippedAttributes;

    public static NuGetRecovery ForCurrentUser(string indexPath)
    {
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localData)) throw new IOException("Windows could not find the local application data folder.");
        var standardPath = Path.Join(localData, "NuGet", "v3-cache");
        var cache = Path.Join(WindowsStorage.ResolveRecoveryDirectory(localData), "NuGet", "v3-cache");
        var configured = Environment.GetEnvironmentVariable("NUGET_HTTP_CACHE_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var configuredPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
            if (!configuredPath.Equals(standardPath, StringComparison.OrdinalIgnoreCase) &&
                !configuredPath.Equals(cache, StringComparison.OrdinalIgnoreCase))
                throw new IOException("NuGet uses a custom HTTP cache location. WindOcean supports the standard local cache.");
        }
        indexPath = WindowsStorage.ResolveRecoveryDirectory(indexPath);
        if (ContainsPath(cache, indexPath) || ContainsPath(indexPath, cache))
            throw new IOException("The NuGet cache and the WindOcean index overlap.");
        return new(cache);
    }

    public Task<RecoveryInventory> InspectAsync(CancellationToken cancellation) => Task.Run(() =>
    {
        var identity = DirectoryIdentity();
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (identity is null) return new RecoveryInventory(cacheRoot, "", 0, 0, 0, [], present);
        var items = new List<RecoveryItem>();
        var excluded = 0;
        var unreadable = 0;
        InspectFolder(cacheRoot, includeChildren: true);
        return new(cacheRoot, identity, items.Sum(item => item.Bytes), excluded, unreadable,
            items.OrderByDescending(item => item.Bytes).ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray(), present);

        void InspectFolder(string path, bool includeChildren)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.Directory) == 0 && IsCacheFile(entry)) present.Add(entry);
                        if ((attributes & LinkedOrOffline) != 0) { excluded++; continue; }
                        if ((attributes & FileAttributes.Directory) != 0 && includeChildren)
                        {
                            InspectFolder(entry, includeChildren: false);
                            continue;
                        }
                        if ((attributes & FileAttributes.Directory) != 0 || !IsCacheFile(entry))
                        {
                            excluded++;
                            continue;
                        }
                        if (WindowsStorage.InspectRecoveryFile(entry) is { } item) items.Add(item);
                        else excluded++;
                    }
                    catch (Exception ex) when (RecoveryService.IsRecoveryError(ex)) { unreadable++; }
                }
            }
            catch (Exception ex) when (RecoveryService.IsRecoveryError(ex)) { unreadable++; }
        }
    }, cancellation);

    public Task<int> RecoverAsync(RecoveryInventory inventory, CancellationToken cancellation) => Task.Run(() =>
    {
        if (inventory.Target != cacheRoot || DirectoryIdentity() != inventory.Identity)
            throw new IOException("The NuGet cache folder changed after the preview.");
        var removed = 0;
        foreach (var item in inventory.Items)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!ContainsPath(cacheRoot, item.Id) || !IsCacheFile(item.Id))
                throw new IOException("The cache plan contains an unexpected file.");
            try
            {
                if (WindowsStorage.InspectRecoveryFile(item.Id, item) is not null) removed++;
            }
            catch (Exception ex) when (RecoveryService.IsRecoveryError(ex)) { }
        }
        return removed;
    }, cancellation);

    private string? DirectoryIdentity()
    {
        var paths = new Stack<string>();
        for (var path = cacheRoot; path is not null; path = Path.GetDirectoryName(path)) paths.Push(path);
        foreach (var path in paths)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            if ((attributes & (LinkedOrOffline | FileAttributes.Directory)) != FileAttributes.Directory)
                throw new IOException("The NuGet cache path contains a linked, offline or non-directory location.");
        }
        return WindowsStorage.RecoveryDirectoryIdentity(cacheRoot)
            ?? throw new IOException("Windows could not identify the cache folder.");
    }

    private static bool IsCacheFile(string path) => path.EndsWith(".dat", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsPath(string directory, string path)
    {
        var relative = Path.GetRelativePath(directory, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
    }
}
