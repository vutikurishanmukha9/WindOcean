using Dapper;
using Microsoft.Data.Sqlite;

namespace Windocean;

public sealed partial class ScanStore
{
    private sealed record ComparisonScope(string Id, string? VolumeKey, string? Filesystem,
        string? RuleVersion, string? SkipSignature, long Issues, long ReparsePoints);

    private static void AddSnapshotSchema(SqliteConnection db, SqliteTransaction transaction)
    {
        AddColumns("scans", ["wholeVolume INTEGER NOT NULL DEFAULT 0", "volumeKey TEXT", "filesystem TEXT",
            "ruleVersion TEXT", "skipSignature TEXT"]);
        AddColumns("entries", ["attributes INTEGER NOT NULL DEFAULT 0", "modifiedTicks INTEGER NOT NULL DEFAULT 0",
            "identity TEXT", "evidence TEXT"]);
        db.Execute("""
            CREATE TABLE IF NOT EXISTS snapshotComparisons (
              scanId TEXT PRIMARY KEY, previousId TEXT NOT NULL, limitation TEXT,
              added INTEGER NOT NULL DEFAULT 0, removed INTEGER NOT NULL DEFAULT 0,
              resized INTEGER NOT NULL DEFAULT 0, renamed INTEGER NOT NULL DEFAULT 0,
              netAllocatedBytes INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS snapshotChanges (
              scanId TEXT NOT NULL, kind TEXT NOT NULL, beforePath TEXT, afterPath TEXT,
              allocatedChange INTEGER NOT NULL, owner TEXT
            );
            CREATE INDEX IF NOT EXISTS changes_scan ON snapshotChanges(scanId);
            CREATE TABLE IF NOT EXISTS snapshotGrowth (
              scanId TEXT NOT NULL, dimension TEXT NOT NULL, label TEXT NOT NULL, bytes INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS growth_scan ON snapshotGrowth(scanId, dimension);
            PRAGMA user_version = 3;
            """, transaction: transaction);

        void AddColumns(string table, string[] columns)
        {
            var existing = db.Query<string>($"SELECT name FROM pragma_table_info('{table}')",
                transaction: transaction).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
                if (!existing.Contains(column[..column.IndexOf(' ')]))
                    db.Execute($"ALTER TABLE {table} ADD COLUMN {column}", transaction: transaction);
        }
    }

    private static void SaveComparison(SqliteConnection db, SqliteTransaction transaction, ScanStatus scan)
    {
        const string scope = "SELECT id, volumeKey, filesystem, ruleVersion, skipSignature, issues, reparsePoints FROM scans";
        var previous = db.QueryFirstOrDefault<ComparisonScope>(scope + """
             WHERE root = @Root AND id <> @Id AND status = 'completed'
             ORDER BY finishedAt DESC, rowid DESC LIMIT 1
            """, scan, transaction);
        if (previous is null) return;
        var current = db.QuerySingle<ComparisonScope>(scope + " WHERE id = @Id", scan, transaction);
        string? limit = null;
        if (current.VolumeKey is null || previous.VolumeKey is null)
            limit = "Both scans need a verified volume identity.";
        else if (previous.VolumeKey != current.VolumeKey || previous.Filesystem != current.Filesystem)
            limit = "The volume or filesystem changed.";
        else if (current.RuleVersion is null || previous.RuleVersion != current.RuleVersion)
            limit = "The attribution rule version changed or was unavailable.";
        else if (current.Issues != previous.Issues || current.ReparsePoints != previous.ReparsePoints ||
            current.SkipSignature is null || previous.SkipSignature != current.SkipSignature)
            limit = "The set of unreadable or excluded paths changed. Growth is unknown.";
        var parameters = new { scanId = current.Id, previousId = previous.Id, limit };
        db.Execute("""
            INSERT INTO snapshotComparisons (scanId, previousId, limitation) VALUES (@scanId, @previousId, @limit)
            """, parameters, transaction);
        if (limit is not null) return;

        db.Execute("""
            CREATE TEMP TABLE comparedFiles (
              scanId TEXT NOT NULL, id INTEGER NOT NULL, path TEXT NOT NULL COLLATE NOCASE, identity TEXT,
              bytes INTEGER NOT NULL, logical INTEGER NOT NULL, owner TEXT NOT NULL, folder TEXT NOT NULL, project TEXT,
              countedPath TEXT NOT NULL,
              PRIMARY KEY(scanId, id)
            ) WITHOUT ROWID;
            INSERT INTO comparedFiles (scanId, id, path, identity, bytes, logical, owner, folder, project, countedPath)
            WITH candidates AS (
              SELECT f.scanId, f.id, f.path, f.identity, f.allocatedBytes, f.logicalBytes,
                COALESCE(a.name, CASE WHEN f.category = 'Shared files' THEN 'Shared' ELSE 'Unattributed' END) AS owner,
                COALESCE(d.path, '') AS folder, f.category,
                (SELECT path FROM projectFolders p WHERE substr(f.path, 1, length(p.path) + 1) = p.path || char(92) COLLATE NOCASE
                  ORDER BY length(p.path) DESC LIMIT 1) AS project
              FROM entries f
              LEFT JOIN entries d ON d.scanId = f.scanId AND d.id = f.parentId
              LEFT JOIN applications a ON a.scanId = f.scanId AND a.id = f.applicationId
              WHERE f.scanId IN (@scanId, @previousId) AND f.kind = 'file'
            ), sharedIdentities AS (
              SELECT DISTINCT scanId, identity FROM candidates
              WHERE identity IS NOT NULL AND category = 'Shared files' AND allocatedBytes = 0
            ), identified AS (
              SELECT c.*, row_number() OVER (links ORDER BY path COLLATE NOCASE, path) AS representative,
                FIRST_VALUE(owner) OVER (links ORDER BY allocatedBytes DESC, path COLLATE NOCASE, path) AS countedOwner,
                FIRST_VALUE(folder) OVER (links ORDER BY allocatedBytes DESC, path COLLATE NOCASE, path) AS countedFolder,
                FIRST_VALUE(project) OVER (links ORDER BY allocatedBytes DESC, path COLLATE NOCASE, path) AS countedProject,
                FIRST_VALUE(path) OVER (links ORDER BY allocatedBytes DESC, path COLLATE NOCASE, path) AS countedPath,
                SUM(allocatedBytes) OVER links AS bytes
              FROM candidates c JOIN sharedIdentities USING (scanId, identity)
              WINDOW links AS (PARTITION BY c.scanId, c.identity)
            )
            SELECT scanId, id, path, identity, allocatedBytes, logicalBytes, owner, folder, project, path
            FROM candidates c WHERE NOT EXISTS (
              SELECT 1 FROM sharedIdentities s WHERE s.scanId = c.scanId AND s.identity = c.identity
            )
            UNION ALL
            SELECT scanId, id, path, identity, bytes, logicalBytes, countedOwner, countedFolder, countedProject, countedPath
            FROM identified WHERE representative = 1;
            CREATE INDEX temp.compared_identity ON comparedFiles(scanId, identity);
            CREATE INDEX temp.compared_path ON comparedFiles(scanId, path);
            CREATE TEMP TABLE comparedPairs (
              oldId INTEGER PRIMARY KEY, newId INTEGER NOT NULL UNIQUE
            );
            INSERT OR IGNORE INTO comparedPairs (oldId, newId)
            SELECT o.id, n.id FROM comparedFiles o JOIN comparedFiles n ON n.scanId = @scanId AND n.identity = o.identity
            WHERE o.scanId = @previousId ORDER BY o.id, n.id;
            INSERT OR IGNORE INTO comparedPairs (oldId, newId)
            SELECT o.id, n.id FROM comparedFiles o JOIN comparedFiles n ON n.scanId = @scanId AND n.path = o.path
            WHERE o.scanId = @previousId AND (o.identity IS NULL OR n.identity IS NULL) ORDER BY o.id, n.id;
            CREATE TEMP TABLE comparedChanges AS
            SELECT CASE WHEN o.path <> n.path COLLATE BINARY THEN 'Renamed'
              WHEN o.bytes <> n.bytes OR o.logical <> n.logical THEN 'Resized' ELSE 'Reattributed' END AS kind,
              o.path AS beforePath, n.path AS afterPath, n.bytes - o.bytes AS allocatedChange, n.owner AS owner,
              (o.bytes <> n.bytes OR o.logical <> n.logical) AS resized,
              o.bytes AS beforeBytes, n.bytes AS afterBytes, o.owner AS beforeOwner, n.owner AS afterOwner,
              o.folder AS beforeFolder, n.folder AS afterFolder, o.project AS beforeProject, n.project AS afterProject,
              o.countedPath AS beforeCountedPath, n.countedPath AS afterCountedPath
            FROM comparedPairs p
            JOIN comparedFiles o ON o.scanId = @previousId AND o.id = p.oldId
            JOIN comparedFiles n ON n.scanId = @scanId AND n.id = p.newId
            WHERE o.path <> n.path COLLATE BINARY OR o.bytes <> n.bytes OR o.logical <> n.logical
              OR o.owner <> n.owner OR o.folder <> n.folder COLLATE NOCASE OR o.project IS NOT n.project
            UNION ALL
            SELECT 'Added', NULL, n.path, n.bytes, n.owner, 0, 0, n.bytes, NULL, n.owner, NULL, n.folder, NULL, n.project,
              NULL, n.countedPath FROM comparedFiles n
            WHERE n.scanId = @scanId AND NOT EXISTS (SELECT 1 FROM comparedPairs p WHERE p.newId = n.id)
            UNION ALL
            SELECT 'Removed', o.path, NULL, -o.bytes, o.owner, 0, o.bytes, 0, o.owner, NULL, o.folder, NULL, o.project, NULL,
              o.countedPath, NULL FROM comparedFiles o
            WHERE o.scanId = @previousId AND NOT EXISTS (SELECT 1 FROM comparedPairs p WHERE p.oldId = o.id);
            UPDATE snapshotComparisons SET (added, removed, resized, renamed, netAllocatedBytes) = (
              SELECT COALESCE(SUM(kind = 'Added'), 0), COALESCE(SUM(kind = 'Removed'), 0),
                COALESCE(SUM(resized), 0), COALESCE(SUM(kind = 'Renamed'), 0), COALESCE(SUM(allocatedChange), 0)
              FROM comparedChanges
            ) WHERE scanId = @scanId;
            INSERT INTO snapshotChanges (scanId, kind, beforePath, afterPath, allocatedChange, owner)
            SELECT @scanId, kind, beforePath, afterPath, allocatedChange, owner FROM comparedChanges
            ORDER BY abs(allocatedChange) DESC, COALESCE(afterPath, beforePath), kind LIMIT 200;
            INSERT INTO snapshotGrowth (scanId, dimension, label, bytes)
            SELECT @scanId, 'Owner', owner, SUM(CASE WHEN scanId = @scanId THEN bytes ELSE -bytes END) AS net
            FROM comparedFiles GROUP BY owner HAVING net <> 0 ORDER BY abs(net) DESC, owner LIMIT 25;
            INSERT INTO snapshotGrowth (scanId, dimension, label, bytes)
            SELECT @scanId, 'Folder', folder, SUM(CASE WHEN scanId = @scanId THEN bytes ELSE -bytes END) AS net
            FROM comparedFiles GROUP BY folder HAVING net <> 0 ORDER BY abs(net) DESC, folder LIMIT 25;
            INSERT INTO snapshotGrowth (scanId, dimension, label, bytes)
            SELECT @scanId, 'Project', project, SUM(CASE WHEN scanId = @scanId THEN bytes ELSE -bytes END) AS net
            FROM comparedFiles WHERE project IS NOT NULL GROUP BY project HAVING net <> 0 ORDER BY abs(net) DESC, project LIMIT 25;
            INSERT INTO snapshotGrowthEvidence (scanId, dimension, label, kind, beforePath, afterPath, allocatedChange, owner)
            WITH sides AS (
              SELECT rowid AS changeId, 'Owner' AS dimension, beforeOwner AS label, -beforeBytes AS bytes FROM comparedChanges WHERE beforeBytes > 0
              UNION ALL SELECT rowid, 'Owner', afterOwner, afterBytes FROM comparedChanges WHERE afterBytes > 0
              UNION ALL SELECT rowid, 'Folder', beforeFolder, -beforeBytes FROM comparedChanges WHERE beforeBytes > 0
              UNION ALL SELECT rowid, 'Folder', afterFolder, afterBytes FROM comparedChanges WHERE afterBytes > 0
              UNION ALL SELECT rowid, 'Project', beforeProject, -beforeBytes FROM comparedChanges WHERE beforeProject IS NOT NULL AND beforeBytes > 0
              UNION ALL SELECT rowid, 'Project', afterProject, afterBytes FROM comparedChanges WHERE afterProject IS NOT NULL AND afterBytes > 0
            ), contributions AS (
              SELECT changeId, s.dimension, s.label, SUM(s.bytes) AS bytes FROM sides s
              JOIN snapshotGrowth g ON g.scanId = @scanId AND g.dimension = s.dimension AND g.label = s.label
              GROUP BY changeId, s.dimension, s.label HAVING SUM(s.bytes) <> 0
            ), ranked AS (
              SELECT *, row_number() OVER (PARTITION BY dimension, label ORDER BY abs(bytes) DESC, changeId) AS rank
              FROM contributions
            )
            SELECT @scanId, r.dimension, r.label, c.kind, c.beforeCountedPath, c.afterCountedPath, r.bytes, c.owner
            FROM ranked r JOIN comparedChanges c ON c.rowid = r.changeId WHERE r.rank <= 20;
            DROP TABLE comparedChanges;
            DROP TABLE comparedPairs;
            DROP TABLE comparedFiles;
            """, parameters, transaction);
    }

    private static void TrimHistory(SqliteConnection db, SqliteTransaction transaction, string root)
    {
        db.Execute("""
            DELETE FROM scans WHERE id IN (
              SELECT id FROM scans WHERE root = @root AND status = 'completed'
              ORDER BY finishedAt DESC, rowid DESC LIMIT -1 OFFSET (
                SELECT COALESCE((SELECT value FROM settings WHERE name = 'snapshotRetention'), 30)
              )
            ) OR id IN (
              SELECT id FROM scans WHERE root = @root AND status IN ('cancelled', 'failed', 'interrupted')
              ORDER BY finishedAt DESC, rowid DESC LIMIT -1 OFFSET 10
            );
            DELETE FROM scanIssues WHERE scanId NOT IN (SELECT id FROM scans);
            DELETE FROM categories WHERE scanId NOT IN (SELECT id FROM scans);
            DELETE FROM snapshotGrowth WHERE scanId NOT IN (SELECT id FROM scans);
            DELETE FROM snapshotGrowthEvidence WHERE scanId NOT IN (SELECT id FROM scans);
            DELETE FROM snapshotChanges WHERE scanId NOT IN (SELECT id FROM scans);
            DELETE FROM snapshotComparisons WHERE scanId NOT IN (SELECT id FROM scans);
            """, new { root }, transaction);
    }

    public int SnapshotRetention()
    {
        using var db = Open();
        return db.ExecuteScalar<int>("SELECT COALESCE((SELECT value FROM settings WHERE name = 'snapshotRetention'), 30)");
    }

    public void SetSnapshotRetention(int count)
    {
        if (count is not (5 or 15 or 30)) throw new ArgumentOutOfRangeException(nameof(count));
        using var db = Open();
        db.Execute("""
            INSERT INTO settings (name, value) VALUES ('snapshotRetention', @count)
            ON CONFLICT(name) DO UPDATE SET value = excluded.value
            """, new { count });
    }

    public ScopeCoverage? Coverage(string scanId)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<ScopeCoverage>("""
            SELECT totalBytes, freeBytes, wholeVolume AS wholeVolumeFlag, ruleVersion FROM scans WHERE id = @scanId
            """, new { scanId });
    }

    public SnapshotComparison? Comparison(string scanId)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<SnapshotComparison>("SELECT * FROM snapshotComparisons WHERE scanId = @scanId", new { scanId });
    }

    public IReadOnlyList<string> ComparableHistory(string root)
    {
        using var db = Open();
        return db.Query<string>("""
            SELECT c.scanId FROM scans s JOIN snapshotComparisons c ON c.scanId = s.id
            WHERE s.root = @root AND c.limitation IS NULL
            """, new { root }).AsList();
    }

    public IReadOnlyList<SnapshotChange> Changes(string scanId)
    {
        using var db = Open();
        return db.Query<SnapshotChange>("""
            SELECT kind, beforePath, afterPath, allocatedChange, owner FROM snapshotChanges WHERE scanId = @scanId
            ORDER BY abs(allocatedChange) DESC, COALESCE(afterPath, beforePath), kind
            """, new { scanId }).AsList();
    }

    public IReadOnlyList<GrowthTotal> Growth(string scanId)
    {
        using var db = Open();
        return db.Query<GrowthTotal>("""
            SELECT dimension, label, bytes FROM snapshotGrowth WHERE scanId = @scanId
            ORDER BY dimension DESC, abs(bytes) DESC, label
            """, new { scanId }).AsList();
    }
}
