namespace Windocean;

public sealed record DriveSummary(string Root, string Label, string Format, long TotalBytes, long FreeBytes);
public sealed record ScanRequest(string Root);
public sealed record ScanStatus(string Id, string Root, string Status, string StartedAt, string? FinishedAt,
    long Files, long Directories, long AllocatedBytes, long Issues, long ReparsePoints, string? Message);
public sealed record StorageEntry(long Id, long ParentId, string Name, string Path, string Kind,
    long LogicalBytes, long AllocatedBytes, bool Hidden, string Category, string? ApplicationId,
    string? Component, string? Confidence)
{
    public StorageEntry(long id, long parentId, string name, string path, string kind,
        long logicalBytes, long allocatedBytes, long hidden, string category, string? applicationId,
        string? component, string? confidence)
        : this(id, parentId, name, path, kind, logicalBytes, allocatedBytes, hidden != 0, category,
            applicationId, component, confidence)
    {
    }
}
public sealed record ApplicationInfo(string Id, string Name, string Publisher, string Source);
public sealed record ApplicationTotal(string Id, string Name, string Publisher, string Source,
    long AllocatedBytes, long InstallationBytes, long Files);
public sealed record CategoryTotal(string Category, long Bytes);
public sealed record ComponentTotal(string Component, string Confidence, long Bytes);
public sealed record HistoryPoint(string Id, string FinishedAt, long TotalBytes, long FreeBytes, long IndexedBytes);
public sealed record ScanIssue(string Path, string Reason);
public sealed record DirectoryContents(StorageEntry Directory, IReadOnlyList<StorageEntry> Entries, long Total);
public sealed record AppDetails(ApplicationTotal Application, IReadOnlyList<ComponentTotal> Components, IReadOnlyList<StorageEntry> Entries);
public sealed record Overview(ScanStatus? Scan, ScanStatus? ActiveScan, IReadOnlyList<CategoryTotal> Categories,
    IReadOnlyList<ApplicationTotal> Applications, IReadOnlyList<ScanIssue> Issues);
