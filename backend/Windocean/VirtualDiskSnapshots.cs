using Dapper;

namespace Windocean;

internal sealed record VirtualDiskSnapshot(IReadOnlyList<VirtualDiskFinding> Disks, string? ComparisonNote, string? BaselineFinishedAt);

public sealed partial class ScanStore
{
    internal VirtualDiskSnapshot? ReadVirtualDisks(string scanId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var current = db.QuerySingleOrDefault<ComparisonScope>(ComparisonScopes +
            " WHERE id = @scanId AND status = 'completed' AND virtualDisksCaptured = 1", new { scanId }, transaction);
        if (current is null) return null;
        var rows = db.Query<VirtualDiskFinding>("""
            SELECT path, owner, name, source, fileBytes, hostBytes, identity, coverage FROM virtualDisks
            WHERE scanId = @scanId ORDER BY hostBytes DESC, name COLLATE NOCASE, path COLLATE NOCASE
            """, new { scanId }, transaction).AsList();
        if (rows.Count == 0) return new(rows, null, null);

        var previous = db.QuerySingleOrDefault<ComparisonScope>(ComparisonScopes + """

            WHERE id = (SELECT previousId FROM snapshotComparisons WHERE scanId = @scanId)
              AND status = 'completed' AND virtualDisksCaptured = 1
            """, new { scanId }, transaction);
        if (previous is null)
            return new(rows, "Scan the same drive or folder again to track virtual disk growth.", null);
        if (ComparisonLimitation(current, previous) is { } limitation) return new(rows, limitation, null);

        var baseline = db.Query<VirtualDiskFinding>("""
            SELECT identity, MAX(hostBytes) AS hostBytes FROM virtualDisks
            WHERE scanId = @Id AND identity IS NOT NULL AND hostBytes IS NOT NULL
            GROUP BY identity HAVING COUNT(*) = 1
            """, previous, transaction).ToDictionary(row => row.Identity!, row => row.HostBytes!.Value,
                StringComparer.Ordinal);
        var comparedAt = db.ExecuteScalar<string>("SELECT finishedAt FROM scans WHERE id = @Id", previous, transaction);
        var matched = rows.Select(row => row.HostBytes is { } host && row.Identity is { } key &&
            baseline.TryGetValue(key, out var previousBytes) ? row with { GrowthBytes = host - previousBytes } : row).ToArray();
        return matched.Any(row => row.GrowthBytes.HasValue) ? new(matched, null, comparedAt) :
            new(matched, "No virtual disk has a matching measured file in both scans.", null);
    }
}
