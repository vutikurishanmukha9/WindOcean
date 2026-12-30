import Foundation
@testable import Desktop
@testable import StorageCore
import XCTest

final class StorageTests: XCTestCase {
    func testTreemapSkipsEmptyTilesAndPreservesTheRemainder() {
        let empty = entry("empty", allocated: 0)
        let folder = entry("folder", allocated: 60)
        let bounds = CGRect(x: 0, y: 0, width: 200, height: 100)
        XCTAssertTrue(Treemap.layout(entries: [empty], indexed: 0, in: bounds).isEmpty)

        let tiles = Treemap.layout(entries: [empty, folder], indexed: 100, in: bounds)
        XCTAssertEqual(tiles.map(\.bytes), [60, 40])
        XCTAssertEqual(tiles.compactMap(\.entry).map(\.name), ["folder"])
        XCTAssertEqual(tiles.reduce(0) { $0 + $1.bounds.width * $1.bounds.height }, 20_000, accuracy: 0.001)

        func entry(_ name: String, allocated: Int64) -> IndexedEntry {
            IndexedEntry(path: "/" + name, parent: "/", name: name, directory: true,
                logical: allocated, allocated: allocated, modified: nil, hidden: false, system: false,
                owner: nil, component: nil, evidence: nil, identity: nil, hardlinked: false)
        }
    }

    func testLegacySnapshotSearchAllowsCaseInsensitiveFolderFilter() throws {
        let fixture = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let folder = fixture.appendingPathComponent("Projects", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: fixture) }
        try Data(repeating: 5, count: 8192).write(to: folder.appendingPathComponent("report.bin"))
        let indexFolder = fixture.appendingPathComponent("index", isDirectory: true)
        let index = try StorageIndex(folder: indexFolder)
        let scope = try MacStorage.describe(fixture)
        let scan = try index.scan(scope)
        let db = try Database(indexFolder.appendingPathComponent("storage.sqlite"))
        var query = FileQuery()
        query.location = scope.root.appendingPathComponent("projects").path

        try db.write("UPDATE scans SET caseSensitive = 1 WHERE id = ?", [.text(scan.id)])
        XCTAssertTrue(try index.search(scan.id, query).isEmpty)
        try db.write("UPDATE scans SET volume = NULL, caseSensitive = NULL WHERE id = ?", [.text(scan.id)])
        XCTAssertEqual(try index.search(scan.id, query).map(\.name), ["report.bin"])
    }

    func testRetentionRemovesComparisonsWhoseBaselineExpired() throws {
        let fixture = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let folder = fixture.appendingPathComponent("disk", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: fixture) }
        let index = try StorageIndex(folder: fixture.appendingPathComponent("index"))
        let scope = try MacStorage.describe(folder)
        let first = try index.scan(scope, keep: 2)
        let second = try index.scan(scope, keep: 2)
        XCTAssertEqual(try index.comparison(second.id)?.previousID, first.id)

        let latest = try index.scan(scope, keep: 2)
        XCTAssertEqual(try index.history(scope.root.path).map(\.id), [latest.id, second.id])
        XCTAssertNil(try index.comparison(second.id))
        XCTAssertEqual(try index.comparison(latest.id)?.previousID, second.id)
    }

    func testHardlinkAllocationHiddenFilteringAndSnapshotRename() throws {
        let fixture = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let folder = fixture.appendingPathComponent("disk", isDirectory: true)
        let hidden = folder.appendingPathComponent(".hidden", isDirectory: true)
        try FileManager.default.createDirectory(at: hidden, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: fixture) }
        let original = folder.appendingPathComponent("shared.bin")
        let alias = hidden.appendingPathComponent("alias.bin")
        let before = folder.appendingPathComponent("before.bin")
        let after = folder.appendingPathComponent("after.bin")
        try Data(repeating: 37, count: 65536).write(to: original)
        try FileManager.default.linkItem(at: original, to: alias)
        try Data(repeating: 19, count: 8192).write(to: before)
        try FileManager.default.createSymbolicLink(at: folder.appendingPathComponent("link"), withDestinationURL: hidden)
        let index = try StorageIndex(folder: fixture.appendingPathComponent("index"))
        let scope = try MacStorage.describe(folder)
        let first = try index.scan(scope)
        XCTAssertEqual(first.files, 3)
        XCTAssertEqual(first.skipped, 1)
        XCTAssertEqual(first.unreadable, 0)
        var query = FileQuery()
        query.ext = "bin"
        let files = try index.search(first.id, query)
        XCTAssertEqual(files.count, 3)
        XCTAssertEqual(files.reduce(0) { $0 + $1.allocated }, first.allocated)
        let shared = files.filter { ["shared.bin", "alias.bin"].contains($0.name) }
        XCTAssertEqual(shared.filter { $0.allocated == 0 }.count, 1)
        XCTAssertTrue(shared.allSatisfy { $0.logical == 65536 })
        query.mode = .hidden
        XCTAssertEqual(try index.search(first.id, query).map(\.name), ["alias.bin"])
        query.location = scope.root.appendingPathComponent(".hidden").path + "///"
        XCTAssertEqual(try index.search(first.id, query).map(\.name), ["alias.bin"])
        if try scope.root.resourceValues(forKeys: [.volumeSupportsCaseSensitiveNamesKey]).volumeSupportsCaseSensitiveNames == false {
            query.location = query.location.uppercased()
            XCTAssertEqual(try index.search(first.id, query).map(\.name), ["alias.bin"])
        }

        try FileManager.default.moveItem(at: before, to: after)
        let handle = try FileHandle(forWritingTo: after)
        try handle.write(contentsOf: Data(repeating: 92, count: 131072))
        try handle.close()
        let second = try index.scan(scope)
        let diff = try XCTUnwrap(index.comparison(second.id))
        XCTAssertNil(diff.reason)
        XCTAssertEqual(diff.allocated, second.allocated - first.allocated)
        XCTAssertEqual(diff.changes.map(\.kind), ["Renamed"])
        XCTAssertEqual(try index.history(scope.root.path).count, 2)
        let json = String(decoding: try index.report(second), as: UTF8.self)
        XCTAssertFalse(json.contains("after.bin"))

        try FileManager.default.removeItem(at: folder.appendingPathComponent("link"))
        let third = try index.scan(scope)
        XCTAssertNotNil(try index.comparison(third.id)?.reason)
        XCTAssertNil(try index.comparison(third.id)?.allocated)
    }

    func testUnicodeSearchAndLinkSetChanges() throws {
        let fixture = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        let disk = fixture.appendingPathComponent("disk", isDirectory: true)
        let folder = disk.appendingPathComponent("Équipe", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: fixture) }
        let original = folder.appendingPathComponent("ÉTUDE.bin")
        let alias = folder.appendingPathComponent("ancien.bin")
        try Data(repeating: 12, count: 8192).write(to: original)
        try FileManager.default.linkItem(at: original, to: alias)
        let index = try StorageIndex(folder: fixture.appendingPathComponent("index"))
        let scope = try MacStorage.describe(disk)
        let first = try index.scan(scope)
        var query = FileQuery()
        query.text = "e\u{301}tude"
        XCTAssertEqual(try index.search(first.id, query).count, 1)

        try FileManager.default.linkItem(at: original, to: folder.appendingPathComponent("0-new.bin"))
        let second = try index.scan(scope)
        let difference = try XCTUnwrap(index.comparison(second.id))
        if scope.volumeKey != nil {
            XCTAssertEqual(difference.changes.map(\.kind), ["Links changed"])
            XCTAssertEqual(difference.allocated, 0)
        }
    }

    func testSQLitePreservesEmbeddedNulsAndRejectsLinkedIndexes() throws {
        let fixture = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: fixture, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: fixture) }
        let filename = fixture.appendingPathComponent("fixture.sqlite")
        let statement = try Database(filename).prepare("SELECT ?")
        let value = "left\0right"
        try statement.bind([.text(value)])
        XCTAssertTrue(try statement.next())
        XCTAssertEqual(statement.text(0), value)

        let link = fixture.appendingPathComponent("linked.sqlite")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: filename)
        XCTAssertThrowsError(try Database(link))
    }
}
