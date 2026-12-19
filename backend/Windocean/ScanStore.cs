using Dapper;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Windocean;

public sealed partial class ScanStore
{
    private readonly string connectionString;
    private const string EntryColumns =
        "id, parentId, name, path, kind, logicalBytes, allocatedBytes, hidden, category, applicationId, component, confidence, attributes, modifiedTicks, identity, evidence";
    private const string StatusColumns =
        "id, root, status, startedAt, finishedAt, files, directories, allocatedBytes, issues, reparsePoints, message";
    private const string AppSummary = """
        SELECT a.id, a.name, a.publisher, a.source,
          COALESCE(SUM(f.bytes), 0) AS allocatedBytes,
          COALESCE(SUM(CASE WHEN f.component = 'Installation' THEN f.bytes ELSE 0 END), 0) AS installationBytes,
          COALESCE(SUM(f.files), 0) AS files
        FROM applications a LEFT JOIN applicationFootprints f
          ON f.scanId = a.scanId AND f.applicationId = a.id
        WHERE a.scanId = @scanId
        """;
    private const string FootprintInsert = """
        INSERT INTO applicationFootprints (scanId, applicationId, component, confidence, bytes, files)
        SELECT scanId, applicationId, component, confidence, SUM(allocatedBytes), COUNT(*)
        FROM entries WHERE kind = 'file' AND applicationId IS NOT NULL
        """;
    private const string FootprintGroups = " GROUP BY scanId, applicationId, component, confidence;";
    private const string ApplicationList = AppSummary + """

        AND (@query = '' OR instr(lower(a.name || ' ' || a.publisher), lower(@query)) > 0)
        GROUP BY a.id HAVING @measuredOnly = 0 OR COALESCE(SUM(f.files), 0) > 0
        ORDER BY allocatedBytes DESC, a.name, a.id LIMIT @limit OFFSET @offset
        """;
    private const string LatestScan = $"SELECT {StatusColumns} FROM scans WHERE root = @root AND status = 'completed' ORDER BY finishedAt DESC, rowid DESC LIMIT 1";
    private const string ScanCategories = "SELECT category, bytes FROM categories WHERE scanId = @scanId ORDER BY bytes DESC";
    private const string ScanIssues = "SELECT path, reason FROM scanIssues WHERE scanId = @scanId LIMIT 200";

    public ScanStore(string filename)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = filename, DefaultTimeout = 15 }.ToString();
        using var db = Open();
        db.Execute("""
            PRAGMA auto_vacuum = INCREMENTAL;
            PRAGMA journal_mode = WAL;
            CREATE TABLE IF NOT EXISTS scans (
              id TEXT PRIMARY KEY, root TEXT NOT NULL COLLATE NOCASE, status TEXT NOT NULL,
              startedAt TEXT NOT NULL, finishedAt TEXT, files INTEGER NOT NULL DEFAULT 0,
              directories INTEGER NOT NULL DEFAULT 0, allocatedBytes INTEGER NOT NULL DEFAULT 0,
              issues INTEGER NOT NULL DEFAULT 0, reparsePoints INTEGER NOT NULL DEFAULT 0, message TEXT,
              totalBytes INTEGER NOT NULL, freeBytes INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS scan_history ON scans(root, status, finishedAt DESC);
            CREATE TABLE IF NOT EXISTS entries (
              scanId TEXT NOT NULL, id INTEGER NOT NULL, parentId INTEGER NOT NULL, name TEXT NOT NULL,
              path TEXT NOT NULL, kind TEXT NOT NULL, logicalBytes INTEGER NOT NULL, allocatedBytes INTEGER NOT NULL,
              hidden INTEGER NOT NULL, category TEXT NOT NULL, applicationId TEXT, component TEXT, confidence TEXT,
              PRIMARY KEY(scanId, id)
            );
            CREATE TABLE IF NOT EXISTS deletedFiles (
              scanId TEXT NOT NULL, entryId INTEGER NOT NULL, PRIMARY KEY(scanId, entryId)
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS entry_parent ON entries(scanId, parentId, kind, allocatedBytes DESC);
            CREATE INDEX IF NOT EXISTS entry_hidden ON entries(scanId, allocatedBytes DESC, id) WHERE hidden = 1;
            CREATE TABLE IF NOT EXISTS applications (
              scanId TEXT NOT NULL, id TEXT NOT NULL, name TEXT NOT NULL, publisher TEXT NOT NULL, source TEXT NOT NULL,
              PRIMARY KEY(scanId, id)
            );
            CREATE TABLE IF NOT EXISTS scanIssues (scanId TEXT NOT NULL, path TEXT NOT NULL, reason TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS issue_scan ON scanIssues(scanId);
            CREATE TABLE IF NOT EXISTS categories (
              scanId TEXT NOT NULL, category TEXT NOT NULL, bytes INTEGER NOT NULL, PRIMARY KEY(scanId, category)
            );
            CREATE TABLE IF NOT EXISTS settings (name TEXT PRIMARY KEY, value INTEGER NOT NULL);
            """);
        InitializeSchema(db);
        ReclaimSpace(db, migrate: true);
    }

    private static void InitializeSchema(SqliteConnection db)
    {
        using var transaction = db.BeginTransaction();
        db.Execute("""
            UPDATE scans SET status = 'interrupted', finishedAt = strftime('%Y-%m-%dT%H:%M:%fZ','now'),
              message = 'The scan stopped before it finished.' WHERE status IN ('queued','running');
            """, transaction: transaction);
        var version = db.ExecuteScalar<int>("PRAGMA user_version;", transaction: transaction);
        if (version < 1)
        {
            db.Execute("""
                CREATE TABLE applicationFootprints (
                  scanId TEXT NOT NULL, applicationId TEXT NOT NULL, component TEXT NOT NULL, confidence TEXT NOT NULL,
                  bytes INTEGER NOT NULL, files INTEGER NOT NULL,
                  PRIMARY KEY(scanId, applicationId, component, confidence)
                ) WITHOUT ROWID;
                CREATE INDEX entry_developer_size ON entries(scanId, allocatedBytes DESC, id)
                  WHERE kind = 'file' AND category = 'Developer storage';
                CREATE INDEX entry_cache_size ON entries(scanId, allocatedBytes DESC, id)
                  WHERE kind = 'file' AND category = 'Caches & temporary';
                """, transaction: transaction);
            db.Execute(FootprintInsert + " AND scanId IN (SELECT id FROM scans WHERE status = 'completed')" + FootprintGroups,
                transaction: transaction);
        }
        if (version < 2)
        {
            db.Execute("""
                DROP INDEX IF EXISTS entry_size;
                DROP INDEX IF EXISTS entry_app;
                CREATE INDEX entry_size ON entries(scanId, allocatedBytes DESC, id) WHERE kind = 'file';
                CREATE INDEX entry_app ON entries(scanId, applicationId, allocatedBytes DESC, id)
                  WHERE kind = 'file' AND applicationId IS NOT NULL;
                PRAGMA user_version = 2;
                """, transaction: transaction);
        }
        if (version < 3) AddSnapshotSchema(db, transaction);
        if (version < 4)
        {
            DeleteDetails(db, transaction, "scanId NOT IN (SELECT id FROM scans)");
            DeleteDetails(db, transaction, """
                scanId IN (SELECT id FROM scans AS old WHERE status = 'completed' AND EXISTS (
                  SELECT 1 FROM scans AS newer WHERE newer.root = old.root AND newer.status = 'completed'
                    AND (newer.finishedAt > old.finishedAt OR (newer.finishedAt = old.finishedAt AND newer.rowid > old.rowid))
                ))
                """);
            db.Execute("""
                CREATE INDEX IF NOT EXISTS entry_treemap ON entries(scanId, parentId, allocatedBytes DESC, id) WHERE allocatedBytes > 0;
                PRAGMA user_version = 4;
                """, transaction: transaction);
        }
        if (version < 5) AddInvestigationSchema(db, transaction);
        db.Execute("""
            UPDATE recoveryHistory SET state = 'Interrupted', finishedAt = strftime('%Y-%m-%dT%H:%M:%fZ','now'),
              detail = 'WindOcean closed before it could verify the result. Create a new preview to check the current state.'
            WHERE state = 'Running';
            """, transaction: transaction);
        DeleteDetails(db, transaction, IncompleteScans);
        transaction.Commit();
    }

    private const string IncompleteScans = "scanId IN (SELECT id FROM scans WHERE status IN ('interrupted','cancelled','failed'))";
    private static readonly string[] DetailTables = ["entries", "applications", "applicationFootprints", "categories", "scanIssues", "deletedFiles"];

    private static void DeleteDetails(SqliteConnection db, SqliteTransaction transaction, string condition, object? parameters = null)
    {
        foreach (var table in DetailTables)
            db.Execute($"DELETE FROM {table} WHERE {condition}", parameters, transaction);
    }

    private static void ReclaimSpace(SqliteConnection db, bool migrate, CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested) return;
        try
        {
            if (migrate && db.ExecuteScalar<int>("PRAGMA auto_vacuum;") != 2)
            {
                db.Execute("PRAGMA auto_vacuum = INCREMENTAL;");
                if (db.ExecuteScalar<int>("PRAGMA auto_vacuum;") == 0) db.Execute("VACUUM;");
            }
            // Drain the pragma's result rows so SQLite processes the entire freelist.
            using (var command = db.CreateCommand())
            {
                command.CommandText = "PRAGMA incremental_vacuum;";
                command.CommandTimeout = 1;
                using var reader = command.ExecuteReader();
                while (!cancellation.IsCancellationRequested && reader.Read()) { }
            }
            if (!cancellation.IsCancellationRequested)
                db.Execute("PRAGMA wal_checkpoint(TRUNCATE);", commandTimeout: 1);
        }
        catch (SqliteException ex)
        {
            System.Diagnostics.Trace.TraceWarning("Index space reclamation was deferred: {0}", ex.Message);
        }
    }

    internal bool CheckForUpdatesOnStartup() => ReadSetting("checkForUpdatesOnStartup", 1) != 0;

    internal void SetCheckForUpdatesOnStartup(bool enabled) => WriteSetting("checkForUpdatesOnStartup", enabled ? 1 : 0);

    private int ReadSetting(string name, int fallback)
    {
        using var db = Open();
        return db.ExecuteScalar<int>("SELECT COALESCE((SELECT value FROM settings WHERE name = @name), @fallback)", new { name, fallback });
    }

    private void WriteSetting(string name, int value)
    {
        using var db = Open();
        db.Execute("""
            INSERT INTO settings (name, value) VALUES (@name, @value)
            ON CONFLICT(name) DO UPDATE SET value = excluded.value
            """, new { name, value });
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public void Create(ScanStatus scan, DriveSummary drive) =>
        CreateScoped(scan, new ScanScope(drive, scan.Root, null));

    public void CreateScoped(ScanStatus scan, ScanScope scope)
    {
        using var db = Open();
        db.Execute("""
            INSERT INTO scans (id, root, status, startedAt, totalBytes, freeBytes, wholeVolume, volumeKey, filesystem)
            VALUES (@Id, @Root, @Status, @StartedAt, @TotalBytes, @FreeBytes, @IsVolume, @VolumeKey, @Format)
            """, new
        {
            scan.Id,
            scan.Root,
            scan.Status,
            scan.StartedAt,
            scope.Drive.TotalBytes,
            scope.Drive.FreeBytes,
            scope.IsVolume,
            scope.VolumeKey,
            scope.Drive.Format
        });
    }

    public void SetScanEvidence(string scanId, string ruleVersion, string skipSignature)
    {
        using var db = Open();
        db.Execute("UPDATE scans SET ruleVersion = @ruleVersion, skipSignature = @skipSignature WHERE id = @scanId",
            new { scanId, ruleVersion, skipSignature });
    }

    public void SaveApplications(string scanId, IEnumerable<ApplicationInfo> applications)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        db.Execute("INSERT INTO applications (scanId, id, name, publisher, source) VALUES (@scanId, @Id, @Name, @Publisher, @Source)",
            applications.Select(a => new { scanId, a.Id, a.Name, a.Publisher, a.Source }), transaction);
        transaction.Commit();
    }

    public void SaveBatch(string scanId, IReadOnlyList<StorageEntry> entries, IReadOnlyList<ScanIssue> issues,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var writer = OpenBatchWriter(scanId);
        writer.Save(entries, issues, cancellation);
    }

    internal BatchWriter OpenBatchWriter(string scanId) => new(connectionString, scanId);

    internal sealed class BatchWriter : IDisposable
    {
        private readonly SqliteConnection db;
        private readonly sqlite3 handle;
        private readonly sqlite3_stmt insert;
        private readonly string scanId;

        internal BatchWriter(string connectionString, string scanId)
        {
            this.scanId = scanId;
            var settings = new SqliteConnectionStringBuilder(connectionString) { Pooling = false };
            db = new SqliteConnection(settings.ToString());
            try
            {
                db.Open();
                // The completed scan is published by Finish with synchronous=FULL.
                db.Execute("PRAGMA synchronous = NORMAL; PRAGMA cache_size = -16384;");
                handle = db.Handle!;
                var result = raw.sqlite3_prepare_v2(handle, """
                    INSERT INTO entries (scanId, id, parentId, name, path, kind, logicalBytes, allocatedBytes,
                      hidden, category, applicationId, component, confidence, attributes, modifiedTicks, identity, evidence)
                    VALUES ($scanId, $id, $parent, $name, $path, $kind, $logical, $allocated,
                      $hidden, $category, $application, $component, $confidence, $attributes, $modified, $identity, $evidence)
                    """, out var statement);
                try
                {
                    Check(result);
                    insert = statement;
                    BindText(1, scanId);
                }
                catch
                {
                    statement?.Dispose();
                    throw;
                }
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }

        internal void Save(IReadOnlyList<StorageEntry> entries, IReadOnlyList<ScanIssue> issues, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using var transaction = db.BeginTransaction();
            foreach (var entry in entries)
            {
                cancellation.ThrowIfCancellationRequested();
                BindInt(2, entry.Id);
                BindInt(3, entry.ParentId);
                BindText(4, entry.Name);
                BindText(5, entry.Path);
                BindText(6, entry.Kind);
                BindInt(7, entry.LogicalBytes);
                BindInt(8, entry.AllocatedBytes);
                BindInt(9, entry.Hidden ? 1 : 0);
                BindText(10, entry.Category);
                BindText(11, entry.ApplicationId);
                BindText(12, entry.Component);
                BindText(13, entry.Confidence);
                BindInt(14, entry.Attributes);
                BindInt(15, entry.ModifiedTicks);
                BindText(16, entry.Identity);
                BindText(17, entry.Evidence);
                try
                {
                    Check(raw.sqlite3_step(insert));
                }
                finally
                {
                    raw.sqlite3_reset(insert);
                }
            }
            if (issues.Count > 0)
                db.Execute("INSERT INTO scanIssues (scanId, path, reason) VALUES (@scanId, @Path, @Reason)",
                    issues.Select(i => new { scanId, i.Path, i.Reason }), transaction);
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
        }

        private void BindInt(int index, long value) => Check(raw.sqlite3_bind_int64(insert, index, value));

        private void BindText(int index, string? value) =>
            Check(value is null ? raw.sqlite3_bind_null(insert, index) : raw.sqlite3_bind_text(insert, index, value));

        private void Check(int result)
        {
            if (result is not (raw.SQLITE_OK or raw.SQLITE_DONE))
                SqliteException.ThrowExceptionForRC(result, handle);
        }

        public void Dispose()
        {
            insert.Dispose();
            db.Dispose();
        }
    }

    public void Finish(ScanStatus scan, DriveSummary drive, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = Open();
        db.Execute("PRAGMA synchronous = FULL;");
        raw.sqlite3_progress_handler(db.Handle!, 2000, _ => cancellation.IsCancellationRequested ? 1 : 0, null);
        try
        {
            using var transaction = db.BeginTransaction();
            UpdateStatus(db, scan, drive, transaction);
            if (scan.Status == "completed")
            {
                SaveComparison(db, transaction, scan);
                db.Execute(FootprintInsert + " AND scanId = @Id" + FootprintGroups, scan, transaction);
                db.Execute("""
                    INSERT INTO categories (scanId, category, bytes) SELECT scanId, category, SUM(allocatedBytes) FROM entries
                    WHERE scanId = @Id AND kind = 'file' GROUP BY category;
                    """, scan, transaction);
                DeleteDetails(db, transaction,
                    "scanId IN (SELECT id FROM scans WHERE root = @Root AND status = 'completed' AND id <> @Id)", scan);
            }
            DeleteDetails(db, transaction, IncompleteScans);
            TrimHistory(db, transaction, scan.Root);
            cancellation.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == raw.SQLITE_INTERRUPT && cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException("Index finalization was cancelled.", ex, cancellation);
        }
        finally
        {
            raw.sqlite3_progress_handler(db.Handle!, 0, null, null);
        }
        ReclaimSpace(db, migrate: false, cancellation);
    }

    internal void MarkCancelled(ScanStatus scan, DriveSummary drive)
    {
        using var db = Open();
        UpdateStatus(db, scan, drive);
    }

    private static void UpdateStatus(SqliteConnection db, ScanStatus scan, DriveSummary drive, SqliteTransaction? transaction = null)
    {
        db.Execute("""
            UPDATE scans SET status = @Status, finishedAt = @FinishedAt, files = @Files, directories = @Directories,
              allocatedBytes = @AllocatedBytes, issues = @Issues, reparsePoints = @ReparsePoints, message = @Message,
              totalBytes = @TotalBytes, freeBytes = @FreeBytes WHERE id = @Id
            """, new
        {
            scan.Id,
            scan.Status,
            scan.FinishedAt,
            scan.Files,
            scan.Directories,
            scan.AllocatedBytes,
            scan.Issues,
            scan.ReparsePoints,
            scan.Message,
            drive.TotalBytes,
            drive.FreeBytes
        }, transaction);
    }

    public ScanStatus? Status(string id)
    {
        using var db = Open();
        return db.QuerySingleOrDefault<ScanStatus>($"SELECT {StatusColumns} FROM scans WHERE id = @id", new { id });
    }

    public ScanStatus? Latest(string root)
    {
        using var db = Open();
        return db.QueryFirstOrDefault<ScanStatus>(LatestScan, new { root });
    }

    public IReadOnlyList<CategoryTotal> Categories(string scanId)
    {
        using var db = Open();
        return db.Query<CategoryTotal>(ScanCategories, new { scanId }).AsList();
    }

    public IReadOnlyList<ApplicationTotal> Applications(string scanId, int limit, int offset = 0, string query = "",
        bool measuredOnly = false)
    {
        using var db = Open();
        return db.Query<ApplicationTotal>(ApplicationList, new { scanId, limit, offset, query, measuredOnly }).AsList();
    }

    public Overview GetOverview(string root, ScanStatus? active)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var scan = db.QueryFirstOrDefault<ScanStatus>(LatestScan, new { root }, transaction);
        if (scan is null) return new(null, active, [], [], []);
        var scanId = scan.Id;
        var categories = db.Query<CategoryTotal>(ScanCategories, new { scanId }, transaction).AsList();
        var applications = db.Query<ApplicationTotal>(ApplicationList,
            new { scanId, limit = 5, offset = 0, query = "", measuredOnly = true }, transaction).AsList();
        var issues = db.Query<ScanIssue>(ScanIssues, new { scanId }, transaction).AsList();
        return new(scan, active, categories, applications, issues);
    }

    public AppDetails? Application(string scanId, string id)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var application = db.QuerySingleOrDefault<ApplicationTotal>(
            AppSummary + " AND a.id = @id GROUP BY a.id", new { scanId, id }, transaction);
        if (application is null) return null;
        var components = db.Query<ComponentTotal>("""
            SELECT component, confidence, bytes FROM applicationFootprints
            WHERE scanId = @scanId AND applicationId = @id ORDER BY bytes DESC
            """, new { scanId, id }, transaction).AsList();
        var entries = db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND applicationId = @id AND kind = 'file'
            ORDER BY allocatedBytes DESC, id LIMIT 30
            """, new { scanId, id }, transaction).AsList();
        var logical = db.ExecuteScalar<long>("""
            SELECT COALESCE(SUM(logicalBytes), 0) FROM entries
            WHERE scanId = @scanId AND applicationId = @id AND kind = 'file'
            """, new { scanId, id }, transaction);
        return new(application, components, entries, logical);
    }

    public DirectoryContents? Directory(string scanId, long id, int limit, int offset, long? selectedId = null)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var directory = db.QuerySingleOrDefault<StorageEntry>(
            $"SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND id = @id AND kind = 'directory'",
            new { scanId, id }, transaction);
        if (directory is null) return null;
        if (selectedId is not null && limit > 0)
        {
            var preceding = db.ExecuteScalar<int>("""
                SELECT COUNT(*) FROM entries e JOIN entries selected
                  ON selected.scanId = e.scanId AND selected.parentId = e.parentId AND selected.id = @selectedId
                WHERE e.scanId = @scanId AND e.parentId = @id
                  AND (e.kind < selected.kind OR (e.kind = selected.kind AND (
                    e.allocatedBytes > selected.allocatedBytes OR
                    (e.allocatedBytes = selected.allocatedBytes AND e.id < selected.id))))
                """, new { scanId, id, selectedId }, transaction);
            offset = preceding / limit * limit;
        }
        var entries = db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND parentId = @id
            ORDER BY kind, allocatedBytes DESC, id LIMIT @limit OFFSET @offset
            """, new { scanId, id, limit, offset }, transaction).AsList();
        var total = db.ExecuteScalar<long>("SELECT COUNT(*) FROM entries WHERE scanId = @scanId AND parentId = @id",
            new { scanId, id }, transaction);
        return new(directory, entries, total) { Offset = offset };
    }

    public TreemapContents? Treemap(string scanId, long id, int limit)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var directory = db.QuerySingleOrDefault<StorageEntry>(
            $"SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND id = @id AND kind = 'directory'",
            new { scanId, id }, transaction);
        if (directory is null) return null;
        var entries = db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND parentId = @id AND allocatedBytes > 0
            ORDER BY allocatedBytes DESC, id LIMIT @limit
            """, new { scanId, id, limit }, transaction).AsList();
        return new(directory, entries);
    }

    public IReadOnlyList<StorageEntry> Files(string scanId, string mode, int limit, int offset)
        => Search(scanId, new FileQuery(Mode: mode), limit, offset);

    internal HashSet<long> DeletedFileIds(string scanId)
    {
        using var db = Open();
        return db.Query<long>("SELECT entryId FROM deletedFiles WHERE scanId = @scanId", new { scanId }).ToHashSet();
    }

    internal void RecordDeletedFile(string scanId, long entryId)
    {
        using var db = Open();
        db.Execute("INSERT OR IGNORE INTO deletedFiles (scanId, entryId) VALUES (@scanId, @entryId)", new { scanId, entryId });
    }

    public IReadOnlyList<StorageEntry> Search(string scanId, FileQuery query, int limit, int offset)
    {
        using var db = Open();
        var filter = query.Mode switch
        {
            "hidden" => "hidden = 1",
            "system" => "(attributes & 4) != 0",
            "developer" => "category = 'Developer storage'",
            "cache" => "category = 'Caches & temporary'",
            _ => "1 = 1"
        };
        return db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND kind = 'file' AND {filter}
              AND (@text = '' OR instr(lower(path), lower(@text)) > 0)
              AND (@extension = '' OR lower(substr(name, -length(@extension))) = lower(@extension))
              AND allocatedBytes >= @minimumBytes
              AND (@modifiedBeforeTicks IS NULL OR (modifiedTicks > 0 AND modifiedTicks < @modifiedBeforeTicks))
              AND (@owner = '' OR applicationId IN (
                SELECT id FROM applications WHERE scanId = @scanId AND instr(lower(name), lower(@owner)) > 0
              ))
              AND (@location = '' OR path = @location COLLATE NOCASE OR
                lower(substr(path, 1, length(@prefix))) = lower(@prefix))
            ORDER BY allocatedBytes DESC, id LIMIT @limit OFFSET @offset
            """, new
        {
            scanId,
            limit,
            offset,
            text = query.Text.Trim(),
            extension = query.Extension.Trim().TrimStart('.') is { Length: > 0 } suffix ? "." + suffix : "",
            minimumBytes = query.MinimumBytes,
            modifiedBeforeTicks = query.ModifiedBeforeTicks,
            owner = query.Owner.Trim(),
            location = query.Location.Trim(),
            prefix = Path.EndsInDirectorySeparator(query.Location.Trim()) ?
                query.Location.Trim() : query.Location.Trim() + Path.DirectorySeparatorChar
        }).AsList();
    }

    public IReadOnlyList<HistoryPoint> History(string root)
    {
        using var db = Open();
        return db.Query<HistoryPoint>("""
            SELECT id, finishedAt, totalBytes, freeBytes, allocatedBytes AS indexedBytes FROM (
              SELECT * FROM scans WHERE root = @root AND status = 'completed' ORDER BY finishedAt DESC LIMIT 100
            ) ORDER BY finishedAt
            """, new { root }).AsList();
    }

}
