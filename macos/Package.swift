// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "WindoceanMac",
    platforms: [.macOS(.v14)],
    products: [.executable(name: "WindoceanMac", targets: ["Desktop"])],
    targets: [
        .systemLibrary(name: "CSQLite", path: "SQLite"),
        .target(name: "StorageCore", dependencies: ["CSQLite"], path: "Core"),
        .executableTarget(name: "Desktop", dependencies: ["StorageCore"], path: "Desktop"),
        .testTarget(name: "StorageTests", dependencies: ["StorageCore", "Desktop"], path: "Tests")
    ]
)
