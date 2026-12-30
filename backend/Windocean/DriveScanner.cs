using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Windocean;

[SupportedOSPlatform("windows")]
public sealed class DriveScanner(ScanStore store, string? rulesDirectory, string excludedDirectory)
{
    private const int BatchSize = 4096;
    private readonly string excludedPath = string.IsNullOrEmpty(excludedDirectory) ? "" :
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(excludedDirectory));
    internal readonly record struct DirectoryItem(string Name, FileAttributes Attributes);
    private sealed record Batch(List<StorageEntry> Entries, List<ScanIssue> Issues);

    private sealed class Folder(StorageEntry entry, Ownership? owner)
    {
        public StorageEntry Entry { get; } = entry;
        public Ownership? Owner { get; } = owner;
        public long Logical { get; set; }
        public long Allocated { get; set; }
        public long Unmeasured { get; set; }
    }

    public Task<ScanStatus> RunAsync(ScanStatus scan, Action<ScanStatus> publish, CancellationToken cancellation) =>
        RunAsync(scan, publish, cancellation, rollup: null);

    internal async Task<ScanStatus> RunAsync(ScanStatus scan, Action<ScanStatus> publish, CancellationToken cancellation,
        ScanStore.ScanRollup? rollup, IEnumerable<VirtualDiskRegistration>? virtualDiskRegistrations = null,
        Func<string, IEnumerator<DirectoryItem>>? enumerateDirectory = null)
    {
        cancellation.ThrowIfCancellationRequested();
        var attribution = new Attribution(rulesDirectory);
        var virtualDisks = new VirtualDiskScan(scan.Root, virtualDiskRegistrations ?? VirtualDiskDiscovery.Discover());
        var hardLinks = new HashSet<WindowsStorage.FileIdentity>();
        var skippedSignature = new byte[32];
        var entries = new List<StorageEntry>(BatchSize);
        var errors = new List<ScanIssue>(8);
        var timer = Stopwatch.StartNew();
        long id = 1;
        long files = 0, directories = 0, allocated = 0, issues = 0, linksSkipped = 0;
        int iterations = 0;
        var rootOwner = attribution.ScopeOwner(scan.Root);
        var rootAttributes = File.GetAttributes(WindowsStorage.ExtendedPath(scan.Root));
        var root = new StorageEntry(id, 0, scan.Root, scan.Root, "directory", 0, 0,
            (rootAttributes & FileAttributes.Hidden) != 0, attribution.DirectoryCategory(scan.Root, Path.GetFileName(scan.Root), rootOwner, "Other"),
            rootOwner?.ApplicationId, rootOwner?.Component, rootOwner?.Confidence, (long)rootAttributes, Evidence: rootOwner?.Evidence);
        var stack = new Stack<(Folder Folder, IEnumerator<DirectoryItem> Enumerator)>();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var batches = Channel.CreateBounded<Batch>(new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true });
        var save = WriteBatchesAsync();
        try
        {
            try { Open(new(root, rootOwner)); }
            catch (Exception ex) when (IsFileError(ex))
            {
                throw RootReadError(ex);
            }
            while (stack.TryPeek(out var frame))
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var folder = frame.Folder;
                var hasEntry = false;
                try { hasEntry = frame.Enumerator.MoveNext(); }
                catch (Exception ex) when (IsFileError(ex))
                {
                    if (folder.Entry.ParentId == 0) throw RootReadError(ex);
                    Report(folder.Entry.Path, ex.Message);
                    // Record an incomplete contribution without guessing how many entries were missed.
                    folder.Unmeasured++;
                }

                if (!hasEntry)
                {
                    stack.Pop().Enumerator.Dispose();
                    entries.Add(folder.Entry with
                    {
                        LogicalBytes = folder.Logical,
                        AllocatedBytes = folder.Allocated,
                        UnmeasuredFiles = folder.Unmeasured
                    });
                    directories++;
                    if (stack.TryPeek(out var parent))
                    {
                        parent.Folder.Logical += folder.Logical;
                        parent.Folder.Allocated += folder.Allocated;
                        parent.Folder.Unmeasured += folder.Unmeasured;
                    }
                }
                else
                {
                    Index(folder, frame.Enumerator.Current);
                }
                if (entries.Count >= BatchSize || errors.Count >= 100)
                    await FlushAsync();
                if ((++iterations & 127) == 0 && timer.ElapsedMilliseconds >= 350)
                {
                    publish(Snapshot());
                    timer.Restart();
                }
            }
            if (entries.Count != 0 || errors.Count != 0) await FlushAsync();
            batches.Writer.Complete();
            await save;
            cancellation.ThrowIfCancellationRequested();
            store.SaveApplications(scan.Id, attribution.Applications);
            store.SaveScanEvidence(scan.Id, attribution.RuleVersion, "v2:" + Convert.ToHexString(skippedSignature), virtualDisks.Finish());
            var result = Snapshot();
            publish(result);
            return result;
        }
        catch
        {
            lifetime.Cancel();
            batches.Writer.TryComplete();
            // Let a writer failure surface even if it cancelled an in-progress traversal.
            try { await save; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            throw;
        }
        finally
        {
            while (stack.TryPop(out var remaining)) remaining.Enumerator.Dispose();
        }

        void Open(Folder folder)
        {
            var nativePath = WindowsStorage.ExtendedPath(folder.Entry.Path);
            var attributes = File.GetAttributes(nativePath);
            if (!WindowsStorage.CanEnumerateDirectory(folder.Entry.Path, attributes))
                throw new IOException("The folder became linked or offline.");
            var enumerator = enumerateDirectory?.Invoke(folder.Entry.Path) ?? new FileSystemEnumerable<DirectoryItem>(nativePath,
                static (ref FileSystemEntry entry) => new(entry.FileName.ToString(), entry.Attributes), options).GetEnumerator();
            stack.Push((folder, enumerator));
        }

        void Index(Folder folder, DirectoryItem item)
        {
            var path = Path.Join(folder.Entry.Path, item.Name);
            var isDirectory = (item.Attributes & FileAttributes.Directory) != 0;
            if (isDirectory && !WindowsStorage.CanEnumerateDirectory(path, item.Attributes))
            {
                Skip(path, "Linked folder or cloud folder with unavailable directory contents");
                return;
            }
            var hidden = folder.Entry.Hidden || (item.Attributes & FileAttributes.Hidden) != 0;
            if (isDirectory)
            {
                if (path.Equals(excludedPath, StringComparison.OrdinalIgnoreCase))
                {
                    Skip(path, "Windocean index");
                    return;
                }
                var owner = attribution.Owner(path, folder.Owner);
                var entry = new StorageEntry(++id, folder.Entry.Id, item.Name, path, "directory", 0, 0,
                    hidden, attribution.DirectoryCategory(path, item.Name, owner, folder.Entry.Category),
                    owner?.ApplicationId, owner?.Component, owner?.Confidence, (long)item.Attributes, Evidence: owner?.Evidence);
                try { Open(new(entry, owner)); }
                catch (Exception ex) when (IsFileError(ex))
                {
                    Report(path, ex.Message);
                    entries.Add(entry with { UnmeasuredFiles = 1 });
                    folder.Unmeasured++;
                    directories++;
                }
                return;
            }
            var isVirtualDisk = VirtualDiskDiscovery.IsDisk(item.Name);
            if (!WindowsStorage.TryMeasure(path, item.Attributes, out var measured, out var reason, out var skipped))
            {
                if (isVirtualDisk) virtualDisks.Record(path, null);
                if (skipped) Skip(path, reason);
                else Report(path, reason);
                return;
            }
            var duplicateLink = measured.Identity is { } identity && !hardLinks.Add(identity);
            var counted = duplicateLink ? 0 : measured.Allocated;
            var disk = isVirtualDisk ? virtualDisks.Record(path, measured, duplicateLink) : null;
            var fileOwner = duplicateLink ? null : isVirtualDisk ? attribution.VirtualDiskOwner(disk) :
                ToolStorageAttribution.FileOwner(folder.Entry.Path, item.Name, folder.Owner);
            var category = duplicateLink ? "Shared files" : isVirtualDisk ? VirtualDiskDiscovery.Category :
                attribution.FileCategory(path, item.Name, folder.Entry.Category, fileOwner);
            var evidence = fileOwner?.Evidence ?? (isVirtualDisk ? disk?.Source ?? "Virtual disk owner could not be verified" : null);
            if (measured.Identity.HasValue)
                evidence = evidence is null ? "Multiple hard links share this allocation." :
                    $"{evidence}. Multiple hard links share this allocation.";
            entries.Add(new(++id, folder.Entry.Id, item.Name, path, "file", measured.Logical, counted,
                folder.Entry.Hidden || (measured.Attributes & FileAttributes.Hidden) != 0, category, fileOwner?.ApplicationId,
                fileOwner?.Component, fileOwner?.Confidence, (long)measured.Attributes, measured.ModifiedTicks,
                measured.StableIdentity, evidence, (long)measured.CloudState, measured.AllocationKnown ? 0 : 1));
            folder.Logical += measured.Logical;
            folder.Allocated += counted;
            if (!measured.AllocationKnown)
            {
                folder.Unmeasured++;
                Remember(path, "Cloud file allocation could not be measured");
            }
            files++;
            allocated += counted;
        }

        async ValueTask FlushAsync()
        {
            await batches.Writer.WriteAsync(new(entries, errors), lifetime.Token);
            entries = new(BatchSize);
            errors = new(8);
        }

        async Task WriteBatchesAsync()
        {
            try
            {
                using var writer = store.OpenBatchWriter(scan.Id);
                await foreach (var batch in batches.Reader.ReadAllAsync(lifetime.Token))
                    writer.Save(batch.Entries, batch.Issues, lifetime.Token, rollup);
            }
            catch
            {
                lifetime.Cancel();
                throw;
            }
        }

        void Report(string path, string reason)
        {
            if (++issues <= 150) errors.Add(new(path, reason));
            Remember(path, "Unreadable");
        }

        void Skip(string path, string reason)
        {
            if (++linksSkipped <= 50) errors.Add(new(path, reason));
            Remember(path, reason);
        }

        void Remember(string path, string reason)
        {
            var key = SHA256.HashData(Encoding.UTF8.GetBytes(path + "\0" + reason));
            AddCoverageDigest(skippedSignature, key);
        }

        ScanStatus Snapshot() => scan with
        {
            Files = files,
            Directories = directories,
            AllocatedBytes = allocated,
            Issues = issues,
            ReparsePoints = linksSkipped
        };
    }

    internal static void AddCoverageDigest(Span<byte> total, ReadOnlySpan<byte> digest)
    {
        var carry = 0;
        for (var index = total.Length - 1; index >= 0; index--)
        {
            var sum = total[index] + digest[index] + carry;
            total[index] = unchecked((byte)sum);
            carry = sum >> 8;
        }
    }

    private static IOException RootReadError(Exception cause) => new($"Could not finish reading the scan location. {cause.Message}", cause);

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException;
}
