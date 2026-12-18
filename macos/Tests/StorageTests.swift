import Foundation
import StorageCore
import XCTest

final class StorageTests: XCTestCase {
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
}
