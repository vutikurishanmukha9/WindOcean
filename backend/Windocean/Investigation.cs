using Dapper;
using Microsoft.Data.Sqlite;

namespace Windocean;

public sealed record GrowthInvestigation(string? PreviousFinishedAt, string? Limitation,
    long? IndexedChange, long? VolumeUsedChange, long? UnexplainedChange,
    IReadOnlyList<GrowthTotal> Groups, IReadOnlyList<SnapshotChange> Paths);

public sealed record RecoveryResult(string Id, string Root, string Provider, string StartedAt, string? FinishedAt,
    string State, long EstimatedBytes, long? TargetChange, string? WindowsDrive, long? WindowsFreeChange,
    long SelectedItems, long? RemainingItems, string Detail)
{
    public DateTime LocalStartedAt => DateTimeOffset.Parse(StartedAt, System.Globalization.CultureInfo.InvariantCulture).LocalDateTime;
}

public sealed partial class ScanStore
{
    private static void AddInvestigationSchema(SqliteConnection db, SqliteTransaction transaction)
    {
        db.Execute("""
            CREATE TABLE IF NOT EXISTS projectFolders (path TEXT PRIMARY KEY COLLATE NOCASE);
            CREATE TABLE IF NOT EXISTS snapshotGrowthEvidence (
              scanId TEXT NOT NULL, dimension TEXT NOT NULL, label TEXT NOT NULL, kind TEXT NOT NULL,
              beforePath TEXT, afterPath TEXT, allocatedChange INTEGER NOT NULL, owner TEXT
            );
            CREATE INDEX IF NOT EXISTS growth_evidence_scan ON snapshotGrowthEvidence(scanId, dimension, label);
            CREATE TABLE IF NOT EXISTS recoveryHistory (
              id TEXT PRIMARY KEY, root TEXT NOT NULL COLLATE NOCASE, provider TEXT NOT NULL,
              startedAt TEXT NOT NULL, finishedAt TEXT, state TEXT NOT NULL, estimatedBytes INTEGER NOT NULL,
              targetChange INTEGER, windowsDrive TEXT, windowsFreeChange INTEGER, selectedItems INTEGER NOT NULL,
              remainingItems INTEGER, detail TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS recovery_history_scope ON recoveryHistory(root, startedAt DESC);
            PRAGMA user_version = 5;
            """, transaction: transaction);
    }

    internal string[] ProjectFolders()
    {
        using var db = Open();
        return db.Query<string>("SELECT path FROM projectFolders ORDER BY path COLLATE NOCASE").ToArray();
    }

    internal void SetProjectFolder(string path, bool tracked)
    {
        using var db = Open();
        db.Execute(tracked ? "INSERT OR IGNORE INTO projectFolders (path) VALUES (@path)" :
            "DELETE FROM projectFolders WHERE path = @path", new { path });
    }

    public GrowthInvestigation Investigation(string scanId)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var comparison = db.QuerySingleOrDefault<ComparisonTotals>("""
            SELECT p.finishedAt AS previousFinishedAt, c.limitation, c.netAllocatedBytes,
              CASE WHEN c.limitation IS NULL AND n.wholeVolume = 1 AND p.wholeVolume = 1 AND n.totalBytes = p.totalBytes
                THEN p.freeBytes - n.freeBytes END AS volumeUsedChange
            FROM snapshotComparisons c JOIN scans n ON n.id = c.scanId
            LEFT JOIN scans p ON p.id = c.previousId WHERE c.scanId = @scanId
            """, new { scanId }, transaction);
        if (comparison is null || comparison.Limitation is not null)
            return new(comparison?.PreviousFinishedAt, comparison?.Limitation, null, null, null, [], []);
        var groups = db.Query<GrowthTotal>("""
            SELECT dimension, label, bytes FROM snapshotGrowth WHERE scanId = @scanId
            ORDER BY abs(bytes) DESC, dimension, label
            """, new { scanId }, transaction).AsList();
        var paths = db.Query<SnapshotChange>("""
            SELECT kind, beforePath, afterPath, allocatedChange, owner FROM snapshotChanges WHERE scanId = @scanId
            ORDER BY abs(allocatedChange) DESC, COALESCE(afterPath, beforePath), kind
            """, new { scanId }, transaction).AsList();
        return new(comparison.PreviousFinishedAt, null, comparison.NetAllocatedBytes, comparison.VolumeUsedChange,
            comparison.VolumeUsedChange - comparison.NetAllocatedBytes, groups, paths);
    }

    public IReadOnlyList<SnapshotChange> GrowthEvidence(string scanId, GrowthTotal group)
    {
        using var db = Open();
        var evidence = db.Query<SnapshotChange>("""
            SELECT kind, beforePath, afterPath, allocatedChange, owner FROM snapshotGrowthEvidence
            WHERE scanId = @scanId AND dimension = @Dimension AND label = @Label
            ORDER BY abs(allocatedChange) DESC, COALESCE(afterPath, beforePath), kind
            """, new { scanId, group.Dimension, group.Label }).AsList();
        if (evidence.Count > 0) return evidence;
        // Earlier snapshots retain their largest 200 changes across the scope.
        var projectPrefix = Path.EndsInDirectorySeparator(group.Label) ? group.Label :
            group.Label + Path.DirectorySeparatorChar;
        return Changes(scanId).Where(change => group.Dimension == "Owner"
            ? change.Owner == group.Label : MatchesPath(change.BeforePath) || MatchesPath(change.AfterPath)).ToArray();

        bool MatchesPath(string? path) => group.Dimension switch
        {
            "Project" => path?.StartsWith(projectPrefix, StringComparison.OrdinalIgnoreCase) == true,
            "Folder" => string.Equals(Path.GetDirectoryName(path), group.Label, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    internal void StartRecovery(RecoveryResult result)
    {
        using var db = Open();
        db.Execute("PRAGMA synchronous = FULL;");
        db.Execute("""
            INSERT INTO recoveryHistory (id, root, provider, startedAt, state, estimatedBytes, windowsDrive, selectedItems, detail)
            VALUES (@Id, @Root, @Provider, @StartedAt, @State, @EstimatedBytes, @WindowsDrive, @SelectedItems, @Detail)
            """, result);
    }

    internal void FinishRecovery(RecoveryResult result)
    {
        using var db = Open();
        db.Execute("PRAGMA synchronous = FULL;");
        using var transaction = db.BeginTransaction();
        db.Execute("""
            UPDATE recoveryHistory SET finishedAt = @FinishedAt, state = @State, targetChange = @TargetChange,
              windowsFreeChange = @WindowsFreeChange, remainingItems = @RemainingItems, detail = @Detail
            WHERE id = @Id AND state = 'Running';
            DELETE FROM recoveryHistory WHERE id IN (
              SELECT id FROM recoveryHistory WHERE root = @Root AND state <> 'Running'
              ORDER BY startedAt DESC, rowid DESC LIMIT -1 OFFSET 30
            );
            """, result, transaction);
        transaction.Commit();
    }

    public IReadOnlyList<RecoveryResult> Recoveries(string root)
    {
        using var db = Open();
        return db.Query<RecoveryResult>("""
            SELECT id, root, provider, startedAt, finishedAt, state, estimatedBytes, targetChange, windowsDrive,
              windowsFreeChange, selectedItems, remainingItems, detail
            FROM recoveryHistory WHERE root = @root ORDER BY startedAt DESC, rowid DESC LIMIT 30
            """, new { root }).AsList();
    }

    private sealed record ComparisonTotals(string? PreviousFinishedAt, string? Limitation,
        long NetAllocatedBytes, long? VolumeUsedChange)
    {
        // SQLite reports a NULL CASE result without an integer type. Let Dapper map the nullable property.
        public ComparisonTotals() : this(null, null, 0, null) { }
    }
}
