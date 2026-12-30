import CSQLite
import Foundation

enum Value {
    case text(String), number(Int64), real(Double), null
    static func optional(_ value: String?) -> Self { value.map(Self.text) ?? .null }
    static func optional(_ value: Int64?) -> Self { value.map(Self.number) ?? .null }
    static func date(_ value: Date?) -> Self { value.map { .real($0.timeIntervalSince1970) } ?? .null }
    static func flag(_ value: Bool) -> Self { .number(value ? 1 : 0) }
}

final class Database {
    private let handle: OpaquePointer

    init(_ url: URL) throws {
        var connection: OpaquePointer?
        let result = sqlite3_open_v2(url.path, &connection, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE, nil)
        guard result == SQLITE_OK, let connection else {
            if let connection { sqlite3_close(connection) }
            throw StorageFailure("The local storage index could not be opened.")
        }
        handle = connection
        sqlite3_busy_timeout(connection, 10000)
    }

    deinit { sqlite3_close(handle) }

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
            return Statement(handle, statement)
        }
    }

    private func check(_ code: Int32) throws {
        guard code == SQLITE_OK else { throw StorageFailure(String(cString: sqlite3_errmsg(handle))) }
    }
}

final class Statement {
    private let database: OpaquePointer
    private let handle: OpaquePointer

    init(_ database: OpaquePointer, _ handle: OpaquePointer) {
        self.database = database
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
            case .text(let text): code = sqlite3_bind_text(handle, index, text, -1, transient)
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
        sqlite3_column_text(handle, index).map { String(cString: $0) }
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
