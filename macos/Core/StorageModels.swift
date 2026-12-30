import Foundation

public struct ScanScope: Sendable, Hashable {
    public let root: URL
    public let scannedURL: URL
    public let volumeName: String
    public let volumeKey: String?
    public let filesystem: String
    public let capacity: Int64?
    public let available: Int64?
    public let wholeVolume: Bool
    public let sharedCapacity: Bool
    let caseSensitive: Bool?
    let device: Int32
}

public struct IndexedEntry: Codable, Sendable, Identifiable, Hashable {
    public var id: String { path }
    public let path: String
    public let parent: String
    public let name: String
    public let directory: Bool
    public let logical: Int64
    public let allocated: Int64
    public let modified: Date?
    public let hidden: Bool
    public let system: Bool
    public let owner: String?
    public let component: String?
    public let evidence: String?
    let identity: String?
    let hardlinked: Bool
}

public struct ScanSummary: Codable, Sendable, Identifiable {
    public let id: String
    public let root: String
    public let finished: Date
    public let allocated: Int64
    public let files: Int64
    public let folders: Int64
    public let unreadable: Int64
    public let skipped: Int64
    public let total: Int64?
    public let available: Int64?
    public let wholeVolume: Bool
    public let sharedCapacity: Bool
    public let rules: String
}

public struct ScanIssue: Codable, Sendable, Hashable {
    public let path: String
    public let reason: String
}

public struct ApplicationFootprint: Codable, Sendable, Identifiable {
    public var id: String { owner }
    public let owner: String
    public let logical: Int64
    public let allocated: Int64
}

public struct ScanProgress: Sendable {
    public let files: Int64
    public let allocated: Int64
}

public struct SnapshotChange: Codable, Sendable, Hashable {
    public let kind: String
    public let previousPath: String?
    public let currentPath: String?
    public let allocated: Int64
    public let owner: String?
}

public struct SnapshotComparison: Codable, Sendable {
    public let previousID: String
    public let reason: String?
    public let allocated: Int64?
    public let changes: [SnapshotChange]
}

public enum FileMode: String, CaseIterable, Identifiable, Sendable {
    case files = "All files", hidden = "Hidden", system = "System", developer = "Developer data"
    public var id: Self { self }
}

public struct FileQuery: Sendable {
    public var text = ""
    public var ext = ""
    public var owner = ""
    public var location = ""
    public var minimum: Int64 = 0
    public var modifiedBefore: Date?
    public var mode: FileMode = .files
    public init() {}
}

struct StorageFailure: LocalizedError {
    let errorDescription: String?
    init(_ message: String) { errorDescription = message }
}
