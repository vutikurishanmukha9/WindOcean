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
        var withPreview = Assert.IsType<TreemapContents>(store.Treemap(scan.Id, 1, 2, 1, 1));
        Assert.Equal(new long[] { 2, 3 }, withPreview.Entries.Select(entry => entry.Id));
        var preview = Assert.Single(withPreview.Previews).Value;
        Assert.Equal(5, Assert.Single(preview.Entries).Id);
        Assert.Equal(10, preview.RemainingBytes);

        static StorageEntry Entry(long id, long parent, string path, string kind, long bytes) =>
            new(id, parent, Path.GetFileName(path), path, kind, bytes, bytes, false, "Other", null, null, null);
    }

    [Theory]
    [InlineData(1000, 290)]
    [InlineData(300, 470)]
    public void TreemapTilesKeepTheirProportionsWithoutOverlapping(double width, double height)
    {
        long[] weights = [811, 97, 39, 18, 16, 11, 6, 2];
        var bounds = new System.Windows.Rect(7, 13, width, height);
        var rectangles = TreemapLayout.Squarify(weights, bounds);
        var total = weights.Sum();
        for (var i = 0; i < rectangles.Length; i++)
        {
            var tile = rectangles[i];
            Assert.True(tile.Width > 0 && tile.Height > 0);
            Assert.Equal(weights[i] / (double)total, tile.Width * tile.Height / (width * height), 7);
            Assert.InRange(tile.Left, bounds.Left - 1e-7, bounds.Right);
            Assert.InRange(tile.Top, bounds.Top - 1e-7, bounds.Bottom);
            Assert.InRange(tile.Right, bounds.Left, bounds.Right + 1e-7);
            Assert.InRange(tile.Bottom, bounds.Top, bounds.Bottom + 1e-7);
            for (var j = 0; j < i; j++)
            {
                var overlap = System.Windows.Rect.Intersect(tile, rectangles[j]);
                Assert.True(overlap.IsEmpty || overlap.Width * overlap.Height < 1e-6);
            }
        }
    }

    [Fact]
    public void TreemapSkipsInvalidWeightsWithoutMovingThePositiveTiles()
    {
        var bounds = new System.Windows.Rect(7, 13, 400, 240);
        var mixed = TreemapLayout.Squarify([0, 100, -2, 50, 0], bounds);
        var reference = TreemapLayout.Squarify([100, 50], bounds);
        Assert.Equal(reference, new[] { mixed[1], mixed[3] });
        Assert.All(new[] { mixed[0], mixed[2], mixed[4] }, tile => Assert.False(TreemapLayout.IsDrawable(tile)));
        Assert.Empty(TreemapLayout.Squarify([], bounds));
        Assert.All(TreemapLayout.Squarify([0, -3], bounds), tile => Assert.False(TreemapLayout.IsDrawable(tile)));
        Assert.All(TreemapLayout.Squarify([100, 50], new(0, 0, 0, 240)), tile => Assert.False(TreemapLayout.IsDrawable(tile)));
        Assert.All(TreemapLayout.Squarify([100], new(0, 0, double.PositiveInfinity, 240)), tile => Assert.False(TreemapLayout.IsDrawable(tile)));
    }

    [Fact]
    public async Task FolderEnumerationFailureKeepsMeasuredFilesAndMarksAncestorCoveragePartial()
    {
        var root = Directory.CreateDirectory(Path.Join(temporary, "disk")).FullName;
        var nested = Directory.CreateDirectory(Path.Join(root, "nested")).FullName;
        File.WriteAllBytes(Path.Join(nested, "measured.bin"), new byte[65_536]);
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        var store = new ScanStore(Path.Join(index, "storage.sqlite"));
        var scope = WindowsStorage.GetScope(root, index);
        var scan = NewScan(root);
        store.CreateScoped(scan, scope);
        var scanner = new DriveScanner(store, null, index);
        var measured = await scanner.RunAsync(scan, _ => { }, CancellationToken.None, null, [], path =>
            (path == root ? new[] { new DriveScanner.DirectoryItem("nested", FileAttributes.Directory) } : Incomplete()).GetEnumerator());
        store.Finish(measured with { Status = "completed", FinishedAt = DateTimeOffset.UtcNow.ToString("O") }, scope.Drive);

        Assert.Equal(1, measured.Files);
        Assert.Equal(1, measured.Issues);
        var folders = store.Directory(scan.Id, 1, 10, 0)!;
        Assert.Equal(measured.AllocatedBytes, folders.Directory.AllocatedBytes);
        Assert.Equal(1, folders.Directory.UnmeasuredFiles);
        Assert.Equal(1, Assert.Single(folders.Entries).UnmeasuredFiles);

        var failed = NewScan(root);
        store.CreateScoped(failed, scope);
        var error = await Assert.ThrowsAsync<IOException>(() => scanner.RunAsync(failed, _ => { }, CancellationToken.None,
            null, [], path => path == root ? FailsAtRoot().GetEnumerator() : Enumerable.Empty<DriveScanner.DirectoryItem>().GetEnumerator()));
        Assert.Contains("scan location", error.Message);
        Assert.Equal(scan.Id, store.GetOverview(root, null).Scan?.Id);

        static IEnumerable<DriveScanner.DirectoryItem> Incomplete()
        {
            yield return new("measured.bin", FileAttributes.Normal);
            throw new IOException("Unavailable after the first item.");
        }

        static IEnumerable<DriveScanner.DirectoryItem> FailsAtRoot()
        {
            yield return new("nested", FileAttributes.Directory);
            throw new IOException("Root enumeration interrupted.");
        }
    }

    [Fact]
    public void CoverageDigestCountsRepeatedEntriesWithoutDependingOnEnumerationOrder()
    {
        byte[] first = [0, 0xff];
        byte[] second = [0, 1];
        var forward = new byte[2];
        DriveScanner.AddCoverageDigest(forward, first);
        DriveScanner.AddCoverageDigest(forward, second);
        DriveScanner.AddCoverageDigest(forward, first);
        var backward = new byte[2];
        DriveScanner.AddCoverageDigest(backward, first);
        DriveScanner.AddCoverageDigest(backward, first);
        DriveScanner.AddCoverageDigest(backward, second);
        Assert.Equal(backward, forward);
        Assert.Equal(new byte[] { 1, 0xff }, forward);
    }

    [Fact]
    public void RecycleBinRejectsInvalidShellIdentifierLengths()
    {
        var identity = Marshal.AllocCoTaskMem(4);
        try
        {
            Marshal.WriteInt32(identity, 0x01020304);
            Assert.Null(WindowsRecycleBin.EncodeIdentifier(identity, 0));
            Assert.Null(WindowsRecycleBin.EncodeIdentifier(identity, 65_537));
            Assert.Null(WindowsRecycleBin.EncodeIdentifier(IntPtr.Zero, 4));
            Assert.Equal(Convert.ToBase64String(BitConverter.GetBytes(0x01020304)), WindowsRecycleBin.EncodeIdentifier(identity, 4));
        }
        finally { Marshal.FreeCoTaskMem(identity); }
    }

    [Fact]
    public void SystemStorageShowsMeasuredPortionsAndKeepsDeniedLocationsUnknown()
    {
        const string root = @"E:\";
        const string windows = @"E:\Windows";
        const string programFiles = @"E:\Program Files";
        var drive = new DriveSummary(root, "Windows", "NTFS", 1_000_000, 500_000);
        var store = new ScanStore(Path.Combine(temporary, "system-storage.sqlite"));
        var scan = NewScan(root);
        store.CreateScoped(scan, new(drive, root, "volume"));
        var issues = new ScanIssue[]
        {
            new(@"E:\Windows\WinSxS\sealed", "Access denied"),
            new(@"E:\Program Files\WindowsApps", "Access denied"),
            new(@"E:\Windows\ServiceProfiles\LocalService", "Access denied")
        };
        store.SaveBatch(scan.Id,
            [Folder(1, 0, root, 41_000, 8_500), Folder(2, 1, windows, 40_000, 8_000),
             Folder(3, 2, @"E:\Windows\WinSxS", 40_000, 8_000), Folder(4, 1, programFiles, 0, 0),
             Folder(5, 4, @"E:\Program Files\WindowsApps", 0, 0),
             Folder(6, 2, @"E:\Windows\SoftwareDistribution", 0, 0),
             Folder(7, 6, @"E:\Windows\SoftwareDistribution\Download", 0, 0),
             new(8, 1, "pagefile.sys", @"E:\pagefile.sys", "file", 500, 500, true, "System", null, null, null)], issues);
        var completed = scan with { Status = "completed", FinishedAt = DateTime.UtcNow.ToString("O"), Issues = issues.Length };
        store.Finish(completed, drive);
        var overview = store.GetOverview(root, null);
        var results = store.ReadSystemStorage(overview.Scan!, overview.Issues, SystemStorage.ForScope(root, windows, programFiles));
        var storeFolder = Assert.Single(results, row => row.Name.Contains("WinSxS"));
        Assert.Equal("Measured portion", storeFolder.Coverage);
        Assert.Equal(40_000, storeFolder.LogicalBytes);
        Assert.Equal(8_000, storeFolder.MeasuredBytes);
        var updates = Assert.Single(results, row => row.Name.Contains("Update"));
        Assert.Equal(0, updates.MeasuredBytes);
        Assert.Equal("Measured in scan", updates.Coverage);
        Assert.Equal(500, Assert.Single(results, row => row.Name == "Paging file").MeasuredBytes);
        Assert.Equal("Not observed", Assert.Single(results, row => row.Name == "Previous Windows installation").Coverage);
        foreach (var name in new[] { "Protected Store and Xbox apps", "LocalService temporary files",
                     "Windows reserved storage", "System protection and restore points" })
        {
            var unmeasured = Assert.Single(results, row => row.Name == name);
            Assert.Equal("Unknown", unmeasured.Coverage);
            Assert.Null(unmeasured.MeasuredBytes);
            Assert.Null(unmeasured.LogicalBytes);
        }
        Assert.Equal("ms-settings:appsfeatures", SystemStorage.SettingsLink(SystemStorageSettings.InstalledApps)?.Uri);
        Assert.True(SystemStorage.IsManagedPath(@"E:\Windows.old\Windows\system.dll", windows, programFiles));
        Assert.True(SystemStorage.IsManagedPath(@"E:\WindowsApps\package\data.bin", windows, programFiles));
        Assert.False(SystemStorage.IsManagedPath(@"E:\Documents\Windows.old\sample.txt", windows, programFiles));

        static StorageEntry Folder(long id, long parent, string path, long apparent, long allocated) =>
            new(id, parent, Path.GetFileName(path), path, "directory", apparent, allocated, false, "Other", null, null, null);
    }

    [Fact]
    public void SystemStorageLabelsAScannedSubfolderWithoutEstimatingTheRest()
    {
        const string scope = @"E:\Windows\WinSxS\Manifests";
        var drive = new DriveSummary(@"E:\", "Windows", "NTFS", 1000, 500);
        var store = new ScanStore(Path.Combine(temporary, "system-subfolder.sqlite"));
        var scan = NewScan(scope);
        store.CreateScoped(scan, new(drive, scope, "volume"));
        store.SaveBatch(scan.Id,
            [new(1, 0, "Manifests", scope, "directory", 350, 256, false, "Other", null, null, null)], []);
        var completed = scan with { Status = "completed", FinishedAt = DateTime.UtcNow.ToString("O") };
        store.Finish(completed, drive);

        var locations = SystemStorage.ForScope(scope, @"E:\Windows", @"E:\Program Files");
        var result = Assert.Single(store.ReadSystemStorage(completed, [], locations));
        Assert.Equal("Selected folder only", result.Coverage);
        Assert.Equal(256, result.MeasuredBytes);
        Assert.Equal(@"E:\Windows\WinSxS", result.Location.Path);
        Assert.Empty(SystemStorage.ForScope(@"E:\Users\Example\Pictures", @"E:\Windows", @"E:\Program Files"));
    }

    [Fact]
    public void CloudAccountingKeepsMeasuredZeroSeparateFromUnknownInViewsAndExports()
    {
        var session = new StorageSession(temporary);
        var store = session.Store;
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");
        var first = Save("2026-12-01T00:00:00Z", allocationKnown: false);

        var files = store.Files(first.Id, "cloud", 10, 0);
        Assert.Equal(3, files.Count);
        Assert.Equal(0, files.Single(file => file.Name == "online.bin").LocalAllocatedBytes);
        Assert.Null(files.Single(file => file.Name == "unknown.bin").LocalAllocatedBytes);
        Assert.Equal(4_096, files.Single(file => file.Name == "local.bin").LocalAllocatedBytes);
        Assert.Equal(1, store.Directory(first.Id, 1, 10, 0)!.Directory.UnmeasuredFiles);
        Assert.Equal(4_096, store.Status(first.Id)!.AllocatedBytes);

        store.SetDisplayUnits(StorageUnits.Decimal);
        Assert.Equal(StorageUnits.Decimal, new StorageSession(temporary).Store.DisplayUnits());
        Assert.Equal("1 GB", ByteSizeConverter.Format(1_000_000_000, StorageUnits.Decimal));
        Assert.Equal("1 GiB", ByteSizeConverter.Format(1_073_741_824, StorageUnits.Binary));

        var json = Path.Combine(temporary, "cloud-report.json");
        session.WriteReport(json, scope.Root, includePaths: false);
        using var report = System.Text.Json.JsonDocument.Parse(File.ReadAllText(json));
        var data = report.RootElement;
        Assert.Equal(1, data.GetProperty("unmeasuredCloudFiles").GetInt64());
        var clouds = data.GetProperty("cloudStorage").EnumerateArray().ToArray();
        Assert.Equal(0, clouds.Single(row => row.GetProperty("availability").GetString() == "Online-only")
            .GetProperty("localAllocatedBytes").GetInt64());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, clouds.Single(row => row.GetProperty("unmeasuredFiles").GetInt64() == 1)
            .GetProperty("localAllocatedBytes").ValueKind);
        Assert.Contains(clouds, row => row.GetProperty("logicalBytes").GetInt64() == 8_192);

        var csv = Path.Combine(temporary, "cloud-report.csv");
        session.WriteReport(csv, scope.Root, includePaths: false);
        Assert.Contains("\"cloud\",\"Online-only\",0,", File.ReadAllText(csv));
        Assert.Contains("\"cloud\",\"Cloud state unknown\",,", File.ReadAllText(csv));
        Assert.DoesNotContain("unknown.bin", File.ReadAllText(json));

        var second = Save("2026-12-02T00:00:00Z", allocationKnown: true);
        Assert.Contains("excluded paths changed", store.CompareSnapshots(first.Id, second.Id).Comparison.Limitation);

        ScanStatus Save(string finished, bool allocationKnown)
        {
            var scan = NewScan(scope.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "fixture", allocationKnown ? "verified" : "one unknown allocation");
            var total = allocationKnown ? 5_120 : 4_096;
            store.SaveBatch(scan.Id,
                [new(1, 0, scope.Root, scope.Root, "directory", 20_480, total, false, "Other", null, null, null,
                    UnmeasuredFiles: allocationKnown ? 0 : 1),
                 FileEntry(2, "online.bin", 8_192, 0, CloudAvailability.OnlineOnly),
                 FileEntry(3, "local.bin", 4_096, 4_096, CloudAvailability.Local),
                 FileEntry(4, "unknown.bin", 8_192, allocationKnown ? 1_024 : 0,
                    allocationKnown ? CloudAvailability.Partial : CloudAvailability.Unknown, allocationKnown ? 0 : 1)], []);
            var completed = scan with { Status = "completed", FinishedAt = finished, Files = 3, Directories = 1, AllocatedBytes = total };
            store.Finish(completed, drive, default, reportStage: null, snapshotSaved: null, deferArchiving: true);
            return completed;
        }

        StorageEntry FileEntry(long id, string name, long logical, long allocated, CloudAvailability state, long unknown = 0) =>
            new(id, 1, name, Path.Join(scope.Root, name), "file", logical, allocated, false, "Other", null, null, null,
                CloudState: (long)state, UnmeasuredFiles: unknown);
    }

    [Theory]
    [InlineData(0x31U, 0L, CloudAvailability.OnlineOnly)]
    [InlineData(0x31U, 4096L, CloudAvailability.Partial)]
    [InlineData(0x01U, 4096L, CloudAvailability.Local)]
    [InlineData(0x31U, null, CloudAvailability.Unknown)]
    [InlineData(0x11U, 4096L, CloudAvailability.Unknown)]
    [InlineData(uint.MaxValue, 0L, CloudAvailability.Unknown)]
    public void ClassifiesCloudAvailabilityFromVerifiedAllocation(uint flags, long? bytes, CloudAvailability state) =>
        Assert.Equal(state, WindowsStorage.ClassifyCloud(flags, FileAttributes.ReparsePoint, bytes));

    [Fact]
    public async Task RecyclePreviewChecksFileIdentityAndScopeBeforeAllowingAnAction()
    {
        var target = Directory.CreateDirectory(Path.Join(temporary, "fixture")).FullName;
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        var kept = Path.Join(target, "replaced.bin");
        var removed = Path.Join(target, "remove.bin");
        File.WriteAllBytes(kept, new byte[8192]);
        File.WriteAllBytes(removed, new byte[4096]);
        var session = new StorageSession(index);
        var scope = WindowsStorage.GetScope(target, index);
        var scan = await session.ScanAsync(scope, null, CancellationToken.None);
        Assert.Equal("completed", scan.Status);
        var files = session.Store.Search(scan.Id, new(), 10, 0);
        var stale = Assert.Single(files, file => file.Path == kept);
        var current = Assert.Single(files, file => file.Path == removed);
        File.Move(kept, Path.Join(target, "original.bin"));
        File.WriteAllBytes(kept, new byte[8192]);
        File.SetLastWriteTimeUtc(kept, new DateTime(stale.ModifiedTicks, DateTimeKind.Utc));

        Assert.Contains("changed since the scan", Assert.Throws<IOException>(
            () => WindowsStorage.ValidateRecycleTarget(scope, stale, index)).Message);
        Assert.True(File.Exists(kept));
        Assert.Throws<IOException>(() => WindowsStorage.ValidateRecycleTarget(scope, current with { Identity = null }, index));
        Assert.Throws<IOException>(() => WindowsStorage.ValidateRecycleTarget(scope with { Root = index }, current, index));
        Assert.Throws<IOException>(() => WindowsStorage.ValidateRecycleTarget(scope with { VolumeKey = null }, current, index));
        Assert.False(WindowsStorage.CanRecycleScannedFile(current with { Attributes = (long)FileAttributes.Offline }));
        Assert.False(WindowsStorage.CanRecycleScannedFile(current with { Attributes = (long)FileAttributes.ReadOnly }));
        var skipped = await WindowsRecycleBin.MoveAsync(scope with { VolumeKey = null }, current, index);
        Assert.Equal(RecycleOutcome.Skipped, skipped.Outcome);
        Assert.True(File.Exists(removed));
        File.Move(removed, Path.Join(index, "moved-fixture.bin"));
        Assert.False(File.Exists(removed));
        session.Store.RecordDeletedFiles(scan.Id, [current.Id, current.Id]);
        Assert.Equal(current.Id, Assert.Single(new StorageSession(index).Store.DeletedFileIds(scan.Id)));
        Assert.Contains(session.Store.Search(scan.Id, new(), 10, 0), file => file.Path == removed);
        var refreshed = await session.ScanAsync(WindowsStorage.GetScope(target, index), null, CancellationToken.None);
        Assert.Equal("completed", refreshed.Status);
        Assert.Empty(session.Store.DeletedFileIds(scan.Id));
        Assert.DoesNotContain(session.Store.Search(refreshed.Id, new(), 10, 0), file => file.Path == removed);
    }

    [Theory]
    [InlineData(0, false, nameof(RecycleOutcome.Failed))]
    [InlineData(0, true, nameof(RecycleOutcome.Moved))]
    [InlineData(0x00270005, false, nameof(RecycleOutcome.Skipped))]
    [InlineData(unchecked((int)0x80270000), false, nameof(RecycleOutcome.Cancelled))]
    [InlineData(unchecked((int)0x80270021), false, nameof(RecycleOutcome.Failed))]
    public void RecycleOutcomeRequiresShellConfirmation(int result, bool hasRecycledItem, string expected)
    {
        Assert.Equal(expected, WindowsRecycleBin.FromShell(result, hasRecycledItem).Outcome.ToString());
    }

    [Fact]
    public void ScopeRejectsNetworkPathsAndAcceptsLongLocalFolders()
    {
        var index = Directory.CreateDirectory(Path.Join(temporary, "index")).FullName;
        Assert.Throws<IOException>(() => WindowsStorage.GetScope(@"\\fixture\share", index));
        var target = Directory.CreateDirectory(Path.Join(temporary, "scope")).FullName;
        for (var i = 0; i < 4; i++)
            target = Directory.CreateDirectory(Path.Join(target, new string('a', 70))).FullName;

        Assert.True(target.Length > 260);
        Assert.Equal(target, WindowsStorage.GetScope(target, index).Root);
    }

    [Fact]
    public void ReportOmitsPathsAndProtectsCsvTextWithSpreadsheetPrefixes()
    {
        var session = new StorageSession(temporary);
        const string root = @"W:\fixture", issuePath = @"W:\fixture\private.txt";
        var scan = NewScan(root);
        var drive = new DriveSummary(@"W:\", "Fixture", "NTFS", 1000, 900);
        session.Store.CreateScoped(scan, new(drive, root, "fixture-volume"));
        session.Store.SaveApplications(scan.Id, [new("fixture", "\tFixture Application", "Fixture", "Test")]);
        session.Store.SaveBatch(scan.Id,
            [new(1, 0, "test.exe", @"W:\fixture\test.exe", "file", 20, 20, false, "Other", "fixture", "Installation", "High")],
            [new(issuePath, "Test issue")]);
        session.Store.Finish(scan with { Status = "completed", FinishedAt = DateTime.UtcNow.ToString("O") }, drive);

        var json = Path.Join(temporary, "report.json");
        session.WriteReport(json, root, includePaths: false);
        using var report = JsonDocument.Parse(File.ReadAllText(json));
        Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("root").ValueKind);
        Assert.Equal(JsonValueKind.Null, report.RootElement.GetProperty("issues").ValueKind);

        var csv = Path.Join(temporary, "report.csv");
        session.WriteReport(csv, root, includePaths: false);
        var rows = File.ReadAllText(csv);
        Assert.Contains("\"application\",\"'\tFixture Application\"", rows);
        Assert.DoesNotContain(root, rows);
        Assert.DoesNotContain(issuePath, rows);

        using (File.Open(csv, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = Record.Exception(() => session.WriteReport(csv, root, includePaths: true));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.Message);
        }
        Assert.Equal(rows, File.ReadAllText(csv));
        Assert.Empty(Directory.EnumerateFiles(temporary, ".windocean-report-*.tmp"));

        session.WriteReport(csv, root, includePaths: true);
        Assert.Contains(issuePath, File.ReadAllText(csv));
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
        var linkedFixture = CreateHardLinkW(copy, original, IntPtr.Zero);
        Assert.True(linkedFixture, $"Could not create the hard-link test fixture (Win32 {Marshal.GetLastPInvokeError()}).");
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
        var linked = aliases.Single(item => item.Name == "original.bin");
        Assert.Contains("hard links", Assert.Throws<IOException>(() =>
            WindowsStorage.ValidateRecycleTarget(WindowsStorage.GetScope(root, Path.Combine(root, "excluded")),
                linked, Path.Combine(root, "excluded"))).Message);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(copy));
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
    public void CancellationClearsDetailsBeforeReopeningAndPreservesCompletedScan()
    {
        var store = new ScanStore(Path.Combine(temporary, "cancelled.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 1000, 500);
        var completed = NewScan(drive.Root);
        var cancelled = NewScan(drive.Root);
        var file = new StorageEntry(1, 0, "test.bin", @"F:\test.bin", "file", 1, 1, false, "Other", null, null, null);

        store.Create(completed, drive);
        store.SaveBatch(completed.Id, [file], []);
        store.Finish(completed with { Status = "completed", FinishedAt = DateTime.UtcNow.ToString("O") }, drive);
        store.Create(cancelled, drive);
        store.SaveBatch(cancelled.Id, [file], [new(@"F:\unreadable", "Fixture issue")]);
        store.MarkCancelled(cancelled with { Status = "cancelled", FinishedAt = DateTime.UtcNow.ToString("O") }, drive);

        Assert.Equal("cancelled", store.Status(cancelled.Id)!.Status);
        Assert.Empty(store.Files(cancelled.Id, "all", 10, 0));
        Assert.Equal(completed.Id, store.Latest(drive.Root)!.Id);
        Assert.Single(store.Files(completed.Id, "all", 10, 0));
    }

    [Fact]
    public void SearchFoldsUnicodeInFileNameExtensionAndLocation()
    {
        var store = new ScanStore(Path.Combine(temporary, "unicode.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 1000, 500);
        var scan = NewScan(drive.Root);
        store.Create(scan, drive);
        var file = new StorageEntry(1, 0, "Résumé.ÉXT", @"F:\Données\Résumé.ÉXT", "file", 1, 1, false, "Other", null, null, null);
        store.SaveBatch(scan.Id, [file], []);

        var query = new FileQuery(Text: "résumé", Extension: "éxt", Location: @"f:\données");
        Assert.Equal(file.Path, Assert.Single(store.Search(scan.Id, query, 10, 0)).Path);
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
    public void CancellingComparisonKeepsTheNewSnapshotAndItCanBeComparedAfterReopen()
    {
        var file = Path.Combine(temporary, "comparison-cancellation.sqlite");
        var store = new ScanStore(file);
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");
        var before = Stage(10);
        store.Finish(before, drive);
        var current = Stage(20);
        using var cancel = new CancellationTokenSource();
        var published = false;

        store.Finish(current, drive, cancel.Token, reportStage: null, snapshotSaved: () =>
        {
            published = true;
            cancel.Cancel();
        });
        Assert.True(published);
        Assert.Equal(current.Id, store.Latest(drive.Root)?.Id);
        Assert.Equal("completed", store.Status(current.Id)?.Status);
        Assert.Contains("Comparison cancelled", store.Comparison(current.Id)!.Limitation);
        Assert.Single(store.Files(current.Id, "all", 10, 0));
        Assert.Empty(store.Changes(current.Id));

        store = new ScanStore(file);
        Assert.Equal(current.Id, store.Latest(drive.Root)?.Id);
        Assert.Equal(10, store.CompareSnapshots(before.Id, current.Id).Comparison.NetAllocatedBytes);
        var after = Stage(30);
        store.Finish(after, drive);
        Assert.Empty(store.Files(before.Id, "all", 10, 0));
        var comparison = Assert.IsType<SnapshotComparison>(store.Comparison(after.Id));
        Assert.Equal(current.Id, comparison.PreviousId);
        Assert.Null(comparison.Limitation);
        Assert.Equal(10, comparison.NetAllocatedBytes);

        ScanStatus Stage(long bytes)
        {
            var scan = NewScan(drive.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "rules-fixture", "stable");
            store.SaveBatch(scan.Id,
                [new(1, 0, "sample.bin", @"F:\sample.bin", "file", bytes, bytes, false, "Other", null, null, null,
                    Identity: "sample-fixture")], []);
            return scan with { Status = "completed", FinishedAt = DateTime.UtcNow.ToString("O"), Files = 1, AllocatedBytes = bytes };
        }
    }

    [Fact]
    public async Task DeferredSnapshotMaintenancePreservesTheLatestFileIndexAndOlderComparisons()
    {
        var store = new ScanStore(Path.Combine(temporary, "idle-history.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "fixture-volume");
        var first = Save(1, 10);
        var second = Save(2, 20);
        var third = Save(3, 30);
        Assert.True(store.HasFileIndex(first.Id));
        Assert.Equal(20, store.CompareSnapshots(first.Id, third.Id).Comparison.NetAllocatedBytes);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.MaintainSnapshotHistoryAsync(cancelled.Token));
        Assert.True(store.HasFileIndex(first.Id));

        Assert.Equal(third.Id, Assert.Single(store.DeleteSnapshots(scope.Root, [third.Id])));
        await store.MaintainSnapshotHistoryAsync(CancellationToken.None);
        Assert.Equal(new long[] { 2, 1 }, store.History(scope.Root).Select(point => point.ComparisonData));
        Assert.Equal(second.Id, store.Latest(scope.Root)?.Id);
        Assert.Single(store.Files(second.Id, "all", 10, 0));
        Assert.Equal(10, store.CompareSnapshots(first.Id, second.Id).Comparison.NetAllocatedBytes);

        ScanStatus Save(int day, long bytes)
        {
            var scan = NewScan(scope.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "fixture-rules", "stable");
            store.SaveBatch(scan.Id,
                [new(1, 0, "file.bin", @"F:\file.bin", "file", bytes, bytes, false, "Other", null, null, null,
                    Identity: "stable-file")], []);
            var completed = scan with
            {
                Status = "completed",
                FinishedAt = $"2026-11-{day:D2}T00:00:00Z",
                Files = 1,
                AllocatedBytes = bytes
            };
            store.Finish(completed, drive, default, reportStage: null, snapshotSaved: null, deferArchiving: true);
            return completed;
        }
    }

    [Fact]
    public void ComparesNonAdjacentArchivedSnapshotsAndPrunesExpiredArchives()
    {
        var filename = Path.Combine(temporary, "snapshot-pairs.sqlite");
        var store = new ScanStore(filename);
        store.SetSnapshotRetention(5);
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "fixture-volume");
        var earlier = Save(1, File(1, "before.txt", "renamed", 10), File(2, "old.bin", "removed", 20),
            File(3, "video.bin", "resized", 30));
        var middle = Save(2, File(4, "temporary.bin", "temporary", 100));
        var laterFiles = new[] { File(10, "after.txt", "renamed", 10), File(11, "new.bin", "added", 7),
            File(12, "video.bin", "resized", 50) };
        var later = Save(3, laterFiles);
        var latest = Save(4, laterFiles);

        store = new ScanStore(filename);
        Assert.Equal(new long[] { 2, 2, 2, 1 }, store.History(drive.Root).Select(point => point.ComparisonData));
        var result = store.CompareSnapshots(earlier.Id, later.Id);
        Assert.Null(result.Comparison.Limitation);
        Assert.Equal(7, result.Comparison.NetAllocatedBytes);
        Assert.Equal(1, result.Comparison.Added);
        Assert.Equal(1, result.Comparison.Removed);
        Assert.Equal(1, result.Comparison.Renamed);
        Assert.Equal(1, result.Comparison.Resized);
        Assert.Contains(result.Paths, row => row.Kind == "Renamed" && row.BeforePath == @"F:\before.txt" && row.AfterPath == @"F:\after.txt");
        Assert.DoesNotContain(result.Paths, row => row.BeforePath == @"F:\temporary.bin" || row.AfterPath == @"F:\temporary.bin");
        Assert.Equal(7, store.CompareSnapshots(earlier.Id, latest.Id).Comparison.NetAllocatedBytes);
        Assert.Equal(middle.Id, store.Comparison(later.Id)?.PreviousId);
        Assert.Contains("earlier scan", store.CompareSnapshots(later.Id, earlier.Id).Comparison.Limitation);
        Assert.Contains("different scans", store.CompareSnapshots(later.Id, later.Id).Comparison.Limitation);

        using (var db = new SqliteConnection($"Data Source={filename}"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE scans SET comparisonData = 0 WHERE id = @id";
            command.Parameters.AddWithValue("@id", earlier.Id);
            command.ExecuteNonQuery();
        }
        Assert.Contains("File details", store.CompareSnapshots(earlier.Id, latest.Id).Comparison.Limitation);
        Assert.Null(store.CompareSnapshots(earlier.Id, middle.Id).Comparison.Limitation);

        Save(5, laterFiles);
        Save(6, laterFiles);
        Assert.Equal(5, store.History(drive.Root).Count);
        Assert.Contains("no longer available", store.CompareSnapshots(earlier.Id, latest.Id).Comparison.Limitation);
        using var index = new SqliteConnection($"Data Source={filename}");
        index.Open();
        using var archive = index.CreateCommand();
        archive.CommandText = "SELECT COUNT(*) FROM snapshotArchives WHERE scanId = @id";
        archive.Parameters.AddWithValue("@id", earlier.Id);
        Assert.Equal(0L, archive.ExecuteScalar());

        ScanStatus Save(int day, params StorageEntry[] entries)
        {
            var scan = NewScan(drive.Root) with
            {
                Status = "completed",
                FinishedAt = $"2026-11-{day:D2}T00:00:00Z",
                Files = entries.Length,
                AllocatedBytes = entries.Sum(entry => entry.AllocatedBytes)
            };
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "fixture-rules", "stable");
            store.SaveBatch(scan.Id, entries, []);
            store.Finish(scan, drive);
            return scan;
        }

        static StorageEntry File(long id, string name, string identity, long size) =>
            new(id, 0, name, @"F:\" + name, "file", size, size, false, "Other", null, null, null, Identity: identity);
    }

    [Fact]
    public void DeletingScanHistoryRemovesDependentComparisonsWithinTheConfirmedScope()
    {
        var indexFolder = Directory.CreateDirectory(Path.Combine(temporary, "history-index")).FullName;
        var scannedFolder = Directory.CreateDirectory(Path.Combine(temporary, "scanned")).FullName;
        var otherFolder = Directory.CreateDirectory(Path.Combine(temporary, "other")).FullName;
        var original = Path.Combine(scannedFolder, "report.txt");
        File.WriteAllText(original, "original file contents");
        var session = new StorageSession(indexFolder);
        var store = session.Store;
        var drive = new DriveSummary(Path.GetPathRoot(temporary)!, "Fixture", "NTFS", 10000, 5000);
        var first = Save(scannedFolder, 1, 10);
        var middle = Save(scannedFolder, 2, 20);
        var later = Save(scannedFolder, 3, 30);
        var latest = Save(scannedFolder, 4, 40);
        var other = Save(otherFolder, 2, 50);
        var active = NewScan(scannedFolder) with { Status = "running" };
        store.CreateScoped(active, new(drive, scannedFolder, "fixture-volume"));

        Assert.NotEmpty(store.Changes(later.Id));
        Assert.NotEmpty(store.Growth(later.Id));
        Assert.Equal(middle.Id, Assert.Single(store.DeleteSnapshots(scannedFolder, [middle.Id, other.Id, active.Id])));
        Assert.Equal(new[] { first.Id, later.Id, latest.Id }, store.History(scannedFolder).Select(point => point.Id));
        Assert.Null(store.Comparison(later.Id));
        Assert.Empty(store.Changes(later.Id));
        Assert.Empty(store.Growth(later.Id));
        Assert.Null(store.Investigation(later.Id).IndexedChange);
        Assert.Equal(later.Id, store.Comparison(latest.Id)?.PreviousId);
        Assert.Equal(30, store.CompareSnapshots(first.Id, latest.Id).Comparison.NetAllocatedBytes);

        using (var db = new SqliteConnection($"Data Source={Path.Combine(indexFolder, "storage.sqlite")}"))
        {
            db.Open();
            Assert.Equal(0L, Count("SELECT count(*) FROM snapshotArchives WHERE scanId = @id", middle.Id));
            Assert.Equal(0L, Count("SELECT count(*) FROM snapshotGrowthEvidence WHERE scanId = @id", later.Id));

            long Count(string sql, string id)
            {
                using var command = db.CreateCommand();
                command.CommandText = sql;
                command.Parameters.AddWithValue("@id", id);
                return (long)command.ExecuteScalar()!;
            }
        }

        Assert.True(store.HasFileIndex(latest.Id));
        Assert.Equal(latest.Id, Assert.Single(store.DeleteSnapshots(scannedFolder, [latest.Id])));
        Assert.Equal(later.Id, store.GetOverview(scannedFolder, null).Scan?.Id);
        Assert.False(store.HasFileIndex(later.Id));
        Assert.Throws<IOException>(() => session.WriteReport(Path.Combine(temporary, "report.json"), scannedFolder, false));
        Assert.Equal(2, store.DeleteSnapshots(scannedFolder, [first.Id, later.Id]).Count);
        Assert.Empty(store.DeleteSnapshots(scannedFolder, [first.Id, later.Id]));
        Assert.Equal("running", store.Status(active.Id)?.Status);

        store = new StorageSession(indexFolder).Store;
        Assert.Empty(store.History(scannedFolder));
        Assert.Null(store.GetOverview(scannedFolder, null).Scan);
        Assert.Equal(other.Id, Assert.Single(store.History(otherFolder)).Id);
        Assert.Equal("original file contents", File.ReadAllText(original));

        ScanStatus Save(string root, int day, long bytes)
        {
            var scan = NewScan(root) with
            {
                Status = "completed",
                FinishedAt = $"2026-11-{day:D2}T00:00:00Z",
                Files = 1,
                AllocatedBytes = bytes
            };
            store.CreateScoped(scan, new(drive, root, "fixture-volume"));
            store.SetScanEvidence(scan.Id, "fixture-rules", "stable");
            store.SaveBatch(scan.Id,
                [new(1, 0, "report.txt", Path.Combine(root, "report.txt"), "file", bytes, bytes, false, "Other", null, null, null,
                    Identity: "stable-file")], []);
            store.Finish(scan, drive);
            return scan;
        }
    }

    [Fact]
    public async Task DeferredComparisonAndDeletionKeepOnlyVisibleSnapshotsAvailable()
    {
        var filename = Path.Combine(temporary, "deferred-snapshot-work.sqlite");
        var store = new ScanStore(filename);
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");
        var earlier = Save("2026-12-01T00:00:00Z", 100);
        var later = Save("2026-12-02T00:00:00Z", 120);

        Assert.True(store.IsComparisonPending(later.Id));
        Assert.True(store.HasFileIndex(later.Id));
        Assert.NotEmpty(store.Files(later.Id, "largest", 10, 0));
        Assert.True(store.FinishPendingComparison(later.Id, CancellationToken.None));
        Assert.Equal(20, store.Comparison(later.Id)!.NetAllocatedBytes);
        Assert.False(store.IsComparisonPending(later.Id));

        var deleted = Save("2026-12-03T00:00:00Z", 130);
        Assert.True(store.IsComparisonPending(deleted.Id));
        Assert.Single(store.DeleteSnapshots(scope.Root, [deleted.Id]));
        Assert.False(store.FinishPendingComparison(deleted.Id, CancellationToken.None));
        Assert.Null(store.Status(deleted.Id));
        Assert.Empty(store.Files(deleted.Id, "largest", 10, 0));
        Assert.Null(store.Directory(deleted.Id, 1, 10, 0));
        Assert.Null(store.Comparison(deleted.Id));
        Assert.Equal(2, CountEntries(deleted.Id));

        var reopened = new ScanStore(filename);
        await reopened.MaintainSnapshotHistoryAsync(CancellationToken.None);
        Assert.Equal(0, CountEntries(deleted.Id));
        Assert.Equal(later.Id, reopened.Latest(scope.Root)?.Id);
        Assert.Equal(20, reopened.CompareSnapshots(earlier.Id, later.Id).Comparison.NetAllocatedBytes);

        ScanStatus Save(string finishedAt, long bytes)
        {
            var scan = NewScan(scope.Root) with { Files = 1, Directories = 1, AllocatedBytes = bytes };
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "fixture", "stable");
            store.SaveBatch(scan.Id,
                [new(1, 0, scope.Root, scope.Root, "directory", bytes, bytes, false, "Other", null, null, null),
                 new(2, 1, "sample.txt", Path.Join(scope.Root, "sample.txt"), "file", bytes, bytes, false,
                    "Other", null, null, null, Identity: "stable-file")], []);
            var completed = scan with { Status = "completed", FinishedAt = finishedAt };
            store.Finish(completed, drive, default, reportStage: null, snapshotSaved: null, deferArchiving: true,
                deferComparison: true);
            return completed;
        }

        long CountEntries(string id)
        {
            using var db = new SqliteConnection($"Data Source={filename}");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT count(*) FROM entries WHERE scanId = @id";
            command.Parameters.AddWithValue("@id", id);
            return (long)command.ExecuteScalar()!;
        }
    }

    [Fact]
    public void SnapshotAttributesSharedFileAllocationToTheCountedPath()
    {
        var store = new ScanStore(Path.Combine(temporary, "shared-comparison.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");
        store.SetProjectFolder(@"F:\Alpha", true);
        store.SetProjectFolder(@"F:\Beta", true);
        var first = Save("2026-12-01T00:00:00Z", alphaCounts: true);
        var latest = Save("2026-12-02T00:00:00Z", alphaCounts: false);

        var result = store.CompareSnapshots(first.Id, latest.Id);
        Assert.Null(result.Comparison.Limitation);
        Assert.Equal(0, result.Comparison.NetAllocatedBytes);
        Assert.Equal("Reattributed", Assert.Single(result.Paths).Kind);
        Assert.Contains(result.Growth, row => row.Dimension == "Project" && row.Label == @"F:\Alpha" && row.Bytes == -100);
        Assert.Contains(result.Growth, row => row.Dimension == "Project" && row.Label == @"F:\Beta" && row.Bytes == 100);

        ScanStatus Save(string finishedAt, bool alphaCounts)
        {
            var scan = NewScan(scope.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "fixture", "stable");
            store.SaveBatch(scan.Id,
                [new(1, 0, "Alpha", @"F:\Alpha", "directory", 100, 100, false, "Other", null, null, null),
                 new(2, 0, "Beta", @"F:\Beta", "directory", 100, 100, false, "Other", null, null, null),
                 Link(3, 1, @"F:\Alpha\sample.txt", alphaCounts),
                 Link(4, 2, @"F:\Beta\sample.txt", !alphaCounts)], []);
            var completed = scan with
            {
                Status = "completed",
                FinishedAt = finishedAt,
                Files = 2,
                Directories = 2,
                AllocatedBytes = 100
            };
            store.Finish(completed, drive);
            return completed;
        }

        static StorageEntry Link(long id, long parent, string path, bool counts) =>
            new(id, parent, "sample.txt", path, "file", 100, counts ? 100 : 0, false,
                counts ? "Other" : "Shared files", null, null, null, Identity: "linked-file");
    }

    [Fact]
    public void SnapshotMatchesPathsWhenAnIdentityIsMissing()
    {
        var store = new ScanStore(Path.Combine(temporary, "legacy-paths.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");

        Save(File(2, "legacy.bin", 100, null), File(3, "case.bin", 200, "case"),
            File(4, "replaced.bin", 300, "old-file"));
        var current = Save(File(2, "legacy.bin", 120, "legacy"), File(3, "Case.bin", 200, null),
            File(4, "replaced.bin", 320, "new-file"));

        var comparison = Assert.IsType<SnapshotComparison>(store.Comparison(current.Id));
        Assert.Null(comparison.Limitation);
        Assert.Equal(1, comparison.Resized);
        Assert.Equal(1, comparison.Renamed);
        Assert.Equal(1, comparison.Added);
        Assert.Equal(1, comparison.Removed);
        Assert.Equal(40, comparison.NetAllocatedBytes);

        StorageEntry File(long id, string name, long bytes, string? identity) =>
            new(id, 1, name, Path.Join(drive.Root, name), "file", bytes, bytes, false, "Other", null, null, null,
                Identity: identity);

        ScanStatus Save(params StorageEntry[] files)
        {
            var scan = NewScan(drive.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "rules-fixture", "same-coverage");
            store.SaveBatch(scan.Id, files, []);
            var completed = scan with
            {
                Status = "completed",
                FinishedAt = DateTimeOffset.UtcNow.ToString("O"),
                Files = files.Length,
                AllocatedBytes = files.Sum(file => file.AllocatedBytes)
            };
            store.Finish(completed, drive);
            return completed;
        }
    }

    [Fact]
    public void SnapshotWithTheSameTotalsStillDetectsRenamesAndOwnershipChanges()
    {
        var store = new ScanStore(Path.Combine(temporary, "same-totals.sqlite"));
        var drive = new DriveSummary(@"F:\", "Fixture", "NTFS", 100_000, 50_000);
        var scope = new ScanScope(drive, drive.Root, "volume-fixture");
        var baseline = Save("before.bin", "Before owner");
        var unchanged = Save("before.bin", "Before owner");
        var renamed = Save("after.bin", "Before owner");
        var reattributed = Save("after.bin", "After owner");

        var comparison = Assert.IsType<SnapshotComparison>(store.Comparison(unchanged.Id));
        Assert.Equal(baseline.Id, comparison.PreviousId);
        Assert.Null(comparison.Limitation);
        Assert.Empty(store.Changes(unchanged.Id));
        Assert.Empty(store.Growth(unchanged.Id));
        Assert.Equal("Renamed", Assert.Single(store.Changes(renamed.Id)).Kind);
        Assert.Equal("Reattributed", Assert.Single(store.Changes(reattributed.Id)).Kind);
        Assert.Equal(0, store.Comparison(reattributed.Id)!.NetAllocatedBytes);

        ScanStatus Save(string name, string owner)
        {
            var scan = NewScan(drive.Root);
            store.CreateScoped(scan, scope);
            store.SetScanEvidence(scan.Id, "rules-fixture", "same-coverage");
            store.SaveApplications(scan.Id, [new("app", owner, "Publisher", "Fixture")]);
            store.SaveBatch(scan.Id,
                [new(2, 1, name, Path.Join(drive.Root, name), "file", 4096, 4096, false, "Other", "app",
                    "Installation", "High", Identity: "same-file")], []);
            var completed = scan with
            {
                Status = "completed",
                FinishedAt = DateTimeOffset.UtcNow.ToString("O"),
                Files = 1,
                AllocatedBytes = 4096
            };
            store.Finish(completed, drive);
            return completed;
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
