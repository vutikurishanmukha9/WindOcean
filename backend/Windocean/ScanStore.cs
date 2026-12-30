using Dapper;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Windocean;

public sealed partial class ScanStore
{
    private readonly string connectionString;
    private readonly bool protectIndex;
    private const string EntryColumns =
        "id, parentId, name, path, kind, logicalBytes, allocatedBytes, hidden, category, applicationId, component, confidence, attributes, modifiedTicks, identity, evidence, cloudState, unmeasuredFiles";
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

        AND (@query = '' OR contains_folded(a.name || ' ' || a.publisher, @query) OR EXISTS (
            SELECT 1 FROM applicationFootprints part
            WHERE part.scanId = a.scanId AND part.applicationId = a.id AND contains_folded(part.component, @query)))
        GROUP BY a.id HAVING @measuredOnly = 0 OR COALESCE(SUM(f.files), 0) > 0
        ORDER BY allocatedBytes DESC, a.name, a.id LIMIT @limit OFFSET @offset
        """;
    private const string LatestScan = $"SELECT {StatusColumns} FROM scans WHERE root = @root AND status = 'completed' ORDER BY finishedAt DESC, rowid DESC LIMIT 1";
    private const string ScanCategories = "SELECT category, bytes FROM categories WHERE scanId = @scanId ORDER BY bytes DESC";
    private const string ScanIssues = "SELECT path, reason FROM scanIssues WHERE scanId = @scanId LIMIT 200";
    private const string VisibleEntries = "NOT EXISTS (SELECT 1 FROM scans WHERE id = @scanId AND status = 'deleted')";

    public ScanStore(string filename) : this(filename, protectIndex: false) { }

    internal ScanStore(string filename, bool protectIndex)
    {
        this.protectIndex = protectIndex;
        var settings = new SqliteConnectionStringBuilder { DataSource = filename, DefaultTimeout = 15 };
        if (protectIndex) StoreIndexProtection.Configure(settings);
        connectionString = settings.ToString();
        using var db = Open();
        if (protectIndex) StoreIndexProtection.RequireCipher(db);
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
            CREATE TABLE IF NOT EXISTS cloudTotals (
              scanId TEXT NOT NULL, state INTEGER NOT NULL, files INTEGER NOT NULL, logicalBytes INTEGER NOT NULL,
              measuredLocalBytes INTEGER NOT NULL, unmeasuredFiles INTEGER NOT NULL,
              PRIMARY KEY (scanId, state)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS virtualDisks (
              scanId TEXT NOT NULL, path TEXT NOT NULL COLLATE NOCASE, owner TEXT NOT NULL, name TEXT NOT NULL,
              source TEXT NOT NULL, fileBytes INTEGER, hostBytes INTEGER, identity TEXT, coverage TEXT NOT NULL,
              PRIMARY KEY(scanId, path)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS settings (name TEXT PRIMARY KEY, value INTEGER NOT NULL);
            """);
        if (InitializeSchema(db) || db.ExecuteScalar<int>("PRAGMA auto_vacuum;") != 2)
            RecoverIndexSpace(db);
    }

    private static bool InitializeSchema(SqliteConnection db)
    {
        using var transaction = db.BeginTransaction();
        var interrupted = db.Execute("""
            UPDATE scans SET status = 'interrupted', finishedAt = strftime('%Y-%m-%dT%H:%M:%f0000Z','now'),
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
        if (version < 6)
        {
            db.Execute("""
                UPDATE scans SET startedAt = substr(startedAt, 1, length(startedAt) - 6) || 'Z'
                  WHERE startedAt LIKE '%+00:00';
                UPDATE scans SET finishedAt = substr(finishedAt, 1, length(finishedAt) - 6) || 'Z'
                  WHERE finishedAt LIKE '%+00:00';
                UPDATE recoveryHistory SET startedAt = substr(startedAt, 1, length(startedAt) - 6) || 'Z'
                  WHERE startedAt LIKE '%+00:00';
                UPDATE recoveryHistory SET finishedAt = substr(finishedAt, 1, length(finishedAt) - 6) || 'Z'
                  WHERE finishedAt LIKE '%+00:00';
                PRAGMA user_version = 6;
                """, transaction: transaction);
        }
        if (version < 7)
        {
            if (!db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM pragma_table_info('scans') WHERE name = 'comparisonData')",
                transaction: transaction))
                db.Execute("ALTER TABLE scans ADD COLUMN comparisonData INTEGER NOT NULL DEFAULT 0;", transaction: transaction);
            db.Execute("""
                CREATE TABLE IF NOT EXISTS snapshotArchives (
                  scanId TEXT NOT NULL, part INTEGER NOT NULL, metadata BLOB NOT NULL,
                  PRIMARY KEY (scanId, part)
                ) WITHOUT ROWID;
                UPDATE scans SET comparisonData = 1 WHERE status = 'completed' AND comparisonData = 0
                  AND EXISTS (SELECT 1 FROM entries WHERE entries.scanId = scans.id);
                PRAGMA user_version = 7;
                """, transaction: transaction);
        }
        if (version < 8)
        {
            AddMissingColumns(db, transaction, "entries",
                ["cloudState INTEGER NOT NULL DEFAULT 0", "unmeasuredFiles INTEGER NOT NULL DEFAULT 0"]);
            db.Execute("""
                CREATE INDEX IF NOT EXISTS entry_cloud_size ON entries(scanId, allocatedBytes DESC, id)
                  WHERE kind = 'file' AND cloudState <> 0;
                PRAGMA user_version = 8;
                """, transaction: transaction);
        }
        if (version < 9)
        {
            AddMissingColumns(db, transaction, "scans", ["virtualDisksCaptured INTEGER NOT NULL DEFAULT 0"]);
            db.Execute("PRAGMA user_version = 9;", transaction: transaction);
        }
        db.Execute("""
            UPDATE recoveryHistory SET state = 'Interrupted', finishedAt = strftime('%Y-%m-%dT%H:%M:%f0000Z','now'),
              detail = 'WindOcean closed before it could verify the result. Create a new preview to check the current state.'
            WHERE state = 'Running';
            """, transaction: transaction);
        DeleteDetails(db, transaction, IncompleteScans);
        db.Execute("UPDATE snapshotComparisons SET limitation = @interrupted WHERE limitation = @pending",
            new { interrupted = InterruptedComparison, pending = PendingComparison }, transaction);
        transaction.Commit();
        return interrupted > 0 || version < 7;
    }

    private const string IncompleteScans = "scanId IN (SELECT id FROM scans WHERE status IN ('interrupted','cancelled','failed'))";
    private static readonly string[] SummaryTables = ["applications", "applicationFootprints", "categories", "scanIssues", "deletedFiles",
        "cloudTotals"];

    private static void AddMissingColumns(SqliteConnection db, SqliteTransaction transaction, string table, string[] columns)
    {
        var existing = db.Query<string>($"SELECT name FROM pragma_table_info('{table}')",
            transaction: transaction).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns)
            if (!existing.Contains(column[..column.IndexOf(' ')]))
                db.Execute($"ALTER TABLE {table} ADD COLUMN {column}", transaction: transaction);
    }

    private static void DeleteDetails(SqliteConnection db, SqliteTransaction transaction, string condition, object? parameters = null,
        bool includeEntries = true, bool retainVirtualDisks = false)
    {
        if (includeEntries) db.Execute($"DELETE FROM entries WHERE {condition}", parameters, transaction);
        foreach (var table in SummaryTables)
            db.Execute($"DELETE FROM {table} WHERE {condition}", parameters, transaction);
        if (!retainVirtualDisks) db.Execute($"DELETE FROM virtualDisks WHERE {condition}", parameters, transaction);
    }

    private static void RecoverIndexSpace(SqliteConnection db)
    {
        try
        {
            if (db.ExecuteScalar<int>("PRAGMA auto_vacuum;") != 2)
            {
                db.Execute("PRAGMA auto_vacuum = INCREMENTAL;");
                if (db.ExecuteScalar<int>("PRAGMA auto_vacuum;") == 0) db.Execute("VACUUM;");
            }
            ReclaimPages(db, "PRAGMA incremental_vacuum;");
            db.Execute("PRAGMA wal_checkpoint(TRUNCATE);", commandTimeout: 1);
        }
        catch (SqliteException ex)
        {
            System.Diagnostics.Trace.TraceWarning("Index space reclamation was deferred: {0}", ex.Message);
        }
    }

    private static bool ReclaimPages(SqliteConnection db, string commandText)
    {
        using var command = db.CreateCommand();
        command.CommandText = commandText;
        command.CommandTimeout = 1;
        using var reader = command.ExecuteReader();
        var reclaimed = reader.Read();
        while (reader.Read()) { }
        return reclaimed;
    }

    internal async Task MaintainSnapshotHistoryAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = Open();
        db.DefaultTimeout = 1;
        await RemoveDeletedEntries(db, cancellation).ConfigureAwait(false);
        var archives = db.Query<string>("""
            SELECT older.id FROM scans older WHERE older.status = 'completed' AND older.comparisonData = 1
              AND EXISTS (SELECT 1 FROM scans newer WHERE newer.root = older.root AND newer.status = 'completed'
                AND (newer.finishedAt > older.finishedAt OR
                     (newer.finishedAt = older.finishedAt AND newer.rowid > older.rowid)))
            ORDER BY older.finishedAt, older.rowid
            """, commandTimeout: 1).AsList();
        ArchiveScanDetails(db, archives, cancellation);
        cancellation.ThrowIfCancellationRequested();

        // Keep a small reserve for the next scan and yield the SQLite writer between batches.
        while (db.ExecuteScalar<int>("PRAGMA freelist_count;", commandTimeout: 1) > 256 &&
               ReclaimPages(db, "PRAGMA incremental_vacuum(256);"))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellation).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        db.Execute("PRAGMA wal_checkpoint(TRUNCATE);", commandTimeout: 1);
    }

    private static async Task RemoveDeletedEntries(SqliteConnection db, CancellationToken cancellation)
    {
        const int batchSize = 8192;
        var ids = db.Query<string>("SELECT id FROM scans WHERE status = 'deleted'").AsList();
        foreach (var id in ids)
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int removed;
                using (var transaction = db.BeginTransaction())
                {
                    removed = db.Execute("""
                        DELETE FROM entries WHERE rowid IN (
                          SELECT rowid FROM entries WHERE scanId = @id ORDER BY id LIMIT @batchSize
                        );
                        """, new { id, batchSize }, transaction);
                    if (removed < batchSize)
                        db.Execute("DELETE FROM scans WHERE id = @id AND status = 'deleted'", new { id }, transaction);
                    transaction.Commit();
                }
                if (removed < batchSize) break;
                // Give a new scan or comparison a chance to start between batches.
                await Task.Delay(15, cancellation).ConfigureAwait(false);
            }
        }
    }

    internal StorageUnits DisplayUnits() =>
        ReadSetting("storageUnits", 0) == (int)StorageUnits.Decimal ? StorageUnits.Decimal : StorageUnits.Binary;

    internal void SetDisplayUnits(StorageUnits units) => WriteSetting("storageUnits", (int)units);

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

    private SqliteConnection Open(bool pooled = true)
    {
        var settings = pooled ? connectionString : new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ToString();
        var db = new SqliteConnection(settings);
        try
        {
            OpenIndexConnection(db, protectIndex);
            db.CreateCollation("WINDOWS_NOCASE", StringComparer.OrdinalIgnoreCase.Compare);
            db.CreateFunction<string, string, bool>("contains_folded",
                (value, part) => value.Contains(part, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
            db.CreateFunction<string?, string, bool>("starts_folded",
                (value, part) => value?.StartsWith(part, StringComparison.OrdinalIgnoreCase) == true, isDeterministic: true);
            db.CreateFunction<string, string, bool>("ends_folded",
                (value, part) => value.EndsWith(part, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void OpenIndexConnection(SqliteConnection db, bool protectIndex)
    {
        db.Open();
        if (protectIndex) db.Execute("PRAGMA temp_store = MEMORY;");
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

    internal void SaveScanEvidence(string scanId, string ruleVersion, string skipSignature,
        IEnumerable<VirtualDiskFinding> virtualDisks)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        db.Execute("""
            INSERT INTO virtualDisks (scanId, path, owner, name, source, fileBytes, hostBytes, identity, coverage)
            VALUES (@scanId, @Path, @Owner, @Name, @Source, @FileBytes, @HostBytes, @Identity, @Coverage)
            """, virtualDisks.Select(disk => new
        {
            scanId,
            disk.Path,
            disk.Owner,
            disk.Name,
            disk.Source,
            disk.FileBytes,
            disk.HostBytes,
            disk.Identity,
            disk.Coverage
        }), transaction);
        db.Execute("""
            UPDATE scans SET ruleVersion = @ruleVersion, skipSignature = @skipSignature, virtualDisksCaptured = 1
            WHERE id = @scanId
            """, new { scanId, ruleVersion, skipSignature }, transaction);
        transaction.Commit();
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

    internal BatchWriter OpenBatchWriter(string scanId) => new(connectionString, scanId, protectIndex);

    internal sealed class ScanRollup
    {
        private readonly Dictionary<string, long> categories = new(StringComparer.Ordinal);
        private readonly Dictionary<(string ApplicationId, string? Component, string? Confidence), (long Bytes, long Files)> footprints = new();
        private readonly Dictionary<long, CloudStorageTotal> clouds = [];

        internal void Add(StorageEntry entry)
        {
            if (entry.Kind != "file") return;
            categories[entry.Category] = categories.GetValueOrDefault(entry.Category) + entry.AllocatedBytes;
            if (entry.CloudState != 0)
            {
                var cloud = clouds.GetValueOrDefault(entry.CloudState) ?? new(entry.CloudState, 0, 0, 0, 0);
                clouds[entry.CloudState] = cloud with
                {
                    Files = cloud.Files + 1,
                    LogicalBytes = cloud.LogicalBytes + entry.LogicalBytes,
                    MeasuredLocalBytes = cloud.MeasuredLocalBytes + (entry.LocalAllocatedBytes ?? 0),
                    UnmeasuredFiles = cloud.UnmeasuredFiles + entry.UnmeasuredFiles
                };
            }
            if (entry.ApplicationId is not { } applicationId) return;
            var key = (applicationId, entry.Component, entry.Confidence);
            var total = footprints.GetValueOrDefault(key);
            footprints[key] = (total.Bytes + entry.AllocatedBytes, total.Files + 1);
        }

        internal void Save(SqliteConnection db, SqliteTransaction transaction, string scanId)
        {
            db.Execute("INSERT INTO categories (scanId, category, bytes) VALUES (@scanId, @category, @bytes)",
                categories.Select(row => new { scanId, category = row.Key, bytes = row.Value }), transaction);
            db.Execute("""
                INSERT INTO applicationFootprints (scanId, applicationId, component, confidence, bytes, files)
                VALUES (@scanId, @ApplicationId, @Component, @Confidence, @Bytes, @Files)
                """, footprints.Select(row => new
            {
                scanId,
                row.Key.ApplicationId,
                row.Key.Component,
                row.Key.Confidence,
                row.Value.Bytes,
                row.Value.Files
            }), transaction);
            db.Execute("""
                INSERT INTO cloudTotals (scanId, state, files, logicalBytes, measuredLocalBytes, unmeasuredFiles)
                VALUES (@scanId, @State, @Files, @LogicalBytes, @MeasuredLocalBytes, @UnmeasuredFiles)
                """, clouds.Values.Select(row => new
            {
                scanId,
                row.State,
                row.Files,
                row.LogicalBytes,
                row.MeasuredLocalBytes,
                row.UnmeasuredFiles
            }), transaction);
        }
    }

    internal sealed class BatchWriter : IDisposable
    {
        private readonly SqliteConnection db;
        private readonly sqlite3 handle;
        private readonly sqlite3_stmt insert;
        private readonly string scanId;

        internal BatchWriter(string connectionString, string scanId, bool protectIndex)
        {
            this.scanId = scanId;
            var settings = new SqliteConnectionStringBuilder(connectionString) { Pooling = false };
            db = new SqliteConnection(settings.ToString());
            try
            {
                OpenIndexConnection(db, protectIndex);
                // The completed scan is published by Finish with synchronous=FULL.
                db.Execute("PRAGMA synchronous = NORMAL; PRAGMA cache_size = -16384;");
                handle = db.Handle!;
                var result = raw.sqlite3_prepare_v2(handle, """
                    INSERT INTO entries (scanId, id, parentId, name, path, kind, logicalBytes, allocatedBytes,
                      hidden, category, applicationId, component, confidence, attributes, modifiedTicks, identity, evidence,
                      cloudState, unmeasuredFiles)
                    VALUES ($scanId, $id, $parent, $name, $path, $kind, $logical, $allocated,
                      $hidden, $category, $application, $component, $confidence, $attributes, $modified, $identity, $evidence,
                      $cloudState, $unmeasuredFiles)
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

        internal void Save(IReadOnlyList<StorageEntry> entries, IReadOnlyList<ScanIssue> issues, CancellationToken cancellation,
            ScanRollup? rollup = null)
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
                BindInt(18, entry.CloudState);
                BindInt(19, entry.UnmeasuredFiles);
                try
                {
                    Check(raw.sqlite3_step(insert));
                }
                finally
                {
                    raw.sqlite3_reset(insert);
                }
                rollup?.Add(entry);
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

    public void Finish(ScanStatus scan, DriveSummary drive, CancellationToken cancellation = default) =>
        Finish(scan, drive, cancellation, reportStage: null);

    internal void Finish(ScanStatus scan, DriveSummary drive, CancellationToken cancellation, Action<string>? reportStage,
        Action? snapshotSaved = null) => Finish(scan, drive, cancellation, reportStage, snapshotSaved, deferArchiving: false);

    internal void Finish(ScanStatus scan, DriveSummary drive, CancellationToken cancellation, Action<string>? reportStage,
        Action? snapshotSaved, bool deferArchiving, ScanRollup? rollup = null, bool deferComparison = false)
    {
        cancellation.ThrowIfCancellationRequested();
        using var db = Open();
        db.Execute("PRAGMA synchronous = FULL;");
        ComparisonWork? comparison = null;
        IReadOnlyList<string> archiveIds = [];
        WatchCancellation(db, cancellation);
        try
        {
            using var transaction = db.BeginTransaction();
            UpdateStatus(db, scan, drive, transaction);
            if (scan.Status == "completed")
            {
                db.Execute("UPDATE scans SET comparisonData = 1 WHERE id = @Id", scan, transaction);
                comparison = PrepareComparison(db, transaction, scan);
                reportStage?.Invoke("Summarizing storage by category and application.");
                if (rollup is null)
                {
                    db.Execute(FootprintInsert + " AND scanId = @Id" + FootprintGroups, scan, transaction);
                    db.Execute("""
                        INSERT INTO categories (scanId, category, bytes) SELECT scanId, category, SUM(allocatedBytes) FROM entries
                        WHERE scanId = @Id AND kind = 'file' GROUP BY category;
                        INSERT INTO cloudTotals (scanId, state, files, logicalBytes, measuredLocalBytes, unmeasuredFiles)
                        SELECT scanId, cloudState, COUNT(*), SUM(logicalBytes),
                          SUM(CASE WHEN unmeasuredFiles = 0 THEN allocatedBytes ELSE 0 END), SUM(unmeasuredFiles)
                        FROM entries WHERE scanId = @Id AND kind = 'file' AND cloudState <> 0 GROUP BY cloudState;
                        """, scan, transaction);
                }
                else rollup.Save(db, transaction, scan.Id);
                reportStage?.Invoke("Finalizing the index and scan history.");
            }
            if (scan.Status is "interrupted" or "cancelled" or "failed")
                DeleteDetails(db, transaction, "scanId = @Id", scan);
            TrimHistory(db, transaction, scan.Root);
            if (scan.Status == "completed" && !deferArchiving)
                archiveIds = db.Query<string>("""
                    SELECT id FROM (
                      SELECT id, comparisonData FROM scans WHERE root = @Root AND status = 'completed'
                      ORDER BY finishedAt DESC, rowid DESC LIMIT -1 OFFSET 1
                    ) WHERE comparisonData = 1
                    """, scan, transaction).AsList();
            reportStage?.Invoke("Saving the snapshot.");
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
        if (comparison is not null || archiveIds.Count > 0)
        {
            try { snapshotSaved?.Invoke(); }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Could not announce the saved snapshot: {0}", ex);
            }
        }
        if (comparison is not null && !deferComparison)
        {
            try { FinishPendingComparison(scan.Id, cancellation); }
            catch (SqliteException ex)
            {
                System.Diagnostics.Trace.TraceWarning("Could not open the saved snapshot comparison: {0}", ex.Message);
            }
        }
        if (archiveIds.Count > 0 && !cancellation.IsCancellationRequested)
        {
            try { reportStage?.Invoke("Snapshot saved. Preserving earlier scan details."); }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning("Could not announce snapshot history progress: {0}", ex);
            }
            ArchiveScanDetails(db, archiveIds, cancellation);
        }
    }

    internal bool FinishPendingComparison(string scanId, CancellationToken cancellation)
    {
        using var db = Open(pooled: false);
        var pending = PendingComparison;
        string limitation;
        try
        {
            WatchCancellation(db, cancellation);
            // Build results in a private temporary database. Browsing and history deletion can
            // continue while this read transaction holds the two input snapshots steady.
            using (var read = db.BeginTransaction(deferred: true))
            {
                var previousId = db.QuerySingleOrDefault<string>("""
                    SELECT previousId FROM snapshotComparisons WHERE scanId = @scanId AND limitation = @pending
                    """, new { scanId, pending }, read);
                if (previousId is null) return false;
                cancellation.ThrowIfCancellationRequested();
                var current = db.QuerySingle<ComparisonScope>(ComparisonScopes + " WHERE id = @scanId", new { scanId }, read);
                var previous = db.QuerySingle<ComparisonScope>(ComparisonScopes + " WHERE id = @previousId", new { previousId }, read);
                ComputeComparison(db, read, new(current, previous), cancellation, includeEvidence: true);
                cancellation.ThrowIfCancellationRequested();
                read.Commit();
            }

            using var write = db.BeginTransaction();
            var updated = db.Execute("""
                UPDATE snapshotComparisons SET (limitation, added, removed, resized, renamed, netAllocatedBytes) = (
                  SELECT limitation, added, removed, resized, renamed, netAllocatedBytes FROM temp.pairSummary
                ) WHERE scanId = @scanId AND previousId = (SELECT previousId FROM temp.pairSummary)
                  AND limitation = @pending;
                """, new { scanId, pending }, write);
            if (updated == 0) return false; // It was removed or already published during computation.
            db.Execute("""
                INSERT INTO snapshotChanges SELECT * FROM temp.pairChanges;
                INSERT INTO snapshotGrowth SELECT * FROM temp.pairGrowth;
                INSERT INTO snapshotGrowthEvidence SELECT * FROM temp.pairEvidence;
                """, transaction: write);
            cancellation.ThrowIfCancellationRequested();
            write.Commit();
            return true;
        }
        catch (Exception ex)
        {
            limitation = cancellation.IsCancellationRequested ? SkippedComparison : FailedComparison;
            if (!cancellation.IsCancellationRequested)
                System.Diagnostics.Trace.TraceWarning("Snapshot comparison failed after the scan was saved: {0}", ex);
        }
        finally
        {
            raw.sqlite3_progress_handler(db.Handle!, 0, null, null);
        }

        // This snapshot was already committed. A cancelled or failed comparison must not roll it back.
        try
        {
            return db.Execute("UPDATE snapshotComparisons SET limitation = @limitation WHERE scanId = @scanId AND limitation = @pending",
                new { scanId, limitation, pending }) > 0;
        }
        catch (SqliteException ex)
        {
            System.Diagnostics.Trace.TraceWarning("The comparison state will be recovered at startup: {0}", ex.Message);
        }
        return false;
    }

    private static void WatchCancellation(SqliteConnection db, CancellationToken cancellation) =>
        raw.sqlite3_progress_handler(db.Handle!, 2000, _ => cancellation.IsCancellationRequested ? 1 : 0, null);

    internal void MarkCancelled(ScanStatus scan, DriveSummary drive)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        UpdateStatus(db, scan, drive, transaction);
        DeleteDetails(db, transaction, "scanId = @Id", new { scan.Id });
        transaction.Commit();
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
        return db.QuerySingleOrDefault<ScanStatus>(
            $"SELECT {StatusColumns} FROM scans WHERE id = @id AND status <> 'deleted'", new { id });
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

    internal IReadOnlyList<CloudStorageTotal> CloudTotals(string scanId)
    {
        using var db = Open();
        return db.Query<CloudStorageTotal>("""
            SELECT state, files, logicalBytes, measuredLocalBytes, unmeasuredFiles
            FROM cloudTotals WHERE scanId = @scanId ORDER BY state
            """, new { scanId }).AsList();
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
            $"SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND id = @id AND kind = 'directory' AND {VisibleEntries}",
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

    public TreemapContents? Treemap(string scanId, long id, int limit) => Treemap(scanId, id, limit, 0, 0);

    internal TreemapContents? Treemap(string scanId, long id, int limit, int previewFolders, int previewLimit)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var directory = db.QuerySingleOrDefault<StorageEntry>(
            $"SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND id = @id AND kind = 'directory' AND {VisibleEntries}",
            new { scanId, id }, transaction);
        if (directory is null) return null;
        var entries = Children(id, limit);
        return new(directory, entries)
        {
            Previews = entries.Where(entry => entry.Kind == "directory").Take(previewFolders)
                .ToDictionary(entry => entry.Id, Preview)
        };

        TreemapContents Preview(StorageEntry folder)
        {
            var children = Children(folder.Id, previewLimit);
            var preview = new TreemapContents(folder, children);
            // A single dominant subfolder would otherwise replace one oversized blank tile with another.
            if (children.FirstOrDefault() is { Kind: "directory" } largest && (Int128)largest.AllocatedBytes * 10 >= (Int128)folder.AllocatedBytes * 7)
                preview = preview with
                {
                    Previews = new Dictionary<long, TreemapContents>
                    {
                        [largest.Id] = new(largest, Children(largest.Id, previewLimit))
                    }
                };
            return preview;
        }

        IReadOnlyList<StorageEntry> Children(long parentId, int count) => db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND parentId = @parentId AND allocatedBytes > 0
            ORDER BY allocatedBytes DESC, id LIMIT @limit
            """, new { scanId, parentId, limit = count }, transaction).AsList();
    }

    public IReadOnlyList<StorageEntry> Files(string scanId, string mode, int limit, int offset)
        => Search(scanId, new FileQuery(Mode: mode), limit, offset);

    internal HashSet<long> DeletedFileIds(string scanId)
    {
        using var db = Open();
        return db.Query<long>("SELECT entryId FROM deletedFiles WHERE scanId = @scanId", new { scanId }).ToHashSet();
    }

    internal void RecordDeletedFiles(string scanId, IReadOnlyList<long> entryIds)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        db.Execute("""
            INSERT OR IGNORE INTO deletedFiles (scanId, entryId)
            SELECT @scanId, @entryId WHERE EXISTS (SELECT 1 FROM scans WHERE id = @scanId AND status = 'completed')
            """, entryIds.Select(entryId => new { scanId, entryId }), transaction);
        transaction.Commit();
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
            "cloud" => "cloudState <> 0",
            _ => "1 = 1"
        };
        return db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND kind = 'file' AND {filter}
              AND {VisibleEntries}
              AND (@text = '' OR contains_folded(path, @text))
              AND (@extension = '' OR ends_folded(name, @extension))
              AND allocatedBytes >= @minimumBytes
              AND (@modifiedBeforeTicks IS NULL OR (modifiedTicks > 0 AND modifiedTicks < @modifiedBeforeTicks))
              AND (@owner = '' OR applicationId IN (
                SELECT id FROM applications WHERE scanId = @scanId AND contains_folded(name, @owner)
              ))
              AND (@location = '' OR path = @location COLLATE WINDOWS_NOCASE OR starts_folded(path, @prefix))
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
            SELECT id, finishedAt, totalBytes, freeBytes, allocatedBytes AS indexedBytes,
              startedAt, files, directories, issues, reparsePoints, comparisonData FROM (
              SELECT rowid AS scanOrder, * FROM scans WHERE root = @root AND status = 'completed'
              ORDER BY finishedAt DESC, scanOrder DESC LIMIT 100
            ) ORDER BY finishedAt, scanOrder
            """, new { root }).AsList();
    }

}
