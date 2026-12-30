import Foundation

public struct StorageIndex: Sendable {
    private let folder: URL
    private let filename: URL
    private static let scanColumns = """
        id, root, finished, allocated, files, folders, unreadable, skipped, total, available, wholeVolume, sharedCapacity, rules
        """
    private static let entryColumns = """
        path, parent, name, directory, logical, allocated, modified, hidden, system, owner, component, evidence, identity, hardlinked
        """
    private static let entrySchema = """
        scanID TEXT NOT NULL, path TEXT NOT NULL, parent TEXT NOT NULL, name TEXT NOT NULL, directory INTEGER NOT NULL,
        logical INTEGER NOT NULL, allocated INTEGER NOT NULL, modified REAL, hidden INTEGER NOT NULL,
        system INTEGER NOT NULL, owner TEXT, component TEXT, evidence TEXT, identity TEXT, hardlinked INTEGER NOT NULL,
        PRIMARY KEY(scanID, path)
        """

    public init(folder: URL) throws {
        let directory = folder.standardizedFileURL
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
            attributes: [.posixPermissions: 0o700])
        guard try directory.resourceValues(forKeys: [.isSymbolicLinkKey]).isSymbolicLink != true else {
            throw StorageFailure("The storage index directory cannot be a symbolic link.")
        }
        self.folder = directory.resolvingSymlinksInPath()
        filename = self.folder.appendingPathComponent("storage.sqlite")
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: self.folder.path)
        let db = try Database(filename)
        let autoVacuum = try db.read("PRAGMA auto_vacuum") { $0.number(0) }.first
        if autoVacuum != 2 {
            let schemaVersion = try db.read("PRAGMA user_version") { $0.number(0) }.first ?? 0
            try db.script("PRAGMA auto_vacuum = INCREMENTAL;")
            if autoVacuum == 0 && schemaVersion > 0 { try db.script("VACUUM;") }
        }
        guard try db.read("PRAGMA journal_mode = WAL", decode: { try $0.requiredText(0) }).first == "wal" else {
            throw StorageFailure("The storage index could not enable WAL mode.")
        }
        try db.script("""
            BEGIN IMMEDIATE;
            CREATE TABLE IF NOT EXISTS scans (
              id TEXT PRIMARY KEY, root TEXT NOT NULL, finished REAL NOT NULL, allocated INTEGER NOT NULL,
              files INTEGER NOT NULL, folders INTEGER NOT NULL, unreadable INTEGER NOT NULL, skipped INTEGER NOT NULL,
              total INTEGER, available INTEGER, wholeVolume INTEGER NOT NULL, sharedCapacity INTEGER NOT NULL,
              rules TEXT NOT NULL, volume TEXT, filesystem TEXT NOT NULL, skipSignature TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS scan_scope ON scans(root, finished DESC);
            CREATE TABLE IF NOT EXISTS entries (\(Self.entrySchema));
            CREATE INDEX IF NOT EXISTS entry_folder ON entries(scanID, parent, allocated DESC);
            CREATE INDEX IF NOT EXISTS entry_size ON entries(scanID, allocated DESC);
            CREATE INDEX IF NOT EXISTS entry_owner ON entries(scanID, owner, allocated DESC) WHERE directory = 0;
            CREATE TABLE IF NOT EXISTS issues (scanID TEXT NOT NULL, path TEXT NOT NULL, reason TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS issue_scan ON issues(scanID);
            CREATE TABLE IF NOT EXISTS comparisons (
              scanID TEXT PRIMARY KEY, previousID TEXT NOT NULL, reason TEXT, allocated INTEGER
            );
            CREATE TABLE IF NOT EXISTS changes (
              scanID TEXT NOT NULL, kind TEXT NOT NULL, previousPath TEXT, currentPath TEXT, allocated INTEGER NOT NULL, owner TEXT
            );
            CREATE INDEX IF NOT EXISTS changes_scan ON changes(scanID);
            """)
        let columns = try db.read("PRAGMA table_info(scans)") { try $0.requiredText(1) }
        if !columns.contains("caseSensitive") {
            try db.script("ALTER TABLE scans ADD COLUMN caseSensitive INTEGER;")
        }
        try db.script("PRAGMA user_version = 2; COMMIT;")
        try db.protectFiles()
    }

    public func scan(_ scope: ScanScope, keep: Int64 = 30,
        progress: @Sendable (ScanProgress) -> Void = { _ in }) throws -> ScanSummary {
        let excluded = folder.resolvingSymlinksInPath().path
        let selected = scope.scannedURL.path
        if selected == excluded || selected.hasPrefix(excluded + "/") {
            throw StorageFailure("Choose a folder outside the Windocean index.")
        }
        let db = try Database(filename)
        try db.script("""
            PRAGMA temp_store = FILE;
            PRAGMA temp.cache_size = -2048;
            CREATE TEMP TABLE pendingEntries (\(Self.entrySchema));
            CREATE TEMP TABLE seenHardLinks (identity TEXT PRIMARY KEY) WITHOUT ROWID;
            BEGIN;
            """)
        do {
            let id = UUID().uuidString
            let insert = try db.prepare("INSERT INTO pendingEntries VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)")
            let rememberLink = try db.prepare("INSERT OR IGNORE INTO seenHardLinks VALUES (?)")
            let coverage = try MacStorage.walk(scope, excluding: folder, countHardLink: { identity in
                try rememberLink.write([.text(identity)]) == 1
            }, append: { entry in
                try insert.write([.text(id), .text(entry.path), .text(entry.parent), .text(entry.name), .flag(entry.directory),
                    .number(entry.logical), .number(entry.allocated), .date(entry.modified), .flag(entry.hidden), .flag(entry.system),
                    .optional(entry.owner), .optional(entry.component), .optional(entry.evidence), .optional(entry.identity),
                    .flag(entry.hardlinked)])
            }, report: progress)
            try Task.checkCancellation()
            let refreshed = try MacStorage.describe(scope.root)
            guard refreshed.volumeKey == scope.volumeKey && refreshed.device == scope.device else {
                throw StorageFailure("The volume changed while the scan was running.")
            }
            let summary = ScanSummary(id: id, root: scope.root.path, finished: .now, allocated: coverage.allocated,
                files: coverage.files, folders: coverage.folders, unreadable: coverage.unreadable, skipped: coverage.skipped,
                total: refreshed.capacity, available: refreshed.available, wholeVolume: scope.wholeVolume,
                sharedCapacity: scope.sharedCapacity, rules: MacStorage.rules)
            try db.script("COMMIT; BEGIN IMMEDIATE;")
            try Task.checkCancellation()
            try db.script("INSERT INTO entries SELECT * FROM pendingEntries;")
            if let previous = try previousScope(db, summary.root) {
                try compare(db, current: summary, previous: previous, scope: scope, coverage: coverage)
            }
            let caseSensitive = refreshed.caseSensitive.map { $0 ? Int64(1) : Int64(0) }
            try db.write("""
                INSERT INTO scans (\(Self.scanColumns), volume, filesystem, skipSignature, caseSensitive)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """, [
                .text(id), .text(summary.root), .date(summary.finished), .number(summary.allocated), .number(summary.files),
                .number(summary.folders), .number(summary.unreadable), .number(summary.skipped), .optional(summary.total),
                .optional(summary.available), .flag(summary.wholeVolume), .flag(summary.sharedCapacity), .text(summary.rules),
                .optional(scope.volumeKey), .text(scope.filesystem), .text(coverage.signature), .optional(caseSensitive)
            ])
            if let volume = scope.volumeKey, let caseSensitive {
                try db.write("UPDATE scans SET caseSensitive = ? WHERE volume = ? AND caseSensitive IS NULL",
                    [.number(caseSensitive), .text(volume)])
            }
            for issue in coverage.issues {
                try db.write("INSERT INTO issues VALUES (?, ?, ?)", [.text(id), .text(issue.path), .text(issue.reason)])
            }
            try db.write("DELETE FROM entries WHERE scanID IN (SELECT id FROM scans WHERE root = ? AND id <> ?)",
                [.text(summary.root), .text(id)])
            try db.write("""
                DELETE FROM scans WHERE id IN (
                  SELECT id FROM scans WHERE root = ? ORDER BY finished DESC, rowid DESC LIMIT -1 OFFSET ?
                )
                """, [.text(summary.root), .number(max(2, min(30, keep)))])
            try db.script("""
                DELETE FROM issues WHERE scanID NOT IN (SELECT id FROM scans);
                DELETE FROM comparisons WHERE scanID NOT IN (SELECT id FROM scans)
                   OR previousID NOT IN (SELECT id FROM scans);
                DELETE FROM changes WHERE scanID NOT IN (SELECT scanID FROM comparisons);
                """)
            try Task.checkCancellation()
            try db.script("COMMIT;")
            try? db.script("PRAGMA incremental_vacuum(512); PRAGMA wal_checkpoint(TRUNCATE);")
            return summary
        } catch {
            try? db.script("ROLLBACK;")
            throw error
        }
    }

    public func history(_ root: String) throws -> [ScanSummary] {
        try Database(filename).read("""
            SELECT \(Self.scanColumns) FROM scans WHERE root = ? ORDER BY finished DESC, rowid DESC LIMIT 30
            """, [.text(root)]) {
            try ScanSummary(id: $0.requiredText(0), root: $0.requiredText(1), finished: $0.requiredDate(2), allocated: $0.number(3),
                files: $0.number(4), folders: $0.number(5), unreadable: $0.number(6), skipped: $0.number(7),
                total: $0.optionalNumber(8), available: $0.optionalNumber(9), wholeVolume: $0.flag(10),
                sharedCapacity: $0.flag(11), rules: $0.requiredText(12))
        }
    }

    public func entries(_ scan: String, folder: String, offset: Int64 = 0, limit: Int64 = 201) throws -> [IndexedEntry] {
        try Database(filename).read("""
            SELECT \(Self.entryColumns) FROM entries WHERE scanID = ? AND parent = ?
            ORDER BY allocated DESC, path LIMIT ? OFFSET ?
            """, [.text(scan), .text(folder), .number(limit), .number(offset)], decode: entry)
    }

    public func search(_ scan: String, _ query: FileQuery, offset: Int64 = 0) throws -> [IndexedEntry] {
        let suffix = query.ext.trimmingCharacters(in: CharacterSet(charactersIn: ". "))
        var location = query.location.trimmingCharacters(in: .whitespacesAndNewlines)
        while location.count > 1 && location.hasSuffix("/") { location.removeLast() }
        let db = try Database(filename)
        var caseSensitive = false
        if !location.isEmpty,
           let (root, volume, stored) = try db.read("SELECT root, volume, caseSensitive FROM scans WHERE id = ?", [.text(scan)],
                decode: { (try $0.requiredText(0), $0.text(1), $0.optionalNumber(2)) }).first {
            if let stored {
                caseSensitive = stored != 0
            } else if let volume, let current = try? MacStorage.describe(URL(fileURLWithPath: root)),
                      current.volumeKey == volume {
                caseSensitive = current.caseSensitive ?? false
            }
        }
        let condition = switch query.mode {
        case .files: "1 = 1"
        case .hidden: "hidden = 1"
        case .system: "system = 1"
        case .developer: "component = 'Developer data'"
        }
        return try db.read("""
            SELECT \(Self.entryColumns) FROM entries WHERE scanID = ? AND directory = 0 AND \(condition) AND allocated >= ?
              AND (?3 = '' OR instr(fold_search(path), fold_search(?3)) > 0)
              AND (?4 = '' OR substr(fold_search(name), -length(fold_search(?4))) = fold_search(?4))
              AND (?5 = '' OR instr(fold_search(owner), fold_search(?5)) > 0)
              AND (?6 = '' OR CASE WHEN ?10 THEN path = ?6 OR instr(path, ?7) = 1
                ELSE fold_search(path) = fold_search(?6) OR instr(fold_search(path), fold_search(?7)) = 1 END)
              AND (?8 IS NULL OR modified < ?8)
            ORDER BY allocated DESC, path LIMIT 201 OFFSET ?9
            """, [.text(scan), .number(query.minimum), .text(query.text), .text(suffix.isEmpty ? "" : "." + suffix),
                .text(query.owner), .text(location), .text(location.hasSuffix("/") ? location : location + "/"),
                .date(query.modifiedBefore), .number(offset), .flag(caseSensitive)], decode: entry)
    }

    public func applications(_ scan: String) throws -> [ApplicationFootprint] {
        try Database(filename).read("""
            SELECT owner, sum(logical), sum(allocated) FROM entries WHERE scanID = ? AND owner IS NOT NULL AND directory = 0
            GROUP BY owner ORDER BY sum(allocated) DESC, owner LIMIT 250
            """, [.text(scan)]) { try ApplicationFootprint(owner: $0.requiredText(0), logical: $0.number(1), allocated: $0.number(2)) }
    }

    public func applicationEntries(_ scan: String, owner: String) throws -> [IndexedEntry] {
        try Database(filename).read("""
            SELECT \(Self.entryColumns) FROM entries WHERE scanID = ? AND owner = ? AND directory = 0
            ORDER BY allocated DESC, path LIMIT 30
            """, [.text(scan), .text(owner)], decode: entry)
    }

    public func issues(_ scan: String) throws -> [ScanIssue] {
        try Database(filename).read("SELECT path, reason FROM issues WHERE scanID = ?", [.text(scan)]) {
            try ScanIssue(path: $0.requiredText(0), reason: $0.requiredText(1))
        }
    }

    public func comparison(_ scan: String) throws -> SnapshotComparison? {
        let db = try Database(filename)
        let rows = try db.read("SELECT previousID, reason, allocated FROM comparisons WHERE scanID = ?", [.text(scan)]) {
            (try $0.requiredText(0), $0.text(1), $0.optionalNumber(2))
        }
        guard let (previous, reason, bytes) = rows.first else { return nil }
        let changes = try db.read("""
            SELECT kind, previousPath, currentPath, allocated, owner FROM changes WHERE scanID = ?
            ORDER BY abs(allocated) DESC, coalesce(currentPath, previousPath), kind
            """, [.text(scan)]) {
            try SnapshotChange(kind: $0.requiredText(0), previousPath: $0.text(1), currentPath: $0.text(2),
                allocated: $0.number(3), owner: $0.text(4))
        }
        return SnapshotComparison(previousID: previous, reason: reason, allocated: bytes, changes: changes)
    }

    public func report(_ summary: ScanSummary) throws -> Data {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        let changes = try comparison(summary.id)
        let unexplained: Int64?
        if summary.wholeVolume, !summary.sharedCapacity, let total = summary.total, let free = summary.available,
           free >= 0, total >= free, summary.allocated >= 0, total - free >= summary.allocated {
            unexplained = total - free - summary.allocated
        } else { unexplained = nil }
        let report = Report(version: 1, platform: "macos", scanId: summary.id, finishedAt: summary.finished,
            files: summary.files, directories: summary.folders, allocatedBytes: summary.allocated,
            unreadablePaths: summary.unreadable, skippedPaths: summary.skipped, wholeVolume: summary.wholeVolume,
            volumeTotalBytes: summary.total, volumeFreeBytes: summary.available, unknownVolumeBytes: unexplained, ruleVersion: summary.rules,
            applications: try applications(summary.id), observedChange: changes?.allocated, comparisonNote: changes?.reason)
        return try encoder.encode(report)
    }

    private func entry(_ row: Statement) throws -> IndexedEntry {
        try IndexedEntry(path: row.requiredText(0), parent: row.requiredText(1), name: row.requiredText(2), directory: row.flag(3),
            logical: row.number(4), allocated: row.number(5), modified: row.date(6), hidden: row.flag(7),
            system: row.flag(8), owner: row.text(9), component: row.text(10), evidence: row.text(11),
            identity: row.text(12), hardlinked: row.flag(13))
    }

    private func previousScope(_ db: Database, _ root: String) throws -> PreviousScope? {
        try db.read("""
            SELECT id, volume, filesystem, rules, skipSignature, unreadable FROM scans WHERE root = ?
            ORDER BY finished DESC, rowid DESC LIMIT 1
            """, [.text(root)]) {
            try PreviousScope(id: $0.requiredText(0), volume: $0.text(1), filesystem: $0.requiredText(2),
                rules: $0.requiredText(3), skips: $0.requiredText(4), unreadable: $0.number(5))
        }.first
    }

    private func compare(_ db: Database, current: ScanSummary, previous: PreviousScope, scope: ScanScope,
        coverage: ScanCoverage) throws {
        let reason: String?
        if scope.volumeKey == nil || previous.volume != scope.volumeKey || previous.filesystem != scope.filesystem {
            reason = "The volume identity or filesystem could not be matched."
        } else if previous.rules != current.rules {
            reason = "The attribution rules changed."
        } else if previous.unreadable != current.unreadable || previous.skips != coverage.signature {
            reason = "Scan coverage changed. Growth is unknown."
        } else { reason = nil }
        try db.write("INSERT INTO comparisons(scanID, previousID, reason) VALUES (?, ?, ?)",
            [.text(current.id), .text(previous.id), .optional(reason)])
        guard reason == nil else { return }
        try db.write("""
            CREATE TEMP TABLE compared AS
            WITH aliases AS (
              SELECT e.*, EXISTS (
                SELECT 1 FROM entries peer WHERE peer.scanID = CASE WHEN e.scanID = ?1 THEN ?2 ELSE ?1 END
                  AND peer.path = e.path AND peer.identity = e.identity AND peer.directory = 0
              ) AS sharedPath
              FROM entries e WHERE e.scanID IN (?1, ?2) AND e.directory = 0 AND e.hardlinked = 1
            ), items AS (
              SELECT *, row_number() OVER (PARTITION BY scanID, identity ORDER BY sharedPath DESC, path) AS representative,
                sum(allocated) OVER (PARTITION BY scanID, identity) AS bytes,
                count(*) OVER (PARTITION BY scanID, identity) AS links,
                sum(sharedPath) OVER (PARTITION BY scanID, identity) AS sharedPaths
              FROM aliases
            )
            SELECT scanID, path, identity, logical, allocated, owner, 1 AS links, 0 AS sharedPaths FROM entries
            WHERE scanID IN (?1, ?2) AND directory = 0 AND hardlinked = 0
            UNION ALL
            SELECT scanID, path, identity, logical, bytes, 'Shared', links, sharedPaths FROM items WHERE representative = 1
            """, [.text(current.id), .text(previous.id)])
        try db.script("CREATE INDEX temp.compared_identity ON compared(scanID, identity);")
        try db.write("""
            CREATE TEMP TABLE differences AS
            WITH pairs AS (
              SELECT o.path AS previousPath, n.path AS currentPath,
                n.allocated - coalesce(o.allocated, 0) AS allocated, n.owner,
                o.logical <> n.logical AS logicalChanged,
                max(o.links, n.links) > 1 AND max(o.links, n.links) > max(o.sharedPaths, n.sharedPaths) AS linksChanged
              FROM compared n LEFT JOIN compared o ON o.scanID = ?2 AND o.identity = n.identity
              WHERE n.scanID = ?1
            )
            SELECT CASE WHEN previousPath IS NULL THEN 'Added' WHEN linksChanged THEN 'Links changed'
              WHEN previousPath <> currentPath THEN 'Renamed' ELSE 'Resized' END AS kind,
              previousPath, currentPath, allocated, owner
            FROM pairs WHERE previousPath IS NULL OR linksChanged OR previousPath <> currentPath OR allocated <> 0 OR logicalChanged
            UNION ALL
            SELECT 'Removed', o.path, NULL, -o.allocated, o.owner FROM compared o
            WHERE o.scanID = ?2 AND NOT EXISTS (SELECT 1 FROM compared n WHERE n.scanID = ?1 AND n.identity = o.identity)
            """, [.text(current.id), .text(previous.id)])
        try db.write("UPDATE comparisons SET allocated = (SELECT coalesce(sum(allocated), 0) FROM differences) WHERE scanID = ?",
            [.text(current.id)])
        try db.write("""
            INSERT INTO changes SELECT ?, kind, previousPath, currentPath, allocated, owner
            FROM differences ORDER BY abs(allocated) DESC, coalesce(currentPath, previousPath), kind LIMIT 200
            """, [.text(current.id)])
    }

    private struct PreviousScope {
        let id: String
        let volume: String?
        let filesystem: String
        let rules: String
        let skips: String
        let unreadable: Int64
    }

    private struct Report: Codable {
        let version: Int
        let platform: String
        let scanId: String
        let finishedAt: Date
        let files: Int64
        let directories: Int64
        let allocatedBytes: Int64
        let unreadablePaths: Int64
        let skippedPaths: Int64
        let wholeVolume: Bool
        let volumeTotalBytes: Int64?
        let volumeFreeBytes: Int64?
        let unknownVolumeBytes: Int64?
        let ruleVersion: String
        let applications: [ApplicationFootprint]
        let observedChange: Int64?
        let comparisonNote: String?
    }
}
