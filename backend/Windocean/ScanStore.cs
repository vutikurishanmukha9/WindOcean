using Dapper;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Windocean;

public sealed class ScanStore
{
    private readonly string connectionString;
    private const string EntryColumns =
        "id, parentId, name, path, kind, logicalBytes, allocatedBytes, hidden, category, applicationId, component, confidence";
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
        INSERT INTO applicationFootprints
        SELECT scanId, applicationId, component, confidence, SUM(allocatedBytes), COUNT(*)
        FROM entries WHERE kind = 'file' AND applicationId IS NOT NULL
        """;
    private const string FootprintGroups = " GROUP BY scanId, applicationId, component, confidence;";
    private const string ApplicationList = AppSummary + """

        AND (@query = '' OR instr(lower(a.name || ' ' || a.publisher), lower(@query)) > 0)
        GROUP BY a.id ORDER BY allocatedBytes DESC, a.name, a.id LIMIT @limit OFFSET @offset
        """;
    private const string LatestScan = $"SELECT {StatusColumns} FROM scans WHERE root = @root AND status = 'completed' ORDER BY finishedAt DESC LIMIT 1";
    private const string ScanCategories = "SELECT category, bytes FROM categories WHERE scanId = @scanId ORDER BY bytes DESC";
    private const string ScanIssues = "SELECT path, reason FROM scanIssues WHERE scanId = @scanId LIMIT 200";

    public ScanStore(string filename)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = filename, DefaultTimeout = 15 }.ToString();
        using var db = Open();
        db.Execute("""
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
            """);
        using var transaction = db.BeginTransaction();
        db.Execute("""
            UPDATE scans SET status = 'interrupted', finishedAt = strftime('%Y-%m-%dT%H:%M:%fZ','now'),
              message = 'The scanning service stopped.' WHERE status IN ('queued','running');
            DELETE FROM entries WHERE scanId IN (SELECT id FROM scans WHERE status IN ('interrupted','cancelled','failed'));
            DELETE FROM applications WHERE scanId IN (SELECT id FROM scans WHERE status IN ('interrupted','cancelled','failed'));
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
        transaction.Commit();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public void Create(ScanStatus scan, DriveSummary drive)
    {
        using var db = Open();
        db.Execute("""
            INSERT INTO scans (id, root, status, startedAt, totalBytes, freeBytes)
            VALUES (@Id, @Root, @Status, @StartedAt, @TotalBytes, @FreeBytes)
            """, new { scan.Id, scan.Root, scan.Status, scan.StartedAt, drive.TotalBytes, drive.FreeBytes });
    }

    public void SaveApplications(string scanId, IEnumerable<ApplicationInfo> applications)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        db.Execute("INSERT INTO applications VALUES (@scanId, @Id, @Name, @Publisher, @Source)",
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
                    INSERT INTO entries VALUES ($scanId, $id, $parent, $name, $path, $kind, $logical, $allocated,
                      $hidden, $category, $application, $component, $confidence)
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
                db.Execute("INSERT INTO scanIssues VALUES (@scanId, @Path, @Reason)",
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

    public void Finish(ScanStatus scan, DriveSummary drive)
    {
        using var db = Open();
        db.Execute("PRAGMA synchronous = FULL;");
        using var transaction = db.BeginTransaction();
        db.Execute("""
            UPDATE scans SET status = @Status, finishedAt = @FinishedAt, files = @Files, directories = @Directories,
              allocatedBytes = @AllocatedBytes, issues = @Issues, reparsePoints = @ReparsePoints, message = @Message,
              totalBytes = @TotalBytes, freeBytes = @FreeBytes WHERE id = @Id
            """, new
        {
            scan.Id, scan.Status, scan.FinishedAt, scan.Files, scan.Directories, scan.AllocatedBytes, scan.Issues,
            scan.ReparsePoints, scan.Message, drive.TotalBytes, drive.FreeBytes
        }, transaction);
        if (scan.Status == "completed")
        {
            db.Execute(FootprintInsert + " AND scanId = @Id" + FootprintGroups, scan, transaction);
            db.Execute("""
                INSERT INTO categories SELECT scanId, category, SUM(allocatedBytes) FROM entries
                WHERE scanId = @Id AND kind = 'file' GROUP BY category;
                DELETE FROM entries WHERE scanId IN (
                  SELECT id FROM scans WHERE root = @Root AND status = 'completed' AND id <> @Id
                );
                DELETE FROM applications WHERE scanId IN (
                  SELECT id FROM scans WHERE root = @Root AND status = 'completed' AND id <> @Id
                );
                DELETE FROM applicationFootprints WHERE scanId IN (
                  SELECT id FROM scans WHERE root = @Root AND status = 'completed' AND id <> @Id
                );
                """, scan, transaction);
        }
        else
        {
            db.Execute("DELETE FROM entries WHERE scanId = @Id; DELETE FROM applications WHERE scanId = @Id;",
                scan, transaction);
        }
        transaction.Commit();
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

    public IReadOnlyList<ApplicationTotal> Applications(string scanId, int limit, int offset = 0, string query = "")
    {
        using var db = Open();
        return db.Query<ApplicationTotal>(ApplicationList, new { scanId, limit, offset, query }).AsList();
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
            new { scanId, limit = 5, offset = 0, query = "" }, transaction).AsList();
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
        return new(application, components, entries);
    }

    public DirectoryContents? Directory(string scanId, long id, int limit, int offset)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: true);
        var directory = db.QuerySingleOrDefault<StorageEntry>(
            $"SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND id = @id AND kind = 'directory'",
            new { scanId, id }, transaction);
        if (directory is null) return null;
        var entries = db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND parentId = @id
            ORDER BY kind, allocatedBytes DESC, id LIMIT @limit OFFSET @offset
            """, new { scanId, id, limit, offset }, transaction).AsList();
        var total = db.ExecuteScalar<long>("SELECT COUNT(*) FROM entries WHERE scanId = @scanId AND parentId = @id",
            new { scanId, id }, transaction);
        return new(directory, entries, total);
    }

    public IReadOnlyList<StorageEntry> Treemap(string scanId, long id, int limit)
    {
        using var db = Open();
        return db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND parentId = @id AND allocatedBytes > 0
            ORDER BY allocatedBytes DESC, id LIMIT @limit
            """, new { scanId, id, limit }).AsList();
    }

    public IReadOnlyList<StorageEntry> Files(string scanId, string mode, int limit, int offset)
    {
        using var db = Open();
        var filter = mode switch
        {
            "hidden" => "hidden = 1",
            "developer" => "kind = 'file' AND category = 'Developer storage'",
            "cache" => "kind = 'file' AND category = 'Caches & temporary'",
            _ => "kind = 'file'"
        };
        return db.Query<StorageEntry>($"""
            SELECT {EntryColumns} FROM entries WHERE scanId = @scanId AND {filter}
            ORDER BY allocatedBytes DESC, id LIMIT @limit OFFSET @offset
            """, new { scanId, limit, offset }).AsList();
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
