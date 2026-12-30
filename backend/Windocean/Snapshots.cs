using System.IO.Compression;
using Dapper;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Windocean;

public sealed partial class ScanStore
{
    private sealed record ComparisonScope(string Id, string Root, long ComparisonData,
        string? VolumeKey, string? Filesystem,
        string? RuleVersion, string? SkipSignature, long Issues, long ReparsePoints,
        long Files, long Directories, long AllocatedBytes);
    private sealed record ComparisonWork(ComparisonScope Current, ComparisonScope Previous);
    private const string ComparisonScopes = """
        SELECT id, root, comparisonData, volumeKey, filesystem,
          ruleVersion, skipSignature, issues, reparsePoints, files, directories, allocatedBytes FROM scans
        """;
    private const string SummaryOnlyComparison = "File details were not retained for one or both scans. Choose a pair with file details.";
    private const string PendingComparison = "Snapshot saved. File changes are still being compared.";
    private const string InterruptedComparison = "The comparison stopped before it finished. The snapshot is available.";
    private const string SkippedComparison = "Comparison cancelled. The snapshot is available.";
    private const string FailedComparison = "The comparison could not finish. The snapshot is available.";

    private static void AddSnapshotSchema(SqliteConnection db, SqliteTransaction transaction)
    {
        AddMissingColumns(db, transaction, "scans", ["wholeVolume INTEGER NOT NULL DEFAULT 0", "volumeKey TEXT", "filesystem TEXT",
            "ruleVersion TEXT", "skipSignature TEXT"]);
        AddMissingColumns(db, transaction, "entries", ["attributes INTEGER NOT NULL DEFAULT 0", "modifiedTicks INTEGER NOT NULL DEFAULT 0",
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

    }

    private static ComparisonWork? PrepareComparison(SqliteConnection db, SqliteTransaction transaction, ScanStatus scan)
    {
        var previous = db.QueryFirstOrDefault<ComparisonScope>(ComparisonScopes + """
             WHERE root = @Root AND status = 'completed'
               AND (finishedAt < @FinishedAt OR
                 (finishedAt = @FinishedAt AND rowid < (SELECT rowid FROM scans WHERE id = @Id)))
             ORDER BY finishedAt DESC, rowid DESC LIMIT 1
            """, scan, transaction);
        if (previous is null) return null;
        var current = db.QuerySingle<ComparisonScope>(ComparisonScopes + " WHERE id = @Id", scan, transaction);
        var limit = ComparisonLimitation(current, previous);
        db.Execute("""
            INSERT INTO snapshotComparisons (scanId, previousId, limitation) VALUES (@scanId, @previousId, @limit)
            """, new { scanId = current.Id, previousId = previous.Id, limit = limit ?? PendingComparison }, transaction);
        return limit is null ? new(current, previous) : null;
    }

    private static string? ComparisonLimitation(ComparisonScope current, ComparisonScope previous)
    {
        if (current.VolumeKey is null || previous.VolumeKey is null)
            return "Both scans need a verified volume identity.";
        if (previous.VolumeKey != current.VolumeKey || previous.Filesystem != current.Filesystem)
            return "The volume or filesystem changed.";
        if (current.RuleVersion is null || previous.RuleVersion != current.RuleVersion)
            return "The attribution rule version changed or was unavailable.";
        if (current.Issues != previous.Issues || current.ReparsePoints != previous.ReparsePoints ||
            current.SkipSignature is null || previous.SkipSignature != current.SkipSignature)
            return "The set of unreadable or excluded paths changed. Growth is unknown.";
        return current.ComparisonData == 0 || previous.ComparisonData == 0 ? SummaryOnlyComparison : null;
    }

    private const string LiveComparisonFiles = """
        SELECT f.scanId, f.id, f.path, f.identity, f.allocatedBytes, f.logicalBytes,
          COALESCE(a.name, CASE WHEN f.category = 'Shared files' THEN 'Shared' ELSE 'Unattributed' END) AS owner,
          COALESCE(d.path, '') AS folder, f.category = 'Shared files' AS shared
        FROM entries f
        LEFT JOIN entries d ON d.scanId = f.scanId AND d.id = f.parentId
        LEFT JOIN applications a ON a.scanId = f.scanId AND a.id = f.applicationId
        """;

    private static void ComputeComparison(SqliteConnection db, SqliteTransaction transaction, ComparisonWork work,
        CancellationToken cancellation, bool includeEvidence = false)
    {
        var (current, previous) = work;
        var parameters = new { scanId = current.Id, previousId = previous.Id };
        db.Execute("""
            CREATE TEMP TABLE pairSummary AS SELECT * FROM main.snapshotComparisons WHERE 0;
            CREATE TEMP TABLE pairGrowth AS SELECT * FROM main.snapshotGrowth WHERE 0;
            CREATE TEMP TABLE pairChanges AS SELECT * FROM main.snapshotChanges WHERE 0;
            INSERT INTO pairSummary VALUES (@scanId, @previousId, NULL, 0, 0, 0, 0, 0);
            """, parameters, transaction);
        if (includeEvidence) db.Execute("""
            CREATE TEMP TABLE pairEvidence AS SELECT * FROM main.snapshotGrowthEvidence WHERE 0;
            """, transaction: transaction);
        if (current.ComparisonData == 1 && previous.ComparisonData == 1 &&
            current.Files == previous.Files && current.Directories == previous.Directories &&
            current.AllocatedBytes == previous.AllocatedBytes && ComparisonInputsMatch(db, transaction, current.Id, previous.Id))
            return;

        db.Execute($"""
            CREATE TEMP TABLE comparedFiles (
              scanId TEXT NOT NULL, id INTEGER NOT NULL, path TEXT NOT NULL COLLATE NOCASE, identity TEXT,
              bytes INTEGER NOT NULL, logical INTEGER NOT NULL, owner TEXT NOT NULL, folder TEXT NOT NULL,
              shared INTEGER NOT NULL, countedPath TEXT,
              PRIMARY KEY(scanId, id)
            ) WITHOUT ROWID;
            INSERT INTO comparedFiles (scanId, id, path, identity, bytes, logical, owner, folder, shared)
            {LiveComparisonFiles}
            WHERE f.scanId IN (@scanId, @previousId) AND f.kind = 'file' AND f.unmeasuredFiles = 0
            ORDER BY f.scanId, f.id;
            """, parameters, transaction);
        if (current.ComparisonData == 2 || previous.ComparisonData == 2)
            LoadArchivedComparisonFiles(db, transaction, work, cancellation);
        db.Execute("""
            CREATE INDEX temp.compared_identity ON comparedFiles(scanId, identity);
            -- Only hard-link groups need normalization. Leave the other rows in place.
            CREATE TEMP TABLE countedLinks AS
            WITH sharedIdentities AS (
              SELECT DISTINCT scanId, identity FROM comparedFiles
              WHERE shared = 1 AND identity IS NOT NULL AND bytes = 0
            )
            SELECT c.scanId, c.id, c.path, c.identity, c.logical,
              row_number() OVER (links ORDER BY path COLLATE NOCASE, path) AS representative,
              FIRST_VALUE(owner) OVER (links ORDER BY bytes DESC, path COLLATE NOCASE, path) AS countedOwner,
              FIRST_VALUE(folder) OVER (links ORDER BY bytes DESC, path COLLATE NOCASE, path) AS countedFolder,
              FIRST_VALUE(path) OVER (links ORDER BY bytes DESC, path COLLATE NOCASE, path) AS countedPath,
              SUM(bytes) OVER links AS totalBytes
            FROM sharedIdentities s CROSS JOIN comparedFiles c INDEXED BY compared_identity
            WHERE c.scanId = s.scanId AND c.identity = s.identity
            WINDOW links AS (PARTITION BY c.scanId, c.identity);
            DELETE FROM comparedFiles WHERE (scanId, id) IN (SELECT scanId, id FROM countedLinks);
            INSERT INTO comparedFiles (scanId, id, path, identity, bytes, logical, owner, folder, shared, countedPath)
            SELECT scanId, id, path, identity, totalBytes, logical, countedOwner, countedFolder, 0, countedPath
            FROM countedLinks WHERE representative = 1;
            DROP TABLE countedLinks;
            CREATE TEMP TABLE comparedPairs (
              oldId INTEGER PRIMARY KEY, newId INTEGER NOT NULL UNIQUE
            );
            INSERT OR IGNORE INTO comparedPairs (oldId, newId)
            SELECT o.id, n.id FROM comparedFiles o NOT INDEXED
            CROSS JOIN comparedFiles n INDEXED BY compared_identity
            WHERE o.scanId = @previousId AND n.scanId = @scanId AND n.identity = o.identity ORDER BY o.id, n.id;
            """, parameters, transaction);
        if (db.ExecuteScalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM comparedFiles INDEXED BY compared_identity
              WHERE scanId IN (@scanId, @previousId) AND identity IS NULL)
            """, parameters, transaction))
            db.Execute("""
            CREATE INDEX temp.compared_path ON comparedFiles(scanId, path);
            -- Only entries without an identity need path matching. Seek the other snapshot by path.
            INSERT OR IGNORE INTO comparedPairs (oldId, newId)
            SELECT o.id AS oldId, n.id AS newId FROM comparedFiles o INDEXED BY compared_identity
            CROSS JOIN comparedFiles n INDEXED BY compared_path
            WHERE o.scanId = @previousId AND o.identity IS NULL AND n.scanId = @scanId AND n.path = o.path
            UNION ALL
            SELECT o.id, n.id FROM comparedFiles n INDEXED BY compared_identity
            CROSS JOIN comparedFiles o INDEXED BY compared_path
            WHERE n.scanId = @scanId AND n.identity IS NULL AND o.scanId = @previousId
              AND o.identity IS NOT NULL AND o.path = n.path
            ORDER BY oldId, newId;
            """, parameters, transaction);
        db.Execute("""
            -- Keep case-only group differences for growth totals, without listing them as changed paths.
            CREATE TEMP TABLE comparedChanges AS
            WITH differences AS (
              SELECT CASE WHEN o.path <> n.path COLLATE BINARY THEN 'Renamed'
                WHEN o.bytes <> n.bytes OR o.logical <> n.logical THEN 'Resized' END AS kind,
                o.path AS beforePath, n.path AS afterPath, n.bytes - o.bytes AS allocatedChange, n.owner AS owner,
                (o.bytes <> n.bytes OR o.logical <> n.logical) AS resized,
                o.bytes AS beforeBytes, n.bytes AS afterBytes, o.owner AS beforeOwner, n.owner AS afterOwner,
                o.folder AS beforeFolder, n.folder AS afterFolder,
                COALESCE(o.countedPath, o.path) AS beforeCountedPath, COALESCE(n.countedPath, n.path) AS afterCountedPath
              FROM comparedPairs p
              CROSS JOIN comparedFiles o ON o.scanId = @previousId AND o.id = p.oldId
              CROSS JOIN comparedFiles n ON n.scanId = @scanId AND n.id = p.newId
              WHERE o.path <> n.path COLLATE BINARY OR o.bytes <> n.bytes OR o.logical <> n.logical
                 OR o.owner <> n.owner COLLATE BINARY OR o.folder <> n.folder COLLATE BINARY
                 OR o.countedPath IS NOT n.countedPath COLLATE BINARY
              UNION ALL
              SELECT 'Added', NULL, n.path, n.bytes, n.owner, 0, 0, n.bytes, NULL, n.owner, NULL, n.folder,
                NULL, COALESCE(n.countedPath, n.path) FROM comparedFiles n
              WHERE n.scanId = @scanId AND NOT EXISTS (SELECT 1 FROM comparedPairs p WHERE p.newId = n.id)
              UNION ALL
              SELECT 'Removed', o.path, NULL, -o.bytes, o.owner, 0, o.bytes, 0, o.owner, NULL, o.folder, NULL,
                COALESCE(o.countedPath, o.path), NULL FROM comparedFiles o
              WHERE o.scanId = @previousId AND NOT EXISTS (SELECT 1 FROM comparedPairs p WHERE p.oldId = o.id)
            ), attributed AS MATERIALIZED (
              SELECT *,
                (SELECT path FROM projectFolders p WHERE starts_folded(beforeCountedPath, rtrim(p.path, char(92)) || char(92))
                   ORDER BY length(p.path) DESC LIMIT 1) AS beforeProject,
                (SELECT path FROM projectFolders p WHERE starts_folded(afterCountedPath, rtrim(p.path, char(92)) || char(92))
                   ORDER BY length(p.path) DESC LIMIT 1) AS afterProject
              FROM differences
            )
            SELECT COALESCE(kind, CASE WHEN beforeOwner <> afterOwner COLLATE WINDOWS_NOCASE
              OR beforeFolder <> afterFolder COLLATE WINDOWS_NOCASE
              OR beforeProject IS NOT afterProject COLLATE WINDOWS_NOCASE THEN 'Reattributed' END) AS kind,
              beforePath, afterPath, allocatedChange, owner, resized, beforeBytes, afterBytes, beforeOwner, afterOwner,
              beforeFolder, afterFolder, beforeProject, afterProject, beforeCountedPath, afterCountedPath
            FROM attributed
            WHERE kind IS NOT NULL OR beforeOwner <> afterOwner COLLATE BINARY
              OR beforeFolder <> afterFolder COLLATE BINARY OR beforeProject IS NOT afterProject COLLATE BINARY;
            UPDATE pairSummary SET (added, removed, resized, renamed, netAllocatedBytes) = (
              SELECT COALESCE(SUM(kind = 'Added'), 0), COALESCE(SUM(kind = 'Removed'), 0),
                COALESCE(SUM(resized), 0), COALESCE(SUM(kind = 'Renamed'), 0), COALESCE(SUM(allocatedChange), 0)
              FROM comparedChanges
            ) WHERE scanId = @scanId;
            INSERT INTO pairChanges (scanId, kind, beforePath, afterPath, allocatedChange, owner)
            SELECT @scanId, kind, beforePath, afterPath, allocatedChange, owner FROM comparedChanges
            WHERE kind IS NOT NULL
            ORDER BY abs(allocatedChange) DESC, COALESCE(afterPath, beforePath), kind LIMIT 200;
            -- Identical rows cancel out of all three growth totals. Share the changed contributions with evidence.
            CREATE TEMP TABLE comparedGrowthSides AS
              SELECT rowid AS changeId, 'Owner' AS dimension, beforeOwner AS label, -beforeBytes AS bytes FROM comparedChanges WHERE beforeBytes > 0
              UNION ALL SELECT rowid, 'Owner', afterOwner, afterBytes FROM comparedChanges WHERE afterBytes > 0
              UNION ALL SELECT rowid, 'Folder', beforeFolder, -beforeBytes FROM comparedChanges WHERE beforeBytes > 0
              UNION ALL SELECT rowid, 'Folder', afterFolder, afterBytes FROM comparedChanges WHERE afterBytes > 0
              UNION ALL SELECT rowid, 'Project', beforeProject, -beforeBytes FROM comparedChanges WHERE beforeProject IS NOT NULL AND beforeBytes > 0
              UNION ALL SELECT rowid, 'Project', afterProject, afterBytes FROM comparedChanges WHERE afterProject IS NOT NULL AND afterBytes > 0;
            INSERT INTO pairGrowth (scanId, dimension, label, bytes)
            WITH totals AS (
              SELECT dimension, label, SUM(bytes) AS net FROM comparedGrowthSides
              GROUP BY dimension, label HAVING SUM(bytes) <> 0
            ), ranked AS (
              SELECT dimension, label, net,
                row_number() OVER (PARTITION BY dimension ORDER BY abs(net) DESC, label) AS rank FROM totals
            )
            SELECT @scanId, dimension, label, net FROM ranked WHERE rank <= 25;
            """, parameters, transaction);
        if (includeEvidence) db.Execute("""
            INSERT INTO pairEvidence (scanId, dimension, label, kind, beforePath, afterPath, allocatedChange, owner)
            WITH contributions AS (
              SELECT changeId, s.dimension, s.label, SUM(s.bytes) AS bytes FROM comparedGrowthSides s
              JOIN pairGrowth g ON g.scanId = @scanId AND g.dimension = s.dimension AND g.label = s.label
              JOIN comparedChanges c ON c.rowid = s.changeId AND c.kind IS NOT NULL
              GROUP BY changeId, s.dimension, s.label HAVING SUM(s.bytes) <> 0
            ), ranked AS (
              SELECT *, row_number() OVER (PARTITION BY dimension, label ORDER BY abs(bytes) DESC, changeId) AS rank
              FROM contributions
            )
            SELECT @scanId, r.dimension, r.label, c.kind, c.beforeCountedPath, c.afterCountedPath, r.bytes, c.owner
            FROM ranked r JOIN comparedChanges c ON c.rowid = r.changeId WHERE r.rank <= 20;
            """, parameters, transaction);
        db.Execute("""
            DROP TABLE comparedGrowthSides; DROP TABLE comparedChanges; DROP TABLE comparedPairs; DROP TABLE comparedFiles;
            """, transaction: transaction);
    }

    // Each row in the new scan must have a matching old key and inputs. Equal counts rule out old-only rows.
    private static bool ComparisonInputsMatch(SqliteConnection db, SqliteTransaction transaction, string scanId, string previousId) =>
        db.ExecuteScalar<bool>("""
            SELECT NOT EXISTS (
              SELECT 1 FROM entries n
              LEFT JOIN entries o ON o.scanId = @previousId AND o.id = n.id
              WHERE n.scanId = @scanId AND (
                o.id IS NULL OR o.kind IS NOT n.kind OR o.path IS NOT n.path OR o.parentId IS NOT n.parentId
                OR (n.kind = 'file' AND (o.identity IS NOT n.identity OR o.allocatedBytes IS NOT n.allocatedBytes
                  OR o.logicalBytes IS NOT n.logicalBytes OR o.category IS NOT n.category OR o.unmeasuredFiles IS NOT n.unmeasuredFiles
                  OR o.applicationId IS NOT n.applicationId))
              )
            ) AND (SELECT COUNT(*) FROM entries WHERE scanId = @scanId) =
                  (SELECT COUNT(*) FROM entries WHERE scanId = @previousId)
            AND NOT EXISTS (
              SELECT 1 FROM applications n LEFT JOIN applications o ON o.scanId = @previousId AND o.id = n.id
              WHERE n.scanId = @scanId AND (o.id IS NULL OR o.name IS NOT n.name)
            ) AND NOT EXISTS (
              SELECT 1 FROM applications o WHERE o.scanId = @previousId AND NOT EXISTS (
                SELECT 1 FROM applications n WHERE n.scanId = @scanId AND n.id = o.id
              )
            );
            """, new { scanId, previousId }, transaction);

    private static void ArchiveScanDetails(SqliteConnection db, IReadOnlyList<string> ids, CancellationToken cancellation)
    {
        if (ids.Count == 0) return;
        WatchCancellation(db, cancellation);
        try
        {
            foreach (var id in ids)
            {
                cancellation.ThrowIfCancellationRequested();
                using var transaction = db.BeginTransaction();
                if (!db.ExecuteScalar<bool>("""
                    SELECT EXISTS (
                      SELECT 1 FROM scans older WHERE older.id = @id AND older.status = 'completed' AND older.comparisonData = 1
                        AND EXISTS (SELECT 1 FROM scans newer WHERE newer.root = older.root AND newer.status = 'completed'
                          AND (newer.finishedAt > older.finishedAt OR
                               (newer.finishedAt = older.finishedAt AND newer.rowid > older.rowid)))
                        AND NOT EXISTS (SELECT 1 FROM snapshotComparisons WHERE previousId = older.id AND limitation = @pending)
                        AND NOT EXISTS (SELECT 1 FROM scans active WHERE active.root = older.root
                          AND active.status IN ('queued', 'running'))
                    )
                    """, new { id, pending = PendingComparison }, transaction))
                    continue;
                using var read = db.CreateCommand();
                read.Transaction = transaction;
                read.CommandText = LiveComparisonFiles + " WHERE f.scanId = @id AND f.kind = 'file' AND f.unmeasuredFiles = 0 ORDER BY f.id";
                read.Parameters.AddWithValue("@id", id);
                using (var rows = read.ExecuteReader())
                {
                    var hasRow = rows.Read();
                    for (var part = 0; hasRow; part++)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        using var metadata = new MemoryStream();
                        using (var zip = new BrotliStream(metadata, CompressionLevel.Fastest, leaveOpen: true))
                        using (var writer = new BinaryWriter(new BufferedStream(zip, 128 * 1024)))
                        {
                            for (var count = 0; hasRow && count < 2048; count++, hasRow = rows.Read())
                            {
                                writer.Write(true);
                                writer.Write(rows.GetInt64(1));
                                writer.Write(rows.GetString(2));
                                var hasIdentity = !rows.IsDBNull(3);
                                writer.Write(hasIdentity);
                                if (hasIdentity) writer.Write(rows.GetString(3));
                                writer.Write(rows.GetInt64(4));
                                writer.Write(rows.GetInt64(5));
                                writer.Write(rows.GetString(6));
                                writer.Write(rows.GetString(7));
                                writer.Write(rows.GetBoolean(8));
                            }
                            writer.Write(false);
                        }
                        db.Execute("INSERT INTO snapshotArchives (scanId, part, metadata) VALUES (@id, @part, @metadata)",
                            new { id, part, metadata = metadata.ToArray() }, transaction);
                    }
                }
                DeleteDetails(db, transaction, "scanId = @id", new { id }, retainVirtualDisks: true);
                db.Execute("UPDATE scans SET comparisonData = 2 WHERE id = @id", new { id }, transaction);
                cancellation.ThrowIfCancellationRequested();
                transaction.Commit();
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or OperationCanceledException)
        {
            if (!cancellation.IsCancellationRequested)
                System.Diagnostics.Trace.TraceWarning("Archiving snapshot metadata was deferred: {0}", ex.Message);
        }
        finally { raw.sqlite3_progress_handler(db.Handle!, 0, null, null); }
    }

    private static void LoadArchivedComparisonFiles(SqliteConnection db, SqliteTransaction transaction, ComparisonWork work,
        CancellationToken cancellation)
    {
        var handle = db.Handle!;
        var status = raw.sqlite3_prepare_v2(handle, """
            INSERT INTO comparedFiles (scanId, id, path, identity, bytes, logical, owner, folder, shared)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
            """,
            out var statement);
        using var insert = statement;
        SqliteException.ThrowExceptionForRC(status, handle);
        foreach (var scan in new[] { work.Previous, work.Current }.Where(scan => scan.ComparisonData == 2))
        {
            BindText(1, scan.Id);
            using var read = db.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = "SELECT metadata FROM snapshotArchives WHERE scanId = @scanId ORDER BY part";
            read.Parameters.AddWithValue("@scanId", scan.Id);
            using var blocks = read.ExecuteReader();
            while (blocks.Read())
            {
                cancellation.ThrowIfCancellationRequested();
                using var chunk = new MemoryStream(blocks.GetFieldValue<byte[]>(0), writable: false);
                using var zip = new BrotliStream(chunk, CompressionMode.Decompress);
                using var reader = new BinaryReader(new BufferedStream(zip, 64 * 1024));
                while (reader.ReadBoolean())
                {
                    BindInt(2, reader.ReadInt64());
                    BindText(3, reader.ReadString());
                    BindText(4, reader.ReadBoolean() ? reader.ReadString() : null);
                    BindInt(5, reader.ReadInt64());
                    BindInt(6, reader.ReadInt64());
                    BindText(7, reader.ReadString());
                    BindText(8, reader.ReadString());
                    BindInt(9, reader.ReadBoolean() ? 1 : 0);
                    status = raw.sqlite3_step(insert);
                    raw.sqlite3_reset(insert);
                    SqliteException.ThrowExceptionForRC(status, handle);
                }
            }
        }

        void BindInt(int index, long value) =>
            SqliteException.ThrowExceptionForRC(raw.sqlite3_bind_int64(insert, index, value), handle);

        void BindText(int index, string? value) =>
            SqliteException.ThrowExceptionForRC(value is null
                ? raw.sqlite3_bind_null(insert, index) : raw.sqlite3_bind_text(insert, index, value), handle);
    }

    internal SnapshotPairResult CompareSnapshots(string earlierId, string laterId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = Open(pooled: false);
        WatchCancellation(db, cancellation);
        try
        {
            // Keep the selected pair stable during retention, with scratch data confined to TEMP.
            using var transaction = db.BeginTransaction(deferred: true);
            var pair = new { earlierId, laterId };
            var scans = db.Query<ComparisonScope>(ComparisonScopes + """
                 WHERE status = 'completed' AND id IN (@earlierId, @laterId)
                 ORDER BY finishedAt, rowid
                """, pair, transaction).AsList();
            if (scans.Count != 2)
                return Unavailable(earlierId == laterId ? "Choose two different scans." : "One of these scans is no longer available.");
            var earlier = scans[0];
            var later = scans[1];
            if (!string.Equals(earlier.Root, later.Root, StringComparison.OrdinalIgnoreCase))
                return Unavailable("Choose scans of the same drive or folder.");
            if (earlier.Id != earlierId)
                return Unavailable("Choose an earlier scan before the later scan.");

            var saved = db.QuerySingleOrDefault<SnapshotComparison>("""
                SELECT * FROM snapshotComparisons WHERE scanId = @laterId AND previousId = @earlierId AND limitation IS NULL
                """, pair, transaction);
            if (saved is not null) return ReadComparisonResults(db, transaction, saved, "snapshotGrowth", "snapshotChanges");
            if (ComparisonLimitation(later, earlier) is { } limitation) return Unavailable(limitation);

            ComputeComparison(db, transaction, new(later, earlier), cancellation);
            cancellation.ThrowIfCancellationRequested();
            var computed = db.QuerySingle<SnapshotComparison>("SELECT * FROM pairSummary", transaction: transaction);
            // Disposing the uncommitted transaction also clears the scratch tables.
            return ReadComparisonResults(db, transaction, computed, "pairGrowth", "pairChanges");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT && cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException("Snapshot comparison cancelled.", ex, cancellation);
        }
        finally { raw.sqlite3_progress_handler(db.Handle!, 0, null, null); }

        SnapshotPairResult Unavailable(string reason) =>
            new(new SnapshotComparison(laterId, earlierId, reason, 0, 0, 0, 0, 0), [], []);
    }

    private static SnapshotPairResult ReadComparisonResults(SqliteConnection db, SqliteTransaction transaction,
        SnapshotComparison comparison, string growthTable, string changesTable)
    {
        var growth = db.Query<GrowthTotal>($"""
            SELECT dimension, label, bytes FROM {growthTable} WHERE scanId = @ScanId
            ORDER BY dimension DESC, abs(bytes) DESC, label
            """, comparison, transaction).AsList();
        var paths = db.Query<SnapshotChange>($"""
            SELECT kind, beforePath, afterPath, allocatedChange, owner FROM {changesTable} WHERE scanId = @ScanId
            ORDER BY abs(allocatedChange) DESC, COALESCE(afterPath, beforePath), kind
            """, comparison, transaction).AsList();
        return new(comparison, growth, paths);
    }

    private static void TrimHistory(SqliteConnection db, SqliteTransaction transaction, string root)
    {
        var expired = db.Query<string>("""
              SELECT id FROM scans WHERE root = @root AND status = 'completed'
              ORDER BY finishedAt DESC, rowid DESC LIMIT -1 OFFSET (
                SELECT COALESCE((SELECT value FROM settings WHERE name = 'snapshotRetention'), 30)
              )
            """, new { root }, transaction).AsList();
        expired.AddRange(db.Query<string>("""
              SELECT id FROM scans WHERE root = @root AND status IN ('cancelled', 'failed', 'interrupted')
              ORDER BY finishedAt DESC, rowid DESC LIMIT -1 OFFSET 10
            """, new { root }, transaction));
        DeleteSnapshotRecords(db, transaction, expired, expired);
    }

    internal IReadOnlyList<string> DeleteSnapshots(string root, IReadOnlyList<string> scanIds)
    {
        if (scanIds.Count == 0) return [];
        using var db = Open();
        db.Execute("PRAGMA synchronous = FULL;");
        using var transaction = db.BeginTransaction();
        var ids = db.Query<string>("""
            SELECT id FROM scans WHERE root = @root AND status = 'completed' AND id IN @scanIds
            """, new { root, scanIds }, transaction).AsList();
        if (ids.Count == 0) return [];
        var comparisons = db.Query<string>("SELECT scanId FROM snapshotComparisons WHERE previousId IN @ids",
            new { ids }, transaction).Union(ids, StringComparer.Ordinal).ToArray();
        DeleteSnapshotRecords(db, transaction, ids, comparisons);
        transaction.Commit();
        return ids;
    }

    private static void DeleteSnapshotRecords(SqliteConnection db, SqliteTransaction transaction,
        IReadOnlyList<string> ids, IReadOnlyList<string> comparisons)
    {
        if (ids.Count == 0) return;
        // Commit the history removal before cleaning up the much larger file index.
        DeleteDetails(db, transaction, "scanId IN @ids", new { ids }, includeEntries: false);
        db.Execute("""
            DELETE FROM snapshotArchives WHERE scanId IN @ids;
            DELETE FROM snapshotGrowth WHERE scanId IN @comparisons;
            DELETE FROM snapshotGrowthEvidence WHERE scanId IN @comparisons;
            DELETE FROM snapshotChanges WHERE scanId IN @comparisons;
            DELETE FROM snapshotComparisons WHERE scanId IN @comparisons;
            UPDATE scans SET status = 'deleted', comparisonData = 0 WHERE id IN @ids;
            DELETE FROM scans WHERE id IN @ids AND NOT EXISTS (
              SELECT 1 FROM entries WHERE entries.scanId = scans.id
            );
            """, new { ids, comparisons }, transaction);
    }

    public int SnapshotRetention() => ReadSetting("snapshotRetention", 30);

    internal bool HasFileIndex(string scanId)
    {
        using var db = Open();
        return db.ExecuteScalar<bool>("SELECT comparisonData = 1 FROM scans WHERE id = @scanId", new { scanId });
    }

    public void SetSnapshotRetention(int count)
    {
        if (count is not (5 or 15 or 30)) throw new ArgumentOutOfRangeException(nameof(count));
        WriteSetting("snapshotRetention", count);
    }

    public ScopeCoverage? Coverage(string scanId)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<ScopeCoverage>("""
            SELECT totalBytes, freeBytes, wholeVolume AS wholeVolumeFlag, ruleVersion
            FROM scans WHERE id = @scanId AND status <> 'deleted'
            """, new { scanId });
    }

    public SnapshotComparison? Comparison(string scanId)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<SnapshotComparison>("SELECT * FROM snapshotComparisons WHERE scanId = @scanId", new { scanId });
    }

    internal bool IsComparisonPending(string scanId)
    {
        using var db = Open();
        return db.ExecuteScalar<bool>("""
            SELECT EXISTS (SELECT 1 FROM snapshotComparisons WHERE scanId = @scanId AND limitation = @pending)
            """, new { scanId, pending = PendingComparison });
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
