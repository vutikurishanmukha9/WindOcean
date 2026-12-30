import AppKit
import Combine
import Foundation
import StorageCore

@MainActor
final class StorageController: ObservableObject {
    @Published private(set) var scope: ScanScope?
    @Published private(set) var volumes: [URL] = []
    @Published private(set) var history: [ScanSummary] = []
    @Published private(set) var issues: [ScanIssue] = []
    @Published private(set) var applications: [ApplicationFootprint] = []
    @Published private(set) var tiles: [IndexedEntry] = []
    @Published private(set) var rows: [IndexedEntry] = []
    @Published private(set) var appEntries: [IndexedEntry] = []
    @Published private(set) var comparison: SnapshotComparison?
    @Published private(set) var latestGrowth: Int64?
    @Published private(set) var folder: String?
    @Published private(set) var running = false
    @Published private(set) var status = "Choose a volume or folder, then select Scan."
    @Published private(set) var hasMore = false
    @Published private(set) var offset: Int64 = 0
    @Published var selection: IndexedEntry.ID?
    @Published var query = FileQuery()

    private var index: StorageIndex?
    private var scan: Task<(ScanSummary, ScanScope), Error>?
    private var scopeRequest = UUID()
    private var fileRequest = UUID()
    private var appRequest = UUID()
    private var comparisonRequest = UUID()
    var summary: ScanSummary? { history.first }
    var selectedEntry: IndexedEntry? { rows.first { $0.id == selection } }

    func start() async {
        guard index == nil else { return }
        do {
            let initial = try await Task.detached {
                let support = try FileManager.default.url(for: .applicationSupportDirectory, in: .userDomainMask,
                    appropriateFor: nil, create: true).appendingPathComponent("Windocean Clean", isDirectory: true)
                return (try StorageIndex(folder: support), MacStorage.volumes())
            }.value
            index = initial.0
            volumes = initial.1
            await select(FileManager.default.homeDirectoryForCurrentUser)
        } catch { status = error.localizedDescription }
    }

    func refreshVolumes() {
        volumes = MacStorage.volumes()
    }

    func chooseFolder() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        panel.directoryURL = scope?.root
        panel.prompt = "Choose folder"
        if panel.runModal() == .OK, let url = panel.url {
            Task { await select(url) }
        }
    }

    func select(_ url: URL) async {
        guard !running else { return }
        scopeRequest = UUID()
        let request = scopeRequest
        do {
            let selected = try await Task.detached { try MacStorage.describe(url) }.value
            guard scopeRequest == request else { return }
            try await reload(selected, request: request)
            if scopeRequest == request {
                status = summary == nil ? "Run a scan to see how this scope uses storage." : "Showing the latest completed scan."
            }
        } catch { if scopeRequest == request { status = error.localizedDescription } }
    }

    func runScan() async {
        guard let index, let root = scope?.root, !running else { return }
        scopeRequest = UUID()
        let request = scopeRequest
        running = true
        status = "Starting scan…"
        let savedRetention = UserDefaults.standard.integer(forKey: "snapshotRetention")
        let keep = Int64([5, 15, 30].contains(savedRetention) ? savedRetention : 30)
        let notify: @Sendable (ScanProgress) -> Void = { [weak self] progress in
            Task { @MainActor [weak self] in
                guard let self, self.running, self.scopeRequest == request, self.scan?.isCancelled == false else { return }
                self.status = "Scanning · \(progress.files.formatted()) files · \(size(progress.allocated)) indexed"
            }
        }
        let task = Task.detached {
            let verified = try MacStorage.describe(root)
            return (try index.scan(verified, keep: keep, progress: notify), verified)
        }
        scan = task
        defer { scan = nil; running = false }
        do {
            let (summary, verified) = try await task.value
            scan = nil
            try await reload(verified, request: request)
            status = "Scan complete · \(summary.files.formatted()) files · \(summary.unreadable.formatted()) unreadable"
        } catch is CancellationError {
            status = "Scan cancelled. The last completed scan is still available."
        } catch { status = error.localizedDescription }
    }

    func cancel() {
        scan?.cancel()
        status = "Cancelling scan…"
    }

    private func reload(_ scope: ScanScope, request: UUID) async throws {
        guard let index else { return }
        let data = try await Task.detached {
            let history = try index.history(scope.root.path)
            guard let current = history.first else {
                return (history, [IndexedEntry](), [ApplicationFootprint](), [ScanIssue](), nil as SnapshotComparison?)
            }
            return (history, try index.entries(current.id, folder: current.root, limit: 24),
                try index.applications(current.id), try index.issues(current.id), try index.comparison(current.id))
        }.value
        guard scopeRequest == request else { return }
        self.scope = scope
        history = data.0
        tiles = data.1.filter { $0.allocated > 0 }
        applications = data.2
        issues = data.3
        comparison = data.4
        latestGrowth = data.4?.allocated
        appEntries = []
        await browse(scope.root.path)
    }

    func browse(_ path: String, select: IndexedEntry.ID? = nil) async {
        folder = path
        offset = 0
        await loadFiles(select: select)
    }

    func search() async {
        folder = nil
        offset = 0
        await loadFiles()
    }

    func page(_ direction: Int64) async {
        offset = max(0, offset + direction * 200)
        await loadFiles()
    }

    func goUp() async {
        guard let folder, folder != scope?.root.path else { return }
        await browse((folder as NSString).deletingLastPathComponent)
    }

    private func loadFiles(select: IndexedEntry.ID? = nil) async {
        fileRequest = UUID()
        let request = fileRequest
        guard let index, let id = summary?.id else {
            rows = []
            hasMore = false
            return
        }
        let currentFolder = folder
        let query = query
        let offset = offset
        do {
            let matches = try await Task.detached {
                if let currentFolder { return try index.entries(id, folder: currentFolder, offset: offset) }
                return try index.search(id, query, offset: offset)
            }.value
            guard fileRequest == request else { return }
            rows = Array(matches.prefix(200))
            hasMore = matches.count > 200
            selection = select
        } catch { if fileRequest == request { status = error.localizedDescription } }
    }

    func inspectApplication(_ owner: String?) async {
        appRequest = UUID()
        let request = appRequest
        appEntries = []
        guard let index, let id = summary?.id, let owner else { return }
        do {
            let entries = try await Task.detached { try index.applicationEntries(id, owner: owner) }.value
            if appRequest == request { appEntries = entries }
        } catch { if appRequest == request { status = error.localizedDescription } }
    }

    func inspectSnapshot(_ id: String?) async {
        comparisonRequest = UUID()
        let request = comparisonRequest
        comparison = nil
        guard let index, let id else { return }
        do {
            let result = try await Task.detached { try index.comparison(id) }.value
            if comparisonRequest == request { comparison = result }
        } catch { if comparisonRequest == request { status = error.localizedDescription } }
    }

    func reveal(_ entry: IndexedEntry) {
        let url = URL(fileURLWithPath: entry.path)
        if let scope, scope.root.path == "/", scope.scannedURL.path != "/",
           !FileManager.default.fileExists(atPath: url.path) {
            NSWorkspace.shared.activateFileViewerSelecting([scope.scannedURL.appendingPathComponent(String(entry.path.dropFirst()))])
            return
        }
        NSWorkspace.shared.activateFileViewerSelecting([url])
    }

    func exportReport() {
        guard let index, let summary else { return }
        let panel = NSSavePanel()
        panel.nameFieldStringValue = "Windocean-storage-report.json"
        panel.message = "The report omits file and folder paths and includes names or identifiers of applications attributed to indexed storage."
        if panel.runModal() == .OK, let url = panel.url {
            Task {
                do {
                    try await Task.detached { try index.report(summary).write(to: url, options: .atomic) }.value
                    status = "Storage report saved."
                } catch { status = error.localizedDescription }
            }
        }
    }
}

func size(_ bytes: Int64) -> String {
    ByteCountFormatter.string(fromByteCount: bytes, countStyle: .binary)
}

func signedSize(_ bytes: Int64) -> String {
    (bytes > 0 ? "+" : "") + size(bytes)
}
