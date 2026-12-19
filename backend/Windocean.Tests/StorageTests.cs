using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Windocean;
using Xunit;

namespace Windocean.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string temporary = Directory.CreateTempSubdirectory("windocean-test-").FullName;

    [Fact]
    public void DirectorySelectionLoadsThePageContainingTheEntry()
    {
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        const string root = @"W:\";
        var scan = NewScan(root);
        store.Create(scan, new DriveSummary(root, "Fixture", "NTFS", 1000, 900));
        var entries = Enumerable.Range(2, 205)
            .Select(id => new StorageEntry(id, 1, $"folder{id}", $@"W:\folder{id}", "directory",
                0, 0, false, "Other", null, null, null))
            .ToList();
        entries.Add(new(1, 0, "disk", root, "directory", 128, 128, false, "Other", null, null, null));
        entries.Add(new(207, 1, "large.dat", @"W:\large.dat", "file", 128, 128, false, "Other", null, null, null));
        store.SaveBatch(scan.Id, entries, []);

        var page = Assert.IsType<DirectoryContents>(store.Directory(scan.Id, 1, 200, 0, selectedId: 207));
        Assert.Equal(200, page.Offset);
        Assert.Contains(page.Entries, entry => entry.Id == 207);
    }

    [Fact]
    public void TreemapUsesTheSelectedFoldersAllocationAndImmediateChildren()
    {
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        const string root = @"W:\";
        var scan = NewScan(root);
        store.Create(scan, new DriveSummary(root, "Fixture", "NTFS", 1000, 900));
        store.SaveBatch(scan.Id,
        [
            Entry(1, 0, root, "directory", 100),
            Entry(2, 1, @"W:\data", "directory", 70),
            Entry(3, 1, @"W:\root.bin", "file", 30),
            Entry(4, 2, @"W:\data\secondary.bin", "file", 10),
            Entry(5, 2, @"W:\data\largest.bin", "file", 60),
            Entry(6, 2, @"W:\data\empty.bin", "file", 0)
        ], []);

        var map = Assert.IsType<TreemapContents>(store.Treemap(scan.Id, 2, 1));
        Assert.Equal(70, map.Directory.AllocatedBytes);
        Assert.Equal(5, Assert.Single(map.Entries).Id);
        Assert.Equal(10, map.RemainingBytes);
        Assert.Equal(new long[] { 5, 3, 4, 6 }, store.Search(scan.Id, new(), 10, 0).Select(file => file.Id));
        Assert.Null(store.Treemap(scan.Id, 5, 10));

        static StorageEntry Entry(long id, long parent, string path, string kind, long bytes) =>
            new(id, parent, Path.GetFileName(path), path, kind, bytes, bytes, false, "Other", null, null, null);
    }

    [Fact]
    public async Task DeleteScannedFileChecksTheIndexedFileBeforeDeleting()
    {
        var target = Directory.CreateDirectory(Path.Join(temporary, "fixture")).FullName;
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        var kept = Path.Join(target, "replaced.bin");
        var removed = Path.Join(target, "remove.bin");
        File.WriteAllBytes(kept, new byte[8192]);
        File.WriteAllBytes(removed, new byte[4096]);
        var session = new StorageSession(index);
        var scan = await session.ScanAsync(WindowsStorage.GetScope(target, index), null, CancellationToken.None);
        Assert.Equal("completed", scan.Status);
        var files = session.Store.Search(scan.Id, new(), 10, 0);
        var stale = Assert.Single(files, file => file.Path == kept);
        var current = Assert.Single(files, file => file.Path == removed);
        File.Move(kept, Path.Join(target, "original.bin"));
        File.WriteAllBytes(kept, new byte[8192]);
        File.SetLastWriteTimeUtc(kept, new DateTime(stale.ModifiedTicks, DateTimeKind.Utc));

        Assert.Throws<IOException>(() => WindowsStorage.DeleteScannedFile(stale));
        Assert.True(File.Exists(kept));
        Assert.Throws<IOException>(() => WindowsStorage.DeleteScannedFile(current with { Identity = null }));
        Assert.True(File.Exists(removed));
        WindowsStorage.DeleteScannedFile(current);
        Assert.False(File.Exists(removed));
        session.Store.RecordDeletedFile(scan.Id, current.Id);
        Assert.Contains(current.Id, new StorageSession(index).Store.DeletedFileIds(scan.Id));
        Assert.Contains(session.Store.Search(scan.Id, new(), 10, 0), file => file.Path == removed);
        var refreshed = await session.ScanAsync(WindowsStorage.GetScope(target, index), null, CancellationToken.None);
        Assert.Equal("completed", refreshed.Status);
        Assert.Empty(session.Store.DeletedFileIds(scan.Id));
        Assert.DoesNotContain(session.Store.Search(refreshed.Id, new(), 10, 0), file => file.Path == removed);
    }

    [Fact]
    public async Task ScanIndexesHiddenEntriesAndCountsHardLinksOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(temporary, "disk")).FullName;
        var hidden = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        File.SetAttributes(hidden, FileAttributes.Hidden);
        var appDirectory = Directory.CreateDirectory(Path.Combine(hidden, "ExampleApp")).FullName;
        var original = Path.Combine(appDirectory, "original.bin");
        var copy = Path.Combine(appDirectory, "alias.bin");
        File.WriteAllBytes(original, new byte[64 * 1024]);
        Assert.True(CreateHardLinkW(copy, original, IntPtr.Zero));
        File.WriteAllBytes(Path.Combine(appDirectory, "application.bin"), new byte[24 * 1024]);
        var rules = Directory.CreateDirectory(Path.Combine(temporary, "rules")).FullName;
        File.WriteAllText(Path.Combine(rules, "example.json"), JsonSerializer.Serialize(new[]
        {
            new AppRule("example", "Example", "Fixture", [], [new(appDirectory, "Installation")])
        }));
        var store = new ScanStore(Path.Combine(temporary, "index.sqlite"));
        var scan = NewScan(root);
        var drive = new DriveSummary(root, "Fixture", "NTFS", 1_000_000, 500_000);
        store.Create(scan, drive);

        var measured = await new DriveScanner(store, rules, Path.Combine(root, "excluded"))
            .RunAsync(scan, _ => { }, CancellationToken.None);
        store.Finish(measured with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") }, drive);

        var files = store.Files(scan.Id, "large", 100, 0);
        Assert.Equal(3, files.Count);
        var aliases = files.Where(item => item.Name is "original.bin" or "alias.bin").ToArray();
        Assert.Single(aliases, item => item.AllocatedBytes > 0);
        Assert.All(aliases, item => Assert.Equal(64 * 1024, item.LogicalBytes));
        var hiddenFiles = store.Files(scan.Id, "hidden", 100, 0);
        Assert.Equal(3, hiddenFiles.Count);
        Assert.All(hiddenFiles, entry => Assert.Equal("file", entry.Kind));
        Assert.Equal(files.Sum(item => item.AllocatedBytes), store.Directory(scan.Id, 1, 100, 0)!.Directory.AllocatedBytes);
        Assert.Equal(measured.AllocatedBytes, store.Categories(scan.Id).Sum(item => item.Bytes));
        var app = store.Application(scan.Id, "example")!;
        Assert.Equal(2, app.Entries.Count);
        Assert.Equal(app.Application.AllocatedBytes, app.Application.InstallationBytes);
        Assert.Equal("Medium", Assert.Single(app.Components).Confidence);
        Assert.StartsWith("Known app path:", app.Entries[0].Evidence);
        Assert.Contains("Multiple hard links", aliases.Single(entry => entry.AllocatedBytes > 0).Evidence);
    }

    [Fact]
    public async Task ScanIndexesLongPathsAndExcludesIndexDirectoryWithTrailingSeparator()
    {
        var root = Directory.CreateDirectory(Path.Combine(temporary, "disk")).FullName;
        var index = Directory.CreateDirectory(Path.Join(root, "index")).FullName;
        var longFolder = root;
        for (var i = 0; i < 7; i++)
            longFolder = Directory.CreateDirectory(Path.Join(longFolder, new string('a', 45))).FullName;
        var file = Path.Join(longFolder, "long.bin");
        File.WriteAllBytes(file, new byte[8192]);
        File.WriteAllBytes(Path.Join(index, "exclude.bin"), new byte[8192]);
        var store = new ScanStore(Path.Join(index, "storage.sqlite"));
        var scan = NewScan(root);
        var drive = new DriveSummary(root, "Fixture", "NTFS", 100_000, 50_000);
        store.Create(scan, drive);

        var measured = await new DriveScanner(store, Path.Join(temporary, "missing-rules"), index + "\\")
            .RunAsync(scan, _ => { }, CancellationToken.None);
        store.Finish(measured with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") }, drive);

        Assert.Equal(file, Assert.Single(store.Files(scan.Id, "all", 10, 0)).Path);
        Assert.Equal("Windocean index", Assert.Single(store.GetOverview(root, null).Issues).Reason);
        Assert.Equal(0, measured.Issues);
    }

    [Fact]
    public async Task ScanMeasuresCompactOsPayload()
    {
        var root = Directory.CreateDirectory(Path.Combine(temporary, "disk")).FullName;
        var file = Path.Join(root, "fixture.bin");
        File.WriteAllBytes(file, Enumerable.Repeat((byte)7, 512 * 1024).ToArray());
        var options = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "compact.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "/C", "/F", "/EXE:LZX", file }) options.ArgumentList.Add(argument);
        using var compact = Process.Start(options)!;
        var output = await compact.StandardOutput.ReadToEndAsync();
        await compact.WaitForExitAsync();
        Assert.Equal(0, compact.ExitCode);
        uint providerInfoSize = 0;
        var result = WofIsExternalFile(file, out var external, out var provider, IntPtr.Zero, ref providerInfoSize);
        Assert.True(result == 0 && external && provider == 2, $"CompactOS fixture was not created. {output}");
        var low = GetCompressedFileSizeW(file, out var high);
        var compressedSize = (long)(((ulong)high << 32) | low);
        Assert.InRange(compressedSize, 1, 512 * 1024 - 1);

        var store = new ScanStore(Path.Join(temporary, "compact.sqlite"));
        var scan = NewScan(root);
        store.Create(scan, new(root, "Fixture", "NTFS", 100_000_000, 50_000_000));
        var measured = await new DriveScanner(store, Path.Join(temporary, "rules"), "")
            .RunAsync(scan, _ => { }, CancellationToken.None);

        Assert.Equal(0, measured.Issues);
        Assert.Equal(0, measured.ReparsePoints);
        var entry = Assert.Single(store.Files(scan.Id, "all", 10, 0));
        Assert.Equal(512 * 1024, entry.LogicalBytes);
        Assert.Equal(compressedSize, entry.AllocatedBytes);
    }

    [Fact]
    public void AttributionLoadsValidWildcardRulesAlongsideMalformedFiles()
    {
        var rules = Directory.CreateDirectory(Path.Join(temporary, "rules")).FullName;
        var profiles = Path.Join(temporary, "Profiles");
        var cache = Directory.CreateDirectory(Path.Join(profiles, "Profile 2", "Cache")).FullName;
        File.WriteAllText(Path.Join(rules, "broken.json"), "{");
        File.WriteAllText(Path.Join(rules, "invalid.json"), "[{\"id\":\"missing-paths\"}]");
        File.WriteAllText(Path.Join(rules, "valid.json"), JsonSerializer.Serialize(new[]
        {
            new AppRule("browser-fixture", "Browser Fixture", "Fixture", [],
                [new(profiles, "Profiles"), new(Path.Join(profiles, "*", "Cache"), "Cache")])
        }));

        var attribution = new Attribution(rules);
        var owner = attribution.ScopeOwner(cache);
        Assert.Equal("browser-fixture", owner?.ApplicationId);
        Assert.Equal("Cache", owner?.Component);
        Assert.Equal("Caches & temporary", attribution.DirectoryCategory(cache, "Cache", owner, "Other"));
        Assert.DoesNotContain(new Attribution(Path.Join(temporary, "missing-rules")).Applications, app => app.Id == "browser-fixture");
    }

    [Fact]
    public void NewCompletedIndexReplacesDetailsButPreservesHistory()
    {
        var store = new ScanStore(Path.Combine(temporary, "history.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 1000, 700);
        var first = NewScan(drive.Root);
        var second = NewScan(drive.Root);
        var folder = new StorageEntry(1, 0, drive.Root, drive.Root, "directory", 0, 0, false, "Other", null, null, null);
        store.Create(first, drive);
        store.SaveBatch(first.Id, [folder, new(2, 1, "before", @"F:\before", "file", 9, 9, false, "Other", null, null, null)],
            [new(@"F:\unreadable", "Fixture issue")]);
        store.Finish(first with { Status = "completed", FinishedAt = "2026-11-27T00:00:00Z" }, drive);
        store.Create(second, drive);
        store.SaveBatch(second.Id, [folder], []);
        store.Finish(second with { Status = "completed", FinishedAt = "2026-11-28T00:00:00Z" }, drive with { FreeBytes = 600 });

        Assert.Null(store.Directory(first.Id, 1, 10, 0));
        Assert.Empty(store.Categories(first.Id));
        Assert.NotNull(store.Directory(second.Id, 1, 10, 0));
        Assert.Equal(second.Id, store.Latest(drive.Root)!.Id);
        Assert.Equal(new long[] { 700, 600 }, store.History(drive.Root).Select(point => point.FreeBytes));
        Assert.Empty(store.Applications(second.Id, 10, measuredOnly: true));
    }

    [Fact]
    public void ReopeningDiscardsPartialIndexAndReclaimsPages()
    {
        var filename = Path.Combine(temporary, "recovery.sqlite");
        using (var legacy = new SqliteConnection($"Data Source={filename};Pooling=False"))
        {
            legacy.Open();
            using var seed = legacy.CreateCommand();
            seed.CommandText = """
                PRAGMA auto_vacuum = NONE;
                PRAGMA journal_mode = WAL;
                CREATE TABLE settings (name TEXT PRIMARY KEY, value INTEGER NOT NULL);
                INSERT INTO settings (name, value) VALUES ('snapshotRetention', 5);
                """;
            seed.ExecuteNonQuery();
        }
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var store = new ScanStore(filename);
        Assert.Equal(5, store.SnapshotRetention());
        var baseline = NewScan(drive.Root);
        store.Create(baseline, drive);
        store.Finish(baseline with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") }, drive);
        var partial = NewScan(drive.Root) with { Status = "running" };
        store.Create(partial, drive);
        var payload = new string('x', 2048);
        store.SaveBatch(partial.Id, Enumerable.Range(1, 1500)
            .Select(i => new StorageEntry(i, 0, $"file-{i}", payload, "file", 1, 1, false, "Other", null, null, null)).ToArray(),
            [new(@"F:\partial", "Fixture issue")]);
        SqliteConnection.ClearAllPools();
        var peakBytes = new FileInfo(filename).Length;

        store = new ScanStore(filename);

        Assert.Equal("interrupted", store.Status(partial.Id)!.Status);
        Assert.Empty(store.Files(partial.Id, "all", 10, 0));
        Assert.Equal(baseline.Id, store.Latest(drive.Root)!.Id);
        using var db = new SqliteConnection($"Data Source={filename}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM scanIssues";
        Assert.Equal(0L, command.ExecuteScalar());
        command.CommandText = "PRAGMA auto_vacuum;";
        Assert.Equal(2L, command.ExecuteScalar());
        Assert.True(new FileInfo(filename).Length < peakBytes / 2);
    }

    [Fact]
    public void SnapshotDetectsRenameAndSuppressesChangedCoverage()
    {
        var store = new ScanStore(Path.Combine(temporary, "snapshots.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");
        var first = Save("before.bin", 4096, "unchanged");
        var second = Save("after.bin", 8192, "unchanged");
        var third = Save("after.bin", 8192, "changed");

        var comparison = store.Comparison(second.Id)!;
        Assert.Equal(first.Id, comparison.PreviousId);
        Assert.Null(comparison.Limitation);
        Assert.Equal(4096, comparison.NetAllocatedBytes);
        Assert.Equal(1, comparison.Renamed);
        Assert.Equal(1, comparison.Resized);
        Assert.Equal("Renamed", Assert.Single(store.Changes(second.Id)).Kind);
        Assert.Equal(4096, store.Growth(second.Id).Single(growth => growth.Dimension == "Owner").Bytes);
        Assert.Contains("excluded paths changed", store.Comparison(third.Id)!.Limitation);
        Assert.Empty(store.Changes(third.Id));

        ScanStatus Save(string name, long bytes, string coverage)
        {
            var scan = NewScan(drive.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "rules-fixture", coverage);
            store.SaveBatch(scan.Id,
                [new(2, 1, name, Path.Join(drive.Root, name), "file", bytes, bytes, true, "Other", null, null, null,
                    Attributes: (long)FileAttributes.System, Identity: "file-fixture")], []);
            var matches = store.Search(scan.Id, new FileQuery(Mode: "system", Extension: ".bin", MinimumBytes: 4096), 10, 0);
            Assert.Equal(name, Assert.Single(matches).Name);
            store.Finish(scan with
            {
                Status = "completed",
                FinishedAt = DateTimeOffset.UtcNow.ToString("O"),
                AllocatedBytes = bytes
            }, drive);
            return scan;
        }
    }

    [Fact]
    public async Task ScanReportsSparseAndCompressedAllocation()
    {
        var root = Directory.CreateDirectory(Path.Combine(temporary, "disk")).FullName;
        var sparse = Path.Combine(root, "sparse.bin");
        var compressed = Path.Combine(root, "compressed.bin");
        using (var file = File.Create(sparse))
        {
            Assert.True(DeviceIoControl(file.SafeFileHandle, 0x000900c4, null, 0, IntPtr.Zero, 0, out _, IntPtr.Zero),
                $"FSCTL_SET_SPARSE failed with {Marshal.GetLastPInvokeError()}");
            file.Write(new byte[4096]);
            file.SetLength(64 * 1024 * 1024);
        }
        var repetitive = new byte[1024 * 1024];
        Array.Fill(repetitive, (byte)7);
        File.WriteAllBytes(compressed, repetitive);
        using (var file = new FileStream(compressed, FileMode.Open, FileAccess.ReadWrite))
        {
            Assert.True(DeviceIoControl(file.SafeFileHandle, 0x0009c040, [2, 0], 2, IntPtr.Zero, 0, out _, IntPtr.Zero),
                $"FSCTL_SET_COMPRESSION failed with {Marshal.GetLastPInvokeError()}");
        }
        Assert.True(File.GetAttributes(compressed).HasFlag(FileAttributes.Compressed));
        var store = new ScanStore(Path.Combine(temporary, "sizes.sqlite"));
        var scan = NewScan(root);
        var drive = new DriveSummary(root, "Fixture", "NTFS", 100_000_000, 50_000_000);
        store.Create(scan, drive);

        var measured = await new DriveScanner(store, Directory.CreateDirectory(Path.Combine(temporary, "rules")).FullName, "")
            .RunAsync(scan, _ => { }, CancellationToken.None);
        store.Finish(measured with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") }, drive);

        var files = store.Files(scan.Id, "large", 10, 0);
        Assert.Equal(2, files.Count);
        Assert.Equal(0, measured.Issues);
        foreach (var item in files)
        {
            var low = GetCompressedFileSizeW(item.Path, out var high);
            Assert.True(low != uint.MaxValue || Marshal.GetLastPInvokeError() == 0);
            Assert.Equal(((long)high << 32) | low, item.AllocatedBytes);
            Assert.Equal(new FileInfo(item.Path).Length, item.LogicalBytes);
            if (item.Path == sparse) Assert.InRange(item.AllocatedBytes, 1, item.LogicalBytes - 1);
        }
        Assert.Equal(files.Sum(item => item.AllocatedBytes), store.Directory(scan.Id, 1, 10, 0)!.Directory.AllocatedBytes);
    }

    [Fact]
    public void OrdinaryFileMetadataMatchesWindowsHandleMeasurements()
    {
        var directory = Directory.CreateDirectory(Path.Combine(temporary, new string('a', 120), new string('b', 120))).FullName;
        foreach (var length in new[] { 0, 17, 8193 })
        {
            var path = Path.Combine(directory, $"fixture-測定-{length}.bin");
            File.WriteAllBytes(path, new byte[length]);
            using var handle = File.OpenHandle(path, share: FileShare.ReadWrite | FileShare.Delete);
            Assert.True(GetFileInformationByHandleEx(handle, 1, out var expected, (uint)Marshal.SizeOf<StandardInfo>()));

            Assert.True(WindowsStorage.TryMeasure(path, File.GetAttributes(path), out var actual, out var reason), reason);
            Assert.Equal(expected.EndOfFile, actual.Logical);
            Assert.Equal(expected.AllocationSize, actual.Allocated);
            Assert.Null(actual.Identity);
        }
    }

    [Fact]
    public void ExistingIndexesGetApplicationTotalsWithoutRescanning()
    {
        var filename = Path.Combine(temporary, "upgrade.sqlite");
        var store = new ScanStore(filename);
        var drive = new DriveSummary(@"Q:\", "Fixture", "NTFS", 100_000, 50_000);
        var scan = NewScan(drive.Root);
        store.Create(scan, drive);
        store.SaveApplications(scan.Id, [new("example", "Example", "Fixture", "Registry"), new("empty", "Empty", "", "Registry")]);
        store.SaveBatch(scan.Id, [
            new(2, 1, "installation.bin", @"Q:\installation.bin", "file", 4500, 8192, false, "Applications", "example", "Installation", "High"),
            new(3, 1, "cache.bin", @"Q:\cache.bin", "file", 1000, 4096, false, "Caches & temporary", "example", "Cache", "High")
        ], []);
        store.Finish(scan with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") }, drive);

        using (var db = new SqliteConnection($"Data Source={filename}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = """
                DROP TABLE applicationFootprints;
                DROP INDEX entry_developer_size;
                DROP INDEX entry_cache_size;
                PRAGMA user_version = 0;
                """;
            command.ExecuteNonQuery();
        }

        store = new ScanStore(filename);
        var applications = store.GetOverview(drive.Root, null).Applications;
        var application = applications[0];
        Assert.Equal("example", application.Id);
        Assert.Equal(12288, application.AllocatedBytes);
        Assert.Equal(8192, application.InstallationBytes);
        Assert.Equal(2, application.Files);
        Assert.Single(applications);
        Assert.Equal(0, store.Applications(scan.Id, 10)[1].Files);
        Assert.Equal(4096, store.Application(scan.Id, "example")!.Components.Single(item => item.Component == "Cache").Bytes);
        Assert.Equal("cache.bin", Assert.Single(store.Files(scan.Id, "cache", 10, 0)).Name);
        Assert.Equal(12288, new ScanStore(filename).Applications(scan.Id, 10)[0].AllocatedBytes);
    }

    [Fact]
    public async Task FailedBatchRollsBackAndPropagatesToScan()
    {
        var root = Directory.CreateDirectory(Path.Combine(temporary, "disk")).FullName;
        File.WriteAllBytes(Path.Combine(root, "fixture.bin"), new byte[4096]);
        var store = new ScanStore(Path.Combine(temporary, "failure.sqlite"));
        var scan = NewScan(root);
        store.Create(scan, new(root, "Fixture", "NTFS", 100_000, 50_000));
        store.SaveBatch(scan.Id, [new(1, 0, root, root, "directory", 0, 0, false, "Other", null, null, null)], []);
        var scanner = new DriveScanner(store, Directory.CreateDirectory(Path.Combine(temporary, "rules")).FullName, "");

        var failure = await Assert.ThrowsAsync<SqliteException>(() => scanner.RunAsync(scan, _ => { }, CancellationToken.None));

        Assert.Equal(19, failure.SqliteErrorCode);
        Assert.Empty(store.Files(scan.Id, "large", 10, 0));
        Assert.NotNull(store.Directory(scan.Id, 1, 10, 0));
    }

    private static ScanStatus NewScan(string root) => new(Guid.NewGuid().ToString("N"), root, "queued",
        DateTimeOffset.UtcNow.ToString("O"), null, 0, 0, 0, 0, 0, null);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(temporary, recursive: true);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string newName, string existingName, IntPtr securityAttributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[]? input, uint inputSize,
        IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    [DllImport("wofutil.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WofIsExternalFile(string path, [MarshalAs(UnmanagedType.Bool)] out bool isExternal,
        out uint provider, IntPtr info, ref uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out StandardInfo info, uint size);
}
