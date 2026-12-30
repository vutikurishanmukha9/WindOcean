import AppKit
import Charts
import StorageCore
import SwiftUI

@main
struct WindoceanApp: App {
    var body: some Scene {
        WindowGroup("Windocean Clean") { Dashboard() }
            .defaultSize(width: 1130, height: 780)
        Settings { StorageSettings() }
    }
}

private struct StorageSettings: View {
    @AppStorage("snapshotRetention") private var retention = 30

    var body: some View {
        Form {
            Picker("Completed snapshots per scope", selection: $retention) {
                ForEach([5, 15, 30], id: \.self) { count in Text(count.formatted()).tag(count) }
            }
            Text("Retention applies after the next scan of that drive or folder.").foregroundStyle(.secondary)
        }
        .padding(20)
        .frame(width: 390)
    }
}

private enum Screen: String, CaseIterable, Identifiable {
    case overview = "Overview", files = "Files and folders", applications = "Applications",
         timeline = "Timeline", coverage = "Coverage"
    var id: Self { self }
    var symbol: String {
        switch self {
        case .overview: "chart.pie"
        case .files: "folder"
        case .applications: "square.grid.2x2"
        case .timeline: "clock"
        case .coverage: "list.bullet.clipboard"
        }
    }
}

private struct Dashboard: View {
    @StateObject private var storage = StorageController()
    @State private var screen: Screen? = .overview
    @State private var application: String?
    @State private var snapshot: String?
    @State private var minimumMiB = 0
    @State private var useDateFilter = false
    @State private var before = Date.now

    var body: some View {
        NavigationSplitView {
            List(Screen.allCases, selection: $screen) { item in
                Label(item.rawValue, systemImage: item.symbol).tag(item)
            }
            .navigationSplitViewColumnWidth(min: 165, ideal: 185)
        } detail: {
            VStack(alignment: .leading, spacing: 16) {
                VStack(alignment: .leading, spacing: 4) {
                    Text(screen?.rawValue ?? "Overview").font(.largeTitle.bold())
                    Text(storage.scope?.root.path ?? "Storage metadata stays on this Mac.")
                        .foregroundStyle(.secondary).textSelection(.enabled)
                }
                content
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                Divider()
                HStack {
                    Text(storage.status).foregroundStyle(.secondary)
                    Spacer()
                    if storage.running { ProgressView().controlSize(.small) }
                }
                .accessibilityElement(children: .combine)
            }
            .padding(20)
            .frame(minWidth: 660, minHeight: 500)
            .toolbar {
                ToolbarItemGroup {
                    Menu("Volumes") {
                        ForEach(storage.volumes, id: \.self) { volume in
                            Button(volume.path == "/" ? "Startup volume" : volume.lastPathComponent) {
                                Task { await storage.select(volume) }
                            }
                        }
                    }
                    .disabled(storage.running || storage.volumes.isEmpty)
                    Button("Choose folder", systemImage: "folder") { storage.chooseFolder() }.disabled(storage.running)
                    if storage.running {
                        Button("Cancel", systemImage: "stop.circle") { storage.cancel() }
                    } else {
                        Button("Scan", systemImage: "play.fill") { Task { await storage.runScan() } }
                            .disabled(storage.scope == nil)
                            .keyboardShortcut("r", modifiers: [.command, .shift])
                    }
                    Button("Export report", systemImage: "square.and.arrow.up") { storage.exportReport() }
                        .disabled(storage.summary == nil || storage.running)
                }
            }
        }
        .task { await storage.start() }
        .onReceive(NSWorkspace.shared.notificationCenter.publisher(for: NSWorkspace.didMountNotification)) { _ in
            storage.refreshVolumes()
        }
        .onReceive(NSWorkspace.shared.notificationCenter.publisher(for: NSWorkspace.didUnmountNotification)) { _ in
            storage.refreshVolumes()
        }
        .onChange(of: storage.summary?.id) { _, id in
            snapshot = id
            application = storage.applications.first?.id
        }
    }

    @ViewBuilder private var content: some View {
        switch screen ?? .overview {
        case .overview: overview
        case .files: files
        case .applications: applications
        case .timeline: timeline
        case .coverage: coverage
        }
    }

    private var overview: some View {
        VStack(alignment: .leading, spacing: 14) {
            let summary = storage.summary
            let used = (summary?.total ?? storage.scope?.capacity).flatMap { capacity in
                (summary?.available ?? storage.scope?.available).map { max(0, capacity - $0) }
            }
            HStack(alignment: .top, spacing: 10) {
                metric("Volume used", used.map(size) ?? "—", storage.scope?.sharedCapacity == true ? "APFS container context" : "Reported by macOS")
                metric("Indexed allocation", summary.map { size($0.allocated) } ?? "—",
                    summary.map { "\($0.files.formatted()) files" } ?? "Complete a scan")
                metric("Unexplained usage", unexplained(summary, used).map(size) ?? "—",
                    summary?.sharedCapacity == true ? "APFS physical sharing" : "Whole-volume scope")
                metric("Observed growth", storage.latestGrowth.map(signedSize) ?? "—", "Comparable scans")
            }
            GroupBox("Largest items in this scope") {
                if storage.tiles.isEmpty {
                    ContentUnavailableView("No indexed allocation", systemImage: "internaldrive",
                        description: Text("Scan a folder or volume to see where it uses space."))
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    Treemap(entries: storage.tiles, indexed: summary?.allocated ?? 0) { entry in
                        screen = .files
                        Task {
                            if let entry, entry.directory { await storage.browse(entry.path) }
                            else if let root = summary?.root { await storage.browse(root, select: entry?.id) }
                        }
                    }
                    .padding(.top, 8)
                    .frame(minHeight: 190)
                }
            }
            Text("APFS clones, snapshots, and shared extents can make indexed allocation differ from physical usage.")
                .foregroundStyle(.secondary)
        }
    }

    private func unexplained(_ summary: ScanSummary?, _ used: Int64?) -> Int64? {
        guard let summary, let used, summary.wholeVolume, !summary.sharedCapacity, used >= summary.allocated else { return nil }
        return used - summary.allocated
    }

    private func metric(_ title: String, _ value: String, _ hint: String) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title).foregroundStyle(.secondary)
            Text(value).font(.title2.weight(.semibold)).monospacedDigit()
            Text(hint).font(.caption).foregroundStyle(.secondary)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(12)
        .background(.quaternary, in: RoundedRectangle(cornerRadius: 8))
        .accessibilityElement(children: .combine)
    }

    private var files: some View {
        VStack(alignment: .leading, spacing: 9) {
            HStack {
                Button("Up", systemImage: "arrow.up") { Task { await storage.goUp() } }
                    .disabled(storage.folder == nil || storage.folder == storage.scope?.root.path)
                Button("Scope root") {
                    if let root = storage.scope?.root.path { Task { await storage.browse(root) } }
                }.disabled(storage.scope == nil)
                Button("Open folder") {
                    if let entry = storage.selectedEntry, entry.directory { Task { await storage.browse(entry.path) } }
                }.disabled(storage.selectedEntry?.directory != true)
                Button("Reveal in Finder") {
                    if let entry = storage.selectedEntry { storage.reveal(entry) }
                }.disabled(storage.selectedEntry == nil)
                Text(storage.folder ?? "Filtered results").lineLimit(1).truncationMode(.middle).foregroundStyle(.secondary)
            }
            HStack {
                TextField("Name or path", text: $storage.query.text)
                Picker("View", selection: $storage.query.mode) { ForEach(FileMode.allCases) { Text($0.rawValue).tag($0) } }
                    .frame(maxWidth: 180)
                    .onChange(of: storage.query.mode) { _, _ in applyFilters() }
                Button("Apply filters", action: applyFilters)
            }
            HStack {
                TextField("Extension", text: $storage.query.ext).frame(width: 75)
                TextField("Owner", text: $storage.query.owner).frame(minWidth: 75)
                TextField("Folder path", text: $storage.query.location).frame(minWidth: 75)
                TextField("Minimum MiB", value: $minimumMiB, format: .number)
                    .frame(width: 90).accessibilityLabel("Minimum MiB")
                Toggle("Before", isOn: $useDateFilter)
                DatePicker("Modified before", selection: $before, displayedComponents: .date)
                    .labelsHidden().disabled(!useDateFilter)
            }
            Table(storage.rows, selection: $storage.selection) {
                TableColumn("Name") { row in
                    Label(row.name, systemImage: row.directory ? "folder" : "doc").help(row.path)
                }
                TableColumn("Allocated") { Text(size($0.allocated)) }.width(min: 86, ideal: 102)
                TableColumn("Logical") { Text(size($0.logical)) }.width(min: 76, ideal: 90)
                TableColumn("Owner") { Text($0.owner ?? "—") }
                TableColumn("Path", value: \.path)
            }
            HStack {
                Button("Previous") { Task { await storage.page(-1) } }.disabled(storage.offset == 0)
                Button("Next") { Task { await storage.page(1) } }.disabled(!storage.hasMore)
                if !storage.rows.isEmpty {
                    Text("Showing \(storage.offset + 1)–\(storage.offset + Int64(storage.rows.count))").foregroundStyle(.secondary)
                }
            }
        }
        .onSubmit(applyFilters)
    }

    private func applyFilters() {
        storage.query.minimum = Int64(clamping: max(0, min(minimumMiB, Int.max / 1048576))) * 1048576
        storage.query.modifiedBefore = useDateFilter ? Calendar.current.startOfDay(for: before) : nil
        Task { await storage.search() }
    }

    private var applications: some View {
        VStack(alignment: .leading, spacing: 10) {
            Table(storage.applications, selection: $application) {
                TableColumn("Application", value: \.owner)
                TableColumn("Allocated") { Text(size($0.allocated)) }.width(min: 100, ideal: 130)
                TableColumn("Logical") { Text(size($0.logical)) }.width(min: 100, ideal: 130)
            }
            Text("Largest measured contributions").font(.headline)
            Table(storage.appEntries) {
                TableColumn("Path", value: \.path)
                TableColumn("Component") { Text($0.component ?? "—") }
                TableColumn("Allocated") { Text(size($0.allocated)) }.width(min: 90, ideal: 105)
                TableColumn("Evidence") { Text($0.evidence ?? "—") }
            }
        }
        .task(id: application) { await storage.inspectApplication(application) }
    }

    private var timeline: some View {
        VStack(alignment: .leading, spacing: 10) {
            Chart(storage.history) { scan in
                PointMark(x: .value("Scan", scan.finished), y: .value("Indexed bytes", scan.allocated))
                    .symbolSize(44)
                    .accessibilityLabel(Text(scan.finished.formatted()))
                    .accessibilityValue(Text(size(scan.allocated)))
            }
            .chartYAxis {
                AxisMarks { value in
                    AxisGridLine()
                    AxisValueLabel { if let bytes = value.as(Int64.self) { Text(size(bytes)) } }
                }
            }
            .frame(height: 110)
            Table(storage.history, selection: $snapshot) {
                TableColumn("Completed") { Text($0.finished.formatted()) }
                TableColumn("Indexed") { Text(size($0.allocated)) }
                TableColumn("Unreadable") { Text($0.unreadable.formatted()) }
                TableColumn("Skipped") { Text($0.skipped.formatted()) }
            }
            .frame(minHeight: 95)
            let comparison = storage.comparison
            Text(comparison?.reason ?? comparison?.allocated.map {
                "\(signedSize($0)) change in indexed allocation. Up to 200 observed changes."
            } ?? "Complete two comparable scans of this scope to see changes.").foregroundStyle(.secondary)
            Table(Array((comparison?.changes ?? []).enumerated()).map(ChangeRow.init)) {
                TableColumn("Change") { Text($0.change.kind) }
                TableColumn("Previous path") { Text($0.change.previousPath ?? "—") }
                TableColumn("Current path") { Text($0.change.currentPath ?? "—") }
                TableColumn("Allocation Δ") { Text(signedSize($0.change.allocated)) }
            }
        }
        .task(id: snapshot) { await storage.inspectSnapshot(snapshot) }
    }

    private var coverage: some View {
        VStack(alignment: .leading, spacing: 10) {
            if let summary = storage.summary {
                Text("\(summary.unreadable.formatted()) unreadable · \(summary.skipped.formatted()) skipped · \(summary.rules)")
                    .font(.headline)
            }
            Text("Scans use your macOS permissions. To review access, open System Settings → Privacy & Security → Full Disk Access.")
                .foregroundStyle(.secondary)
            Table(Array(storage.issues.enumerated()).map(IssueRow.init)) {
                TableColumn("Path") { Text($0.issue.path) }
                TableColumn("Reason") { Text($0.issue.reason) }
            }
        }
    }

    private struct ChangeRow: Identifiable {
        let id: Int
        let change: SnapshotChange
        init(_ pair: (offset: Int, element: SnapshotChange)) { (id, change) = pair }
    }

    private struct IssueRow: Identifiable {
        let id: Int
        let issue: ScanIssue
        init(_ pair: (offset: Int, element: ScanIssue)) { (id, issue) = pair }
    }
}
