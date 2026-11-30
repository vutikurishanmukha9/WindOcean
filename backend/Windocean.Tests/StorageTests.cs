using System.Runtime.InteropServices;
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
    public async Task ScanIndexesHiddenEntriesAndCountsHardLinksOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateDirectory(Path.Combine(temporary, "disk")).FullName;
        var hidden = Directory.CreateDirectory(Path.Combine(root, "private")).FullName;
        File.SetAttributes(hidden, FileAttributes.Hidden);
        var original = Path.Combine(root, "original.bin");
        var copy = Path.Combine(hidden, "alias.bin");
        File.WriteAllBytes(original, new byte[64 * 1024]);
        Assert.True(CreateHardLinkW(copy, original, IntPtr.Zero));
        var appDirectory = Directory.CreateDirectory(Path.Combine(root, "ExampleApp")).FullName;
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
        Assert.Equal(2, store.Files(scan.Id, "hidden", 100, 0).Count);
        Assert.Equal(files.Sum(item => item.AllocatedBytes), store.Directory(scan.Id, 1, 100, 0)!.Directory.AllocatedBytes);
        Assert.Equal(measured.AllocatedBytes, store.Categories(scan.Id).Sum(item => item.Bytes));
        var app = store.Application(scan.Id, "example")!;
        Assert.Single(app.Entries);
        Assert.Equal(app.Application.AllocatedBytes, app.Application.InstallationBytes);
        Assert.Equal("High", Assert.Single(app.Components).Confidence);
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
        store.SaveBatch(first.Id, [folder], []);
        store.Finish(first with { Status = "completed", FinishedAt = "2026-11-27T00:00:00Z" }, drive);
        store.Create(second, drive);
        store.SaveBatch(second.Id, [folder], []);
        store.Finish(second with { Status = "completed", FinishedAt = "2026-11-28T00:00:00Z" }, drive with { FreeBytes = 600 });

        Assert.Null(store.Directory(first.Id, 1, 10, 0));
        Assert.NotNull(store.Directory(second.Id, 1, 10, 0));
        Assert.Equal(second.Id, store.Latest(drive.Root)!.Id);
        Assert.Equal(new long[] { 700, 600 }, store.History(drive.Root).Select(point => point.FreeBytes));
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
        Assert.Equal(0, applications[1].Files);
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
