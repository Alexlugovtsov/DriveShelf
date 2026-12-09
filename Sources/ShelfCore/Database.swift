import Foundation
import SQLite3

public enum SQLValue: Sendable, Equatable {
    case int(Int64), double(Double), text(String), null

    public init(_ s: String?) { self = s.map { .text($0) } ?? .null }
    public init(_ i: Int64?) { self = i.map { .int($0) } ?? .null }
    public init(_ i: Int?) { self = i.map { .int(Int64($0)) } ?? .null }
    public init(_ d: Double?) { self = d.map { .double($0) } ?? .null }
}

public struct Row: Sendable {
    let values: [String: SQLValue]
    public func text(_ k: String) -> String? { if case .text(let s) = values[k] { return s }; return nil }
    public func int(_ k: String) -> Int64? {
        switch values[k] { case .int(let i): return i; case .double(let d): return Int64(d); default: return nil }
    }
    public func double(_ k: String) -> Double? {
        switch values[k] { case .double(let d): return d; case .int(let i): return Double(i); default: return nil }
    }
}

public struct DatabaseError: Error, CustomStringConvertible {
    public let description: String
}

private let SQLITE_TRANSIENT = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

/// Thin thread-safe wrapper around one SQLite connection.
public final class Database: @unchecked Sendable {
    private var db: OpaquePointer?
    private let lock = NSRecursiveLock()

    public init(path: String) throws {
        let flags = SQLITE_OPEN_CREATE | SQLITE_OPEN_READWRITE | SQLITE_OPEN_FULLMUTEX
        guard sqlite3_open_v2(path, &db, flags, nil) == SQLITE_OK else {
            throw DatabaseError(description: "Cannot open database at \(path)")
        }
        sqlite3_busy_timeout(db, 10_000)
        try execute("pragma journal_mode=wal")
        try execute("pragma foreign_keys=on")
    }

    deinit { sqlite3_close_v2(db) }

    private func error() -> DatabaseError { DatabaseError(description: String(cString: sqlite3_errmsg(db))) }

    private func prepare(_ sql: String, _ args: [SQLValue]) throws -> OpaquePointer {
        var stmt: OpaquePointer?
        guard sqlite3_prepare_v2(db, sql, -1, &stmt, nil) == SQLITE_OK, let stmt else { throw error() }
        for (i, a) in args.enumerated() {
            let idx = Int32(i + 1)
            switch a {
            case .int(let v): sqlite3_bind_int64(stmt, idx, v)
            case .double(let v): sqlite3_bind_double(stmt, idx, v)
            case .text(let v): sqlite3_bind_text(stmt, idx, v, -1, SQLITE_TRANSIENT)
            case .null: sqlite3_bind_null(stmt, idx)
            }
        }
        return stmt
    }

    public func execute(_ sql: String, _ args: [SQLValue] = []) throws {
        lock.lock(); defer { lock.unlock() }
        let stmt = try prepare(sql, args)
        defer { sqlite3_finalize(stmt) }
        var rc = sqlite3_step(stmt)
        while rc == SQLITE_ROW { rc = sqlite3_step(stmt) }
        guard rc == SQLITE_DONE else { throw error() }
    }

    /// Runs several statements separated by semicolons, without arguments.
    public func executeScript(_ sql: String) throws {
        lock.lock(); defer { lock.unlock() }
        guard sqlite3_exec(db, sql, nil, nil, nil) == SQLITE_OK else { throw error() }
    }

    public func query(_ sql: String, _ args: [SQLValue] = []) throws -> [Row] {
        lock.lock(); defer { lock.unlock() }
        let stmt = try prepare(sql, args)
        defer { sqlite3_finalize(stmt) }
        var rows: [Row] = []
        let n = sqlite3_column_count(stmt)
        var rc = sqlite3_step(stmt)
        while rc == SQLITE_ROW {
            var v: [String: SQLValue] = [:]
            for c in 0..<n {
                let name = String(cString: sqlite3_column_name(stmt, c))
                switch sqlite3_column_type(stmt, c) {
                case SQLITE_INTEGER: v[name] = .int(sqlite3_column_int64(stmt, c))
                case SQLITE_FLOAT: v[name] = .double(sqlite3_column_double(stmt, c))
                case SQLITE_TEXT: v[name] = .text(String(cString: sqlite3_column_text(stmt, c)))
                default: v[name] = .null
                }
            }
            rows.append(Row(values: v))
            rc = sqlite3_step(stmt)
        }
        guard rc == SQLITE_DONE else { throw error() }
        return rows
    }

    public func transaction<T>(_ body: () throws -> T) throws -> T {
        lock.lock(); defer { lock.unlock() }
        try execute("begin immediate")
        do {
            let r = try body()
            try execute("commit")
            return r
        } catch {
            try? execute("rollback")
            throw error
        }
    }
}
