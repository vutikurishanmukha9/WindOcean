using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.Versioning;
using System.Threading.Channels;

namespace Windocean;

[SupportedOSPlatform("windows")]
public sealed class DriveScanner(ScanStore store, string rulesDirectory, string excludedDirectory)
{
    private const int BatchSize = 4096;
    private readonly record struct DirectoryItem(string Name, FileAttributes Attributes);
    private sealed record Batch(List<StorageEntry> Entries, List<ScanIssue> Issues);

    private sealed class Folder(StorageEntry entry, Ownership? owner)
    {
        public StorageEntry Entry { get; } = entry;
        public Ownership? Owner { get; } = owner;
        public long Logical { get; set; }
        public long Allocated { get; set; }
    }

    public async Task<ScanStatus> RunAsync(ScanStatus scan, Action<ScanStatus> publish, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var attribution = new Attribution(rulesDirectory);
        store.SaveApplications(scan.Id, attribution.Applications);
        var hardLinks = new HashSet<WindowsStorage.FileIdentity>();
        var entries = new List<StorageEntry>(BatchSize);
        var errors = new List<ScanIssue>(8);
        var timer = Stopwatch.StartNew();
        long id = 1;
        long files = 0, directories = 0, allocated = 0, issues = 0, linksSkipped = 0;
        int iterations = 0;
        var root = new StorageEntry(id, 0, scan.Root, scan.Root, "directory", 0, 0, false, "Other", null, null, null);
        var stack = new Stack<(Folder Folder, IEnumerator<DirectoryItem> Enumerator)>();
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var batches = Channel.CreateBounded<Batch>(new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true });
        var save = WriteBatchesAsync();
        try
        {
            Open(new(root, null));
            while (stack.TryPeek(out var frame))
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var folder = frame.Folder;
                var hasEntry = false;
                try { hasEntry = frame.Enumerator.MoveNext(); }
                catch (Exception ex) when (IsFileError(ex) && folder.Entry.ParentId != 0)
                {
                    Report(folder.Entry.Path, ex.Message);
                }

                if (!hasEntry)
                {
                    stack.Pop().Enumerator.Dispose();
                    entries.Add(folder.Entry with { LogicalBytes = folder.Logical, AllocatedBytes = folder.Allocated });
                    directories++;
                    if (stack.TryPeek(out var parent))
                    {
                        parent.Folder.Logical += folder.Logical;
                        parent.Folder.Allocated += folder.Allocated;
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
            var enumerator = new FileSystemEnumerable<DirectoryItem>(folder.Entry.Path,
                static (ref FileSystemEntry entry) => new(entry.FileName.ToString(), entry.Attributes), options).GetEnumerator();
            stack.Push((folder, enumerator));
        }

        void Index(Folder folder, DirectoryItem item)
        {
            if ((item.Attributes & WindowsStorage.SkippedAttributes) != 0)
            {
                linksSkipped++;
                return;
            }
            var path = Path.Join(folder.Entry.Path, item.Name);
            var hidden = folder.Entry.Hidden || (item.Attributes & FileAttributes.Hidden) != 0;
            if ((item.Attributes & FileAttributes.Directory) != 0)
            {
                if (path.Equals(excludedDirectory, StringComparison.OrdinalIgnoreCase)) return;
                var owner = attribution.Owner(path, folder.Owner);
                var entry = new StorageEntry(++id, folder.Entry.Id, item.Name, path, "directory", 0, 0,
                    hidden, attribution.DirectoryCategory(path, item.Name, owner, folder.Entry.Category),
                    owner?.ApplicationId, owner?.Component, owner?.Confidence);
                try { Open(new(entry, owner)); }
                catch (Exception ex) when (IsFileError(ex))
                {
                    Report(path, ex.Message);
                    entries.Add(entry);
                    directories++;
                }
                return;
            }
            if (!WindowsStorage.TryMeasure(path, item.Attributes, out var measured, out var reason))
            {
                Report(path, reason);
                return;
            }
            var shared = measured.Identity.HasValue;
            var duplicateLink = measured.Identity is { } identity && !hardLinks.Add(identity);
            var counted = duplicateLink ? 0 : measured.Allocated;
            var fileOwner = shared ? null : folder.Owner;
            var category = shared ? "Shared files" : attribution.FileCategory(path, item.Name, folder.Entry.Category);
            entries.Add(new(++id, folder.Entry.Id, item.Name, path, "file", measured.Logical, counted, hidden,
                category, fileOwner?.ApplicationId, fileOwner?.Component, fileOwner?.Confidence));
            folder.Logical += measured.Logical;
            folder.Allocated += counted;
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
                    writer.Save(batch.Entries, batch.Issues, lifetime.Token);
            }
            catch
            {
                lifetime.Cancel();
                throw;
            }
        }

        void Report(string path, string reason)
        {
            if (++issues <= 200) errors.Add(new(path, reason));
        }

        ScanStatus Snapshot() => scan with
        {
            Files = files, Directories = directories, AllocatedBytes = allocated, Issues = issues, ReparsePoints = linksSkipped
        };
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or System.Security.SecurityException;
}
