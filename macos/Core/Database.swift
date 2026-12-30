import CSQLite
import Darwin
import Foundation

enum Value {
    case text(String), number(Int64), real(Double), null
    static func optional(_ value: String?) -> Self { value.map(Self.text) ?? .null }
    static func optional(_ value: Int64?) -> Self { value.map(Self.number) ?? .null }
    static func date(_ value: Date?) -> Self { value.map { .real($0.timeIntervalSince1970) } ?? .null }
    static func flag(_ value: Bool) -> Self { .number(value ? 1 : 0) }
}

final class Database {
    fileprivate let handle: OpaquePointer
    private let filename: String

    init(_ url: URL) throws {
        let path = url.deletingLastPathComponent().resolvingSymlinksInPath().appendingPathComponent(url.lastPathComponent).path
        try Self.protectFiles(at: path)
        var connection: OpaquePointer?
        let result = sqlite3_open_v2(path, &connection, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_NOFOLLOW, nil)
        guard result == SQLITE_OK, let connection else {
            if let connection { sqlite3_close(connection) }
            throw StorageFailure("The local storage index could not be opened.")
        }
        do {
            guard sqlite3_busy_timeout(connection, 10000) == SQLITE_OK else {
                throw StorageFailure(String(cString: sqlite3_errmsg(connection)))
            }
            let registration = sqlite3_create_function_v2(connection, "fold_search", 1, SQLITE_UTF8 | SQLITE_DETERMINISTIC,
                nil, { context, _, arguments in
                    guard let value = arguments?[0], let bytes = sqlite3_value_text(value) else {
                        sqlite3_result_null(context)
                        return
                    }
                    let original = String(decoding: UnsafeBufferPointer(start: bytes, count: Int(sqlite3_value_bytes(value))), as: UTF8.self)
                    let folded = original.folding(options: .caseInsensitive, locale: Locale(identifier: "en_US_POSIX"))
                        .precomposedStringWithCanonicalMapping
                    guard let size = Int32(exactly: folded.utf8.count) else {
                        sqlite3_result_error_toobig(context)
                        return
                    }
                    let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
                    folded.withCString { sqlite3_result_text(context, $0, size, transient) }
                }, nil, nil, nil)
            guard registration == SQLITE_OK else { throw StorageFailure(String(cString: sqlite3_errmsg(connection))) }
            try Self.protectFiles(at: path)
        } catch {
            sqlite3_close(connection)
            throw error
        }
        filename = path
        handle = connection
    }

    deinit { sqlite3_close(handle) }

    func protectFiles() throws { try Self.protectFiles(at: filename) }

    private static func protectFiles(at filename: String) throws {
        for path in [filename, filename + "-wal", filename + "-shm", filename + "-journal"] {
            let fd = open(path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK)
            if fd < 0 && errno == ENOENT { continue }
            guard fd >= 0 else { throw StorageFailure("The storage index or a companion file is inaccessible or linked.") }
            defer { close(fd) }
            var info = stat()
            guard fstat(fd, &info) == 0, (info.st_mode & mode_t(S_IFMT)) == mode_t(S_IFREG),
                  info.st_uid == geteuid(), info.st_nlink == 1 else {
                throw StorageFailure("The storage index requires regular files owned by the current user.")
            }
            if info.st_mode & 0o777 != 0o600 && fchmod(fd, 0o600) != 0 {
                throw StorageFailure("The storage index permissions could not be set.")
            }
        }
    }

    func script(_ sql: String) throws {
        try check(sqlite3_exec(handle, sql, nil, nil, nil))
    }

    func write(_ sql: String, _ values: [Value] = []) throws {
        _ = try prepare(sql).write(values)
    }

    func read<T>(_ sql: String, _ values: [Value] = [], decode: (Statement) throws -> T) throws -> [T] {
        let statement = try prepare(sql)
        try statement.bind(values)
        var rows: [T] = []
        while try statement.next() { rows.append(try decode(statement)) }
        return rows
    }

    func prepare(_ sql: String) throws -> Statement {
        try sql.withCString { source in
            var statement: OpaquePointer?
            var tail: UnsafePointer<CChar>?
            try check(sqlite3_prepare_v2(handle, source, -1, &statement, &tail))
            guard let statement else { throw StorageFailure("The storage index query was empty.") }
            if let tail, !String(cString: tail).trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
                sqlite3_finalize(statement)
                throw StorageFailure("Expected a single storage index statement.")
            }
            return Statement(self, statement)
        }
    }

    private func check(_ code: Int32) throws {
        guard code == SQLITE_OK else { throw StorageFailure(String(cString: sqlite3_errmsg(handle))) }
    }
}

final class Statement {
    private let owner: Database
    private var database: OpaquePointer { owner.handle }
    private let handle: OpaquePointer

    init(_ owner: Database, _ handle: OpaquePointer) {
        self.owner = owner
        self.handle = handle
    }

    deinit { sqlite3_finalize(handle) }

    @discardableResult
    func write(_ values: [Value]) throws -> Int32 {
        defer {
            sqlite3_reset(handle)
            sqlite3_clear_bindings(handle)
        }
        try bind(values)
        _ = try next()
        return sqlite3_changes(database)
    }

    func bind(_ values: [Value]) throws {
        guard values.count == Int(sqlite3_bind_parameter_count(handle)) else {
            throw StorageFailure("The storage index query received the wrong number of parameters.")
        }
        let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)
        for (position, value) in values.enumerated() {
            let index = Int32(position + 1)
            let code: Int32
            switch value {
            case .text(let text):
                guard let size = Int32(exactly: text.utf8.count) else { throw StorageFailure("Storage index text is too long.") }
                code = text.withCString { sqlite3_bind_text(handle, index, $0, size, transient) }
            case .number(let number): code = sqlite3_bind_int64(handle, index, number)
            case .real(let number): code = sqlite3_bind_double(handle, index, number)
            case .null: code = sqlite3_bind_null(handle, index)
            }
            guard code == SQLITE_OK else { throw StorageFailure(String(cString: sqlite3_errmsg(database))) }
        }
    }

    func next() throws -> Bool {
        switch sqlite3_step(handle) {
        case SQLITE_ROW: return true
        case SQLITE_DONE: return false
        default: throw StorageFailure(String(cString: sqlite3_errmsg(database)))
        }
    }

    func text(_ index: Int32) -> String? {
        guard let bytes = sqlite3_column_text(handle, index) else { return nil }
        return String(decoding: UnsafeBufferPointer(start: bytes, count: Int(sqlite3_column_bytes(handle, index))), as: UTF8.self)
    }

    func requiredText(_ index: Int32) throws -> String {
        guard let value = text(index) else { throw StorageFailure("The storage index is missing required text.") }
        return value
    }

    func requiredDate(_ index: Int32) throws -> Date {
        guard let value = date(index), value.timeIntervalSince1970.isFinite else {
            throw StorageFailure("The storage index has an invalid timestamp.")
        }
        return value
    }
    func number(_ index: Int32) -> Int64 { sqlite3_column_int64(handle, index) }
    func optionalNumber(_ index: Int32) -> Int64? {
        sqlite3_column_type(handle, index) == SQLITE_NULL ? nil : number(index)
    }
    func date(_ index: Int32) -> Date? {
        sqlite3_column_type(handle, index) == SQLITE_NULL ? nil :
            Date(timeIntervalSince1970: sqlite3_column_double(handle, index))
    }
    func flag(_ index: Int32) -> Bool { number(index) != 0 }
}
