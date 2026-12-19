namespace Windocean;

public sealed record DriveSummary(string Root, string Label, string Format, long TotalBytes, long FreeBytes);
public sealed record ScanScope(DriveSummary Drive, string Root, string? VolumeKey)
{
    public bool IsVolume => Root.Equals(Drive.Root, StringComparison.OrdinalIgnoreCase);
}
public sealed record ScanStatus(string Id, string Root, string Status, string StartedAt, string? FinishedAt,
    long Files, long Directories, long AllocatedBytes, long Issues, long ReparsePoints, string? Message);
public sealed record StorageEntry(long Id, long ParentId, string Name, string Path, string Kind,
    long LogicalBytes, long AllocatedBytes, bool Hidden, string Category, string? ApplicationId,
    string? Component, string? Confidence, long Attributes = 0, long ModifiedTicks = 0,
    string? Identity = null, string? Evidence = null)
{
    public StorageEntry(long id, long parentId, string name, string path, string kind,
        long logicalBytes, long allocatedBytes, long hidden, string category, string? applicationId,
        string? component, string? confidence, long attributes, long modifiedTicks, string? identity, string? evidence)
        : this(id, parentId, name, path, kind, logicalBytes, allocatedBytes, hidden != 0, category,
            applicationId, component, confidence, attributes, modifiedTicks, identity, evidence)
    {
    }

    public bool System => (Attributes & (long)FileAttributes.System) != 0;
    public DateTime? Modified => ModifiedTicks > 0 ? new DateTime(ModifiedTicks, DateTimeKind.Utc).ToLocalTime() : null;
}
public sealed record ApplicationInfo(string Id, string Name, string Publisher, string Source);
public sealed record ApplicationTotal(string Id, string Name, string Publisher, string Source,
    long AllocatedBytes, long InstallationBytes, long Files)
{
    // SQLite does not expose a result type for aggregate expressions when their result set is empty.
    public ApplicationTotal() : this("", "", "", "", 0, 0, 0) { }
}
public sealed record CategoryTotal(string Category, long Bytes);
public sealed record ComponentTotal(string Component, string Confidence, long Bytes);
public sealed record HistoryPoint(string Id, string FinishedAt, long TotalBytes, long FreeBytes, long IndexedBytes)
{
    public DateTime LocalFinishedAt => DateTimeOffset.Parse(FinishedAt, System.Globalization.CultureInfo.InvariantCulture).LocalDateTime;
}
public sealed record ScanIssue(string Path, string Reason);
public sealed record DirectoryContents(StorageEntry Directory, IReadOnlyList<StorageEntry> Entries, long Total)
{
    public int Offset { get; init; }
}
public sealed record TreemapContents(StorageEntry Directory, IReadOnlyList<StorageEntry> Entries)
{
    public long RemainingBytes => Math.Max(0, Directory.AllocatedBytes - Entries.Sum(entry => entry.AllocatedBytes));
}
public sealed record AppDetails(ApplicationTotal Application, IReadOnlyList<ComponentTotal> Components,
    IReadOnlyList<StorageEntry> Entries, long LogicalBytes);
public sealed record Overview(ScanStatus? Scan, ScanStatus? ActiveScan, IReadOnlyList<CategoryTotal> Categories,
    IReadOnlyList<ApplicationTotal> Applications, IReadOnlyList<ScanIssue> Issues);
public sealed record ScopeCoverage(long TotalBytes, long FreeBytes, long WholeVolumeFlag, string? RuleVersion)
{
    public bool WholeVolume => WholeVolumeFlag != 0;
}
public sealed record FileQuery(string Text = "", string Mode = "all", string Extension = "",
    long MinimumBytes = 0, long? ModifiedBeforeTicks = null, string Owner = "", string Location = "");
public sealed record SnapshotComparison(string ScanId, string PreviousId, string? Limitation,
    long Added, long Removed, long Resized, long Renamed, long NetAllocatedBytes);
public sealed record SnapshotChange(string Kind, string? BeforePath, string? AfterPath, long AllocatedChange,
    string? Owner);
public sealed record GrowthTotal(string Dimension, string Label, long Bytes);
