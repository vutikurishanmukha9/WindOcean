using System.Text.Json;
using Microsoft.Data.Sqlite;
using Windocean;
using Xunit;

namespace Windocean.Tests;

public sealed class VirtualDiskTests : IDisposable
{
    private readonly string temporary = Directory.CreateTempSubdirectory("windocean-vdisks-").FullName;

    [Fact]
    public void VerifiesRegisteredWslFilesAndDockerLayouts()
    {
        var distro = Path.Join(temporary, "Ubuntu");
        var defaultWsl = Assert.IsType<VirtualDiskRegistration>(
            VirtualDiskDiscovery.RegisteredWsl("Ubuntu", @"\\?\" + distro, null, 2));
        Assert.Equal(Path.Join(distro, "ext4.vhdx"), defaultWsl.Path);
        Assert.Equal("WSL", defaultWsl.Owner);
        var customWsl = Assert.IsType<VirtualDiskRegistration>(
            VirtualDiskDiscovery.RegisteredWsl("Imported Linux", distro, "import-02.vhdx", 2));
        Assert.Equal(Path.Join(distro, "import-02.vhdx"), customWsl.Path);
        var dockerWsl = Assert.IsType<VirtualDiskRegistration>(
            VirtualDiskDiscovery.RegisteredWsl("docker-desktop-data", distro, "ext4.vhdx", 2));
        Assert.Equal("Docker Desktop", dockerWsl.Owner);
        Assert.Null(VirtualDiskDiscovery.RegisteredWsl("Ubuntu", distro, @"..\backup.vhdx", 2));
        Assert.Null(VirtualDiskDiscovery.RegisteredWsl("Ubuntu", distro, "copy.vhdx:stream", 2));
        Assert.Null(VirtualDiskDiscovery.RegisteredWsl("Ubuntu", @"\\host\share", null, 2));
        Assert.Null(VirtualDiskDiscovery.RegisteredWsl("Ubuntu", "relative", null, 2));
        Assert.Null(VirtualDiskDiscovery.RegisteredWsl("Ubuntu", distro, null, 1));

        var local = Path.Join(temporary, "local");
        var programData = Path.Join(temporary, "common");
        var defaults = VirtualDiskDiscovery.DockerLocations(local, null, programData).ToArray();
        Assert.Contains(defaults, disk => disk.Path == Path.Join(local, @"Docker\wsl\disk\docker_data.vhdx"));
        Assert.Contains(defaults, disk => disk.Path == Path.Join(programData, @"DockerDesktop\vm-data\DockerDesktop.vhdx"));
        Assert.Contains(defaults, disk => disk.Path == Path.Join(local, @"Docker\vm-data\DockerDesktop.vhdx"));
        var custom = Path.Join(temporary, "Moved Docker");
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { CustomWslDistroDir = custom, WslEngineEnabled = true }));
        var configured = VirtualDiskDiscovery.DockerLocations(local,
            VirtualDiskDiscovery.ParseDockerSettings(json.RootElement), programData).ToArray();
        Assert.Contains(configured, disk => disk.Path == Path.Join(custom, @"disk\docker_data.vhdx"));
        Assert.DoesNotContain(configured, disk => disk.Path == Path.Join(local, @"Docker\wsl\disk\docker_data.vhdx"));
        Assert.DoesNotContain(configured, disk => disk.Path.EndsWith("ext4.vhdx", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MissingUnverifiedAndSharedDisksDoNotClaimHostAllocation()
    {
        var unrelated = Path.Join(temporary, "elsewhere.vhdx");
        var scope = Path.Join(temporary, "scan");
        var missing = Path.Join(scope, "registered.vhdx");
        var conflicted = Path.Join(scope, "conflict.vhdx");
        var exactDocker = Path.Join(scope, "docker_data.vhdx");
        var shared = Path.Join(scope, "shared.vhdx");
        var unavailable = Path.Join(scope, "unavailable.vhdx");
        var unknown = Path.Join(scope, "random.vhdx");
        var optional = Path.Join(scope, "other-location.vhdx");
        var capture = new VirtualDiskScan(scope,
        [
            new(unrelated, "WSL", "Other scope", "Registry"),
            new(missing, "WSL", "Missing", "Registry"),
            new(conflicted, "WSL", "Conflict", "Registry"),
            new(conflicted, "Docker Desktop", "Conflict", "Settings"),
            new(exactDocker, "Docker Desktop", "Docker", "Settings", Expected: false),
            new(optional, "Docker Desktop", "Optional", "Settings", Expected: false)
        ]);
        var measurement = new WindowsStorage.FileMeasurement(4096, 2048, null, "disk-id", 1, FileAttributes.Normal);
        capture.Record(conflicted, measurement);
        capture.Record(exactDocker, measurement);
        capture.Record(shared, measurement, shared: true);
        capture.Record(unavailable, measurement with { AllocationKnown = false });
        capture.Record(unknown, null);
        var rows = capture.Finish().ToDictionary(row => row.Path);
        Assert.DoesNotContain(unrelated, rows.Keys);
        Assert.DoesNotContain(optional, rows.Keys);
        Assert.Equal("WSL", rows[missing].Owner);
        Assert.Null(rows[missing].HostBytes);
        Assert.Null(rows[missing].FileBytes);
        Assert.Equal("Unknown", rows[conflicted].Owner);
        Assert.Equal("Conflicting owner registrations", rows[conflicted].Source);
        Assert.Equal("Docker Desktop", rows[exactDocker].Owner);
        Assert.Equal(2048, rows[exactDocker].HostBytes);
        Assert.Null(rows[shared].HostBytes);
        Assert.Equal(4096, rows[shared].FileBytes);
        Assert.Null(rows[unavailable].HostBytes);
        Assert.Equal("Unknown", rows[unknown].Owner);
        Assert.Null(rows[unknown].HostBytes);
        Assert.Contains("could not be measured", rows[unknown].Coverage);
    }

    [Fact]
    public async Task ScannerRetainsMeasuredDiskGrowthAndLeavesOtherVhdxOwnersUnknown()
    {
        var root = Directory.CreateDirectory(Path.Join(temporary, "scope")).FullName;
        var relocated = Directory.CreateDirectory(Path.Join(root, "relocated")).FullName;
        var disk = Path.Join(relocated, "import.vhdx");
        var generic = Path.Join(relocated, "docker_data.vhdx");
        var ordinaryFile = Path.Join(root, "example.txt");
        File.WriteAllBytes(disk, new byte[65536]);
        File.WriteAllBytes(generic, new byte[32768]);
        File.WriteAllText(ordinaryFile, "sample");
        var settings = Directory.CreateDirectory(Path.Join(temporary, "rules")).FullName;
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        var drive = new DriveSummary(root, "Fixture", "NTFS", 100_000_000, 50_000_000);
        VirtualDiskRegistration[] known = [new(disk, "WSL", "Dev Linux", "Test registration")];
        var first = await Scan(21);
        var baseline = Assert.IsType<VirtualDiskSnapshot>(store.ReadVirtualDisks(first.Id));
        var original = Assert.Single(baseline.Disks, row => row.Path == disk);
        Assert.Equal("WSL", original.Owner);
        Assert.Equal(65536, original.FileBytes);
        Assert.NotNull(original.HostBytes);
        Assert.True(original.HostBytes > 0);
        Assert.Null(original.GrowthBytes);
        Assert.Equal("Unknown", Assert.Single(baseline.Disks, row => row.Path == generic).Owner);
        Assert.Contains(store.Applications(first.Id, 10, measuredOnly: true), app => app.Id == "wsl");

        using (var append = new FileStream(disk, FileMode.Append, FileAccess.Write)) append.Write(new byte[65536]);
        var second = await Scan(22);
        var snapshot = Assert.IsType<VirtualDiskSnapshot>(store.ReadVirtualDisks(second.Id));
        var current = Assert.Single(snapshot.Disks, row => row.Path == disk);
        Assert.Equal(first.FinishedAt, snapshot.BaselineFinishedAt);
        Assert.Equal(131072, current.FileBytes);
        Assert.Equal(current.HostBytes - original.HostBytes, current.GrowthBytes);
        Assert.True(current.GrowthBytes > 0);
        Assert.Equal(2, snapshot.Disks.Count);
        Assert.Contains(store.ReadVirtualDisks(first.Id)!.Disks, row => row.Path == disk && row.HostBytes == original.HostBytes);
        var file = Assert.Single(store.Files(second.Id, "all", 10, 0), entry => entry.Path == disk);
        Assert.Equal("Virtual disks", file.Category);
        Assert.False(WindowsStorage.CanRecycleScannedFile(file));
        Assert.True(WindowsStorage.CanRecycleScannedFile(
            Assert.Single(store.Files(second.Id, "all", 10, 0), entry => entry.Path == ordinaryFile)));

        async Task<ScanStatus> Scan(int day)
        {
            var scan = NewScan(root, day);
            store.CreateScoped(scan, new(drive, root, "fixture-volume"));
            var measured = await new DriveScanner(store, settings, "")
                .RunAsync(scan, _ => { }, CancellationToken.None, rollup: null, virtualDiskRegistrations: known);
            var completed = measured with { Status = "completed" };
            store.Finish(completed, drive);
            return completed;
        }
    }

    [Fact]
    public void CoverageChangesAndReplacedFilesCannotProduceDiskGrowth()
    {
        var root = Path.Join(temporary, "fixture");
        var disk = Path.Join(root, "test.vhdx");
        var drive = new DriveSummary(root, "Fixture", "NTFS", 100_000_000, 50_000_000);
        var store = new ScanStore(Path.Join(temporary, "index.sqlite"));
        var first = Save(20, "disk-1", "stable");
        var replaced = Save(21, "disk-2", "stable");
        var changedCoverage = Save(22, "disk-2", "changed");
        Assert.Null(Assert.Single(store.ReadVirtualDisks(replaced.Id)!.Disks).GrowthBytes);
        var snapshot = Assert.IsType<VirtualDiskSnapshot>(store.ReadVirtualDisks(changedCoverage.Id));
        Assert.Contains("unreadable or excluded", snapshot.ComparisonNote);
        Assert.Null(Assert.Single(snapshot.Disks).GrowthBytes);
        store.DeleteSnapshots(root, [first.Id]);
        Assert.Null(store.ReadVirtualDisks(first.Id));

        ScanStatus Save(int day, string identity, string signature)
        {
            var scan = NewScan(root, day);
            store.CreateScoped(scan, new(drive, root, "fixture-volume"));
            store.SaveScanEvidence(scan.Id, "rules-test", signature,
                [new(disk, "Unknown", "test.vhdx", "Owner could not be verified", 8192, 4096, identity, "Measured in this scan")]);
            scan = scan with { Status = "completed" };
            store.Finish(scan, drive, default, reportStage: null, snapshotSaved: null, deferArchiving: true);
            return scan;
        }
    }

    private static ScanStatus NewScan(string root, int day) => new(Guid.NewGuid().ToString("N"), root, "running",
        $"2026-12-{day:D2}T12:00:00Z", $"2026-12-{day:D2}T12:01:00Z", 0, 0, 0, 0, 0, null);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(temporary, recursive: true);
    }
}
