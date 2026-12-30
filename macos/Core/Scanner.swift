import CryptoKit
import Darwin
import Foundation

public enum MacStorage {
    static let rules = "macos-2"
    private static let keys: Set<URLResourceKey> = [
        .volumeNameKey, .volumeUUIDStringKey, .volumeTotalCapacityKey, .volumeAvailableCapacityKey,
        .volumeIsLocalKey, .volumeLocalizedFormatDescriptionKey
    ]
    private static let unavailable = UInt32(SF_DATALESS | SF_FIRMLINK)

    public static func volumes() -> [URL] {
        let mounted = FileManager.default.mountedVolumeURLs(includingResourceValuesForKeys: Array(keys),
            options: .skipHiddenVolumes) ?? []
        return mounted.filter { (try? $0.resourceValues(forKeys: keys).volumeIsLocal) == true }
    }

    public static func describe(_ selection: URL) throws -> ScanScope {
        guard selection.isFileURL else { throw StorageFailure("Choose a folder on a local volume.") }
        let selected = selection.standardizedFileURL
        let dataRoot = URL(fileURLWithPath: "/System/Volumes/Data", isDirectory: true)
        let isStartupVolume = selected.path == "/" && FileManager.default.fileExists(atPath: dataRoot.path)
        // Start on the writable Data volume to avoid counting its aliases from the sealed system volume.
        let root = isStartupVolume ? dataRoot : selected.resolvingSymlinksInPath()
        let values = try root.resourceValues(forKeys: keys.union([.isVolumeKey, .volumeSupportsCaseSensitiveNamesKey]))
        guard values.volumeIsLocal == true else { throw StorageFailure("Choose a folder on a local volume.") }
        let info = try metadata(root.path)
        guard isDirectory(info), info.st_flags & UInt32(SF_DATALESS) == 0 else {
            throw StorageFailure("Choose an available local folder.")
        }
        let filesystem = values.volumeLocalizedFormatDescription ?? "Unknown filesystem"
        let display = isStartupVolume ? selected : root
        return ScanScope(root: display, scannedURL: root, volumeName: values.volumeName ?? display.lastPathComponent,
            volumeKey: values.volumeUUIDString, filesystem: filesystem,
            capacity: values.volumeTotalCapacity.map(Int64.init), available: values.volumeAvailableCapacity.map(Int64.init),
            wholeVolume: isStartupVolume || values.isVolume == true,
            sharedCapacity: isStartupVolume || filesystem.localizedCaseInsensitiveContains("APFS"),
            caseSensitive: values.volumeSupportsCaseSensitiveNames, device: info.st_dev)
    }

    static func walk(_ scope: ScanScope, excluding excluded: URL, countHardLink: (String) throws -> Bool,
        append: (IndexedEntry) throws -> Void, report: @Sendable (ScanProgress) -> Void) throws -> ScanCoverage {
        let sourceURL = scope.scannedURL.standardizedFileURL.resolvingSymlinksInPath()
        let source = sourceURL.path
        let sourceComponents = sourceURL.pathComponents
        let excludedPath = excluded.standardizedFileURL.resolvingSymlinksInPath().path
        let ownership = AppInventory()
        let coverage = ScanCoverage()
        let rootInfo = try metadata(source)
        let owner = ownership.owner(scope.root.path)
        var frames = [Folder(path: scope.root.path, physical: source, parent: "", name: scope.root.lastPathComponent,
            hidden: false, system: false, owner: owner)]
        var lastProgress = ContinuousClock.now
        let hiddenResources: [URLResourceKey] = [.isHiddenKey]
        let enumeration = FileManager.default.enumerator(at: sourceURL, includingPropertiesForKeys: hiddenResources,
            options: [], errorHandler: { url, error in
                 let path = displayPath(url)
                coverage.issue(path, error.localizedDescription)
                if path == scope.root.path {
                    coverage.rootFailed = true
                    return false
                }
                return true
            })
        guard let enumeration else { throw StorageFailure("The selected folder is unreadable.") }
        while let url = enumeration.nextObject() as? URL {
            try Task.checkCancellation()
            let level = enumeration.level
            while frames.count > max(1, level) { try finishFolder() }
            let parentURL = url.deletingLastPathComponent().standardizedFileURL
            guard level == frames.count, let parent = frames.last,
                  parent.physical == parentURL.path || parent.physical == parentURL.resolvingSymlinksInPath().path else {
                throw StorageFailure("The folder hierarchy changed during the scan.")
            }
            let name = url.lastPathComponent
            let physical = child(parent.physical, name)
            let path = child(parent.path, name)
            let info: stat
            do { info = try metadata(physical) }
            catch {
                coverage.issue(path, error.localizedDescription)
                enumeration.skipDescendants()
                continue
            }
            if physical == excludedPath || (scope.root.path == "/" && path == excludedPath) {
                coverage.skip(path, "Windocean index")
                enumeration.skipDescendants()
                continue
            }
            if info.st_dev != rootInfo.st_dev || info.st_flags & unavailable != 0 ||
                (info.st_mode & mode_t(S_IFMT)) == mode_t(S_IFLNK) {
                coverage.skip(path, "Linked, offline, or on another volume")
                enumeration.skipDescendants()
                continue
            }
            let finderInvisible = (try? url.resourceValues(forKeys: Set(hiddenResources)).isHidden) == true
            let hidden = parent.hidden || name.hasPrefix(".") || finderInvisible || info.st_flags & UInt32(UF_HIDDEN) != 0
            let system = parent.system || path == "/System" || info.st_flags & UInt32(SF_RESTRICTED) != 0
            if isDirectory(info) {
                let match = ownership.exact(path) ?? parent.owner ?? ownership.developer(name)
                frames.append(Folder(path: path, physical: physical, parent: parent.path, name: name,
                    hidden: hidden, system: system, owner: match))
            } else if (info.st_mode & mode_t(S_IFMT)) == mode_t(S_IFREG) {
                let identity = "\(info.st_ino):\(info.st_birthtimespec.tv_sec):\(info.st_birthtimespec.tv_nsec)"
                let hardlinked = info.st_nlink > 1
                let logical = max(0, info.st_size)
                let counted = hardlinked ? try countHardLink(identity) : true
                let countedBlocks = counted ? max(0, info.st_blocks) : 0
                let (allocated, overflow) = countedBlocks.multipliedReportingOverflow(by: 512)
                guard !overflow else { throw StorageFailure("File allocation exceeds the supported size.") }
                let modified = Date(timeIntervalSince1970: Double(info.st_mtimespec.tv_sec) + Double(info.st_mtimespec.tv_nsec) / 1e9)
                let match = hardlinked ? nil : ownership.exact(path) ?? parent.owner
                try append(IndexedEntry(path: path, parent: parent.path, name: name, directory: false, logical: logical,
                    allocated: allocated, modified: modified, hidden: hidden, system: system, owner: match?.name,
                    component: match?.component, evidence: hardlinked ? "Multiple hard links share this allocation." : match?.evidence,
                    identity: identity, hardlinked: hardlinked))
                frames[frames.count - 1].logical = try addingBytes(parent.logical, logical)
                frames[frames.count - 1].allocated = try addingBytes(parent.allocated, allocated)
                coverage.files += 1
                coverage.allocated = try addingBytes(coverage.allocated, allocated)
            }
            if lastProgress.duration(to: .now) >= .milliseconds(300) {
                report(ScanProgress(files: coverage.files, allocated: coverage.allocated))
                lastProgress = .now
            }
        }
        if coverage.rootFailed {
            throw StorageFailure("The selected folder could not be enumerated.")
        }
        while !frames.isEmpty { try finishFolder() }
        return coverage

        func child(_ parent: String, _ name: String) -> String {
            (parent == "/" ? parent : parent + "/") + name
        }

        func displayPath(_ url: URL) -> String {
            let components = url.standardizedFileURL.resolvingSymlinksInPath().pathComponents
            guard components.starts(with: sourceComponents) else { return url.path }
            return components.dropFirst(sourceComponents.count).reduce(scope.root.path, child)
        }

        func finishFolder() throws {
            let folder = frames.removeLast()
            try append(IndexedEntry(path: folder.path, parent: folder.parent, name: folder.name, directory: true,
                logical: folder.logical, allocated: folder.allocated, modified: nil, hidden: folder.hidden, system: folder.system,
                owner: folder.owner?.name, component: folder.owner?.component, evidence: folder.owner?.evidence,
                identity: nil, hardlinked: false))
            if !frames.isEmpty {
                let index = frames.count - 1
                frames[index].logical = try addingBytes(frames[index].logical, folder.logical)
                frames[index].allocated = try addingBytes(frames[index].allocated, folder.allocated)
            }
            coverage.folders += 1
        }
    }

    static func metadata(_ path: String) throws -> stat {
        var info = stat()
        guard lstat(path, &info) == 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        return info
    }

    private static func isDirectory(_ info: stat) -> Bool { (info.st_mode & mode_t(S_IFMT)) == mode_t(S_IFDIR) }

    private static func addingBytes(_ current: Int64, _ added: Int64) throws -> Int64 {
        let (sum, overflow) = current.addingReportingOverflow(added)
        guard !overflow else { throw StorageFailure("The storage total exceeds the supported size.") }
        return sum
    }

    private struct Folder {
        let path: String
        let physical: String
        let parent: String
        let name: String
        let hidden: Bool
        let system: Bool
        let owner: AppEvidence?
        var logical: Int64 = 0
        var allocated: Int64 = 0
    }
}

final class ScanCoverage {
    var rootFailed = false
    var allocated: Int64 = 0
    var files: Int64 = 0
    var folders: Int64 = 0
    var unreadable: Int64 = 0
    var skipped: Int64 = 0
    var issues: [ScanIssue] = []
    private var skipDigest = [UInt8](repeating: 0, count: 32)
    var signature: String { "v2:\(skipped):" + skipDigest.map { String(format: "%02x", $0) }.joined() }

    func issue(_ path: String, _ reason: String) {
        unreadable += 1
        if unreadable <= 150 { issues.append(ScanIssue(path: path, reason: reason)) }
        remember(path, "Unreadable")
    }

    func skip(_ path: String, _ reason: String) {
        skipped += 1
        if skipped <= 50 { issues.append(ScanIssue(path: path, reason: reason)) }
        remember(path, reason)
    }

    private func remember(_ path: String, _ reason: String) {
        let digest = Array(SHA256.hash(data: Data((path + "\0" + reason).utf8)))
        var carry = 0
        for index in skipDigest.indices.reversed() {
            let sum = Int(skipDigest[index]) + Int(digest[index]) + carry
            skipDigest[index] = UInt8(truncatingIfNeeded: sum)
            carry = sum >> 8
        }
    }
}

private struct AppEvidence {
    let name: String?
    let component: String
    let evidence: String
}

private struct AppInventory {
    private var paths: [String: AppEvidence] = [:]

    init() {
        let home = FileManager.default.homeDirectoryForCurrentUser
        let directories = [URL(fileURLWithPath: "/Applications"), URL(fileURLWithPath: "/System/Applications"),
            home.appendingPathComponent("Applications")]
        let libraries = [home.appendingPathComponent("Library"), URL(fileURLWithPath: "/Library")]
        let components = [
            ("Application Support", "User data"), ("Caches", "Cache"), ("Containers", "Container"),
            ("Logs", "Logs"), ("Saved Application State", "Saved state")
        ]
        for directory in directories {
            let bundles = (try? FileManager.default.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? []
            for app in bundles where app.pathExtension.caseInsensitiveCompare("app") == .orderedSame {
                guard let info = try? MacStorage.metadata(app.path),
                    (info.st_mode & mode_t(S_IFMT)) == mode_t(S_IFDIR), info.st_flags & UInt32(SF_DATALESS) == 0,
                    let bundleID = Bundle(url: app)?.bundleIdentifier,
                    !bundleID.isEmpty, bundleID != ".", bundleID != "..",
                    !bundleID.contains("/"), !bundleID.contains("\\"),
                    bundleID == bundleID.trimmingCharacters(in: .whitespacesAndNewlines) else { continue }
                let label = "\(app.deletingPathExtension().lastPathComponent) (\(bundleID))"
                add(app.path, label, "Installation", "High · Bundle ID \(bundleID) at \(app.path)")
                for library in libraries {
                    for (folder, component) in components {
                        let suffix = folder == "Saved Application State" ? ".savedState" : ""
                        let location = library.appendingPathComponent(folder).appendingPathComponent(bundleID + suffix).path
                        add(location, label, component, "Medium · Bundle ID matches \(location)")
                    }
                    let preferences = library.appendingPathComponent("Preferences/\(bundleID).plist").path
                    add(preferences, label, "Preferences", "Medium · Bundle ID matches \(preferences)")
                }
            }
        }
        let developer = [("Library/Developer/Xcode/DerivedData", "Xcode DerivedData"),
            ("Library/Developer/CoreSimulator", "Apple simulators"), (".npm", "npm cache"),
            ("Library/Caches/pip", "pip cache"), (".gradle", "Gradle"), (".m2/repository", "Maven"),
            (".cargo/registry", "Cargo"), (".nuget/packages", "NuGet"),
            ("Library/Containers/com.docker.docker", "Docker Desktop")]
        for (location, label) in developer {
            let path = home.appendingPathComponent(location).path
            if let existing = paths[path] {
                paths[path] = AppEvidence(name: existing.name, component: "Developer data",
                    evidence: "\(existing.evidence) · \(label)")
            } else {
                paths[path] = AppEvidence(name: nil, component: "Developer data", evidence: "Known path · \(label)")
            }
        }
    }

    func exact(_ path: String) -> AppEvidence? { paths[path] }

    func owner(_ path: String) -> AppEvidence? {
        var candidate = path
        while candidate != "/" && !candidate.isEmpty {
            if let match = exact(candidate) { return match }
            candidate = (candidate as NSString).deletingLastPathComponent
        }
        return nil
    }

    func developer(_ name: String) -> AppEvidence? {
        guard ["node_modules", ".venv", ".git", ".build"].contains(name) else { return nil }
        return AppEvidence(name: nil, component: "Developer data", evidence: "Known directory name · \(name)")
    }

    private mutating func add(_ path: String, _ owner: String, _ component: String, _ evidence: String) {
        if let previous = paths[path], previous.name != owner {
            paths[path] = AppEvidence(name: nil, component: "Shared", evidence: "Multiple apps claim this path")
        } else {
            paths[path] = AppEvidence(name: owner, component: component, evidence: evidence)
        }
    }
}
