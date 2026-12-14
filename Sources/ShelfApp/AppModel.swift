import AppKit
import Observation
import ShelfCore
import SwiftUI
import DiskArbitration

enum DriveSort: String, CaseIterable, Identifiable {
    case name, free, fill, capacity, lastSeen
    var id: String { rawValue }
    var title: String {
        switch self {
        case .name: "Name"; case .free: "Free Space"; case .fill: "Fullness"
        case .capacity: "Capacity"; case .lastSeen: "Last Seen"
        }
    }
}

enum SidebarItem: Hashable {
    case all, connected, offline, attention, duplicates, browse, allFolders
    case group(String)
    case enclosure(String)
    case card(String), copyFolder
    case project(Int64)
}

extension SidebarItem {
    var isCopy: Bool { if case .card = self { return true }; return self == .copyFolder }
}

@MainActor @Observable
final class Job: Identifiable {
    enum State { case waiting, running, done, failed, cancelled }
    let id = UUID()
    var title: String
    var detail: String
    var fraction: Double?
    /// Live speed and time left, e.g. "182 MB/s · 4 min left"; nil when not measured.
    var speed: String?
    var state: State = .waiting
    var task: Task<Void, Never>?
    init(title: String, detail: String) { self.title = title; self.detail = detail }
    var isActive: Bool { state == .waiting || state == .running }
}

@MainActor @Observable
final class AppModel {
    let catalog: Catalog
    let lock = ResourceLock()

    var drives: [Drive] = []
    var connected: [String: VolumeInfo] = [:]   // drive id -> mounted volume (This Mac included)
    private var thisMacIndexed = false
    var thisMac: VolumeInfo? { connected.values.first(where: \.isThisMac) }
    var cards: [VolumeInfo] = []
    var selection: String?
    var sidebar: SidebarItem = .all
    var jobs: [Job] = []
    var searchText = "" { didSet { runSearch() } }
    var searchResults: [FileRecord] = []
    var duplicateBytes: Int64 = 0
    /// The copy screen is shown inside the main window instead of the shelf.
    var copying = false
    private var previousSidebar: SidebarItem?
    /// Source the New Copy sheet opens with; nil means "choose a folder".
    var copySource: VolumeInfo?
    var errorMessage: String?
    var projects: [Project] = []
    /// The name prompt for a new project or a rename; shown as an alert by MainView.
    var naming: NamingRequest?

    struct NamingRequest: Identifiable {
        let id = UUID()
        var projectID: Int64?                 // nil = new project
        var name: String
        var add: [ProjectTarget] = []         // added to a new project once it exists
    }

    /// A drive counts as stale when it was not indexed for this many days.
    let staleDays = 30

    init() {
        do { catalog = try Catalog() } catch { fatalError("Cannot open catalog: \(error)") }
        let nc = NSWorkspace.shared.notificationCenter
        for name in [NSWorkspace.didMountNotification, NSWorkspace.didUnmountNotification, NSWorkspace.didRenameVolumeNotification] {
            nc.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                Task { @MainActor in self?.refresh() }
            }
        }
        reloadProjects()
        refresh()
        // For screenshots and testing: open a section at launch.
        switch ProcessInfo.processInfo.environment["DRIVESHELF_SECTION"] {
        case "browse": sidebar = .browse
        case "allFolders": sidebar = .allFolders
        case "project": if let p = projects.first { sidebar = .project(p.id) }
        case "copy": newCopy(from: nil)
        default: break
        }
    }

    // MARK: Drives

    func refresh() {
        let catalog = catalog
        Task {
            let vols = await Task.detached { Volumes.mounted() }.value
            var map: [String: VolumeInfo] = [:]
            var cards: [VolumeInfo] = []
            for v in vols {
                if v.isCard { cards.append(v); continue }
                map[v.id] = v
                try? catalog.driveSeen(v)
            }
            // This Mac is always there; its copied-to folders are re-indexed once per launch.
            if let mac = Volumes.thisMac() {
                map[mac.id] = mac
                try? catalog.driveSeen(mac)
                if !self.thisMacIndexed, !((try? catalog.localFolders(driveID: mac.id)) ?? []).isEmpty {
                    self.thisMacIndexed = true
                    self.index(volume: mac)
                }
            }
            self.connected = map
            self.cards = cards
            if case .card(let id) = self.sidebar, !cards.contains(where: { $0.id == id }) { self.closeCopy() }
            self.reloadDrives()
        }
    }

    func reloadDrives() {
        drives = (try? catalog.drives()) ?? []
        reloadProjects()
        duplicateBytes = (try? catalog.duplicateBytes()) ?? 0
        if let s = selection, !drives.contains(where: { $0.id == s }) { selection = nil }
        if selection == nil { selection = visibleDrives.first?.id }
    }

    func isConnected(_ d: Drive) -> Bool { connected[d.id] != nil || isCard(d) }
    func isCard(_ d: Drive) -> Bool { isCard(d.id) }
    func isCard(_ id: String) -> Bool { cards.contains { $0.id == id } }
    func volume(_ id: String) -> VolumeInfo? { connected[id] ?? cards.first { $0.id == id } }

    /// Inserted cards shown on the shelf; they are sources and are never stored in the catalog.
    var cardDrives: [Drive] {
        cards.map { Drive(id: $0.id, name: $0.name, model: $0.model, bus: $0.bus, filesystem: $0.filesystem,
                          capacity: $0.capacity, free: $0.free, lastSeen: Date()) }
    }

    func isStale(_ d: Drive) -> Bool {
        if Volumes.isThisMac(d.id) { return false }   // re-indexed at every launch
        guard let t = d.lastIndexed else { return true }
        return Date().timeIntervalSince(t) > Double(staleDays) * 86400
    }

    func needsAttention(_ d: Drive) -> Bool { d.health != .ok || d.fill > 0.95 }

    var groups: [String] { Array(Set(drives.compactMap(\.group))).sorted() }

    var enclosures: [(id: String, name: String, count: Int)] {
        var seen: [String: (String, Int)] = [:]
        for d in drives { if let e = d.enclosure { seen[e] = (d.enclosureName ?? "USB enclosure", (seen[e]?.1 ?? 0) + 1) } }
        return seen.filter { $0.value.1 > 1 }.map { ($0.key, $0.value.0, $0.value.1) }.sorted { $0.name < $1.name }
    }

    var visibleDrives: [Drive] {
        let list: [Drive]
        switch sidebar {
        case .all: list = drives + cardDrives
        case .connected: list = drives.filter(isConnected) + cardDrives
        case .offline: list = drives.filter { !isConnected($0) }
        case .attention: list = drives.filter(needsAttention)
        case .group(let g): list = drives.filter { $0.group == g }
        case .enclosure(let e): list = drives.filter { $0.enclosure == e }
        case .duplicates, .browse, .allFolders, .card, .copyFolder, .project: list = drives + cardDrives
        }
        let byName: (Drive, Drive) -> Bool = { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
        switch sort {
        case .name: return list.sorted(by: byName)
        case .free: return list.sorted { $0.free != $1.free ? $0.free > $1.free : byName($0, $1) }
        case .fill: return list.sorted { $0.fill != $1.fill ? $0.fill > $1.fill : byName($0, $1) }
        case .capacity: return list.sorted { $0.capacity != $1.capacity ? $0.capacity > $1.capacity : byName($0, $1) }
        case .lastSeen:
            return list.sorted {
                let a = isConnected($0), b = isConnected($1)
                if a != b { return a }
                let x = $0.lastSeen ?? .distantPast, y = $1.lastSeen ?? .distantPast
                return x != y ? x > y : byName($0, $1)
            }
        }
    }

    var sort: DriveSort = DriveSort(rawValue: UserDefaults.standard.string(forKey: "driveSort") ?? "") ?? .name {
        didSet { UserDefaults.standard.set(sort.rawValue, forKey: "driveSort") }
    }

    var selectedDrive: Drive? { (drives + cardDrives).first { $0.id == selection } }

    func save(_ d: Drive) {
        try? catalog.update(driveID: d.id, group: d.group?.isEmpty == true ? nil : d.group, color: d.color, notes: d.notes)
        reloadDrives()
    }

    func forget(_ d: Drive) {
        try? catalog.forget(driveID: d.id)
        reloadDrives()
    }

    func reveal(_ d: Drive) {
        if let v = volume(d.id) { NSWorkspace.shared.activateFileViewerSelecting([v.url]) }
    }

    func reveal(_ d: Drive, path: String) {
        guard let v = connected[d.id] else { return }
        NSWorkspace.shared.activateFileViewerSelecting([v.url.appendingPathComponent(path)])
    }

    func reveal(_ f: FileRecord) {
        guard let v = connected[f.driveID] else { return }
        NSWorkspace.shared.activateFileViewerSelecting([v.url.appendingPathComponent(f.path)])
    }

    func eject(_ url: URL) {
        if thisMac?.url == url { return }
        do { try NSWorkspace.shared.unmountAndEjectDevice(at: url) }
        catch { errorMessage = "Could not eject \(url.lastPathComponent): \(error.localizedDescription)" }
    }

    func eject(_ d: Drive) { if let v = volume(d.id) { eject(v.url) } }

    /// Unmounts only this volume: the disk stays attached and powered, other partitions stay mounted,
    /// and it can be mounted again from Disk Utility without replugging.
    func unmount(_ url: URL) {
        if thisMac?.url == url { return }
        guard let session = DASessionCreate(kCFAllocatorDefault),
              let disk = DADiskCreateFromVolumePath(kCFAllocatorDefault, session, url as CFURL) else {
            errorMessage = "Could not unmount \(url.lastPathComponent)."; return
        }
        DASessionSetDispatchQueue(session, .main)
        let ctx = Unmanaged.passRetained(UnmountContext(model: self, name: url.lastPathComponent, session: session)).toOpaque()
        DADiskUnmount(disk, DADiskUnmountOptions(kDADiskUnmountOptionDefault), { _, dissenter, ctx in
            let c = Unmanaged<UnmountContext>.fromOpaque(ctx!).takeRetainedValue()
            guard let dissenter else { return }
            let status = DADissenterGetStatus(dissenter)
            let why = (DADissenterGetStatusString(dissenter) as String?) ?? String(format: "error 0x%x", status)
            MainActor.assumeIsolated { c.model.errorMessage = "Could not unmount \(c.name): \(why)" }
        }, ctx)
    }

    func unmount(_ d: Drive) { if let v = volume(d.id) { unmount(v.url) } }

    func ejectAll(unmountOnly: Bool = false) {
        let busy = jobs.contains { $0.isActive }
        if busy { errorMessage = "Wait for running jobs to finish before ejecting."; return }
        for u in connected.values.filter({ !$0.isThisMac }).map(\.url) + cards.map(\.url) { unmountOnly ? unmount(u) : eject(u) }
    }

    /// Opens the copy screen inside the main window; the sidebar shows the card (or "Copy a Folder…") as selected.
    func newCopy(from card: VolumeInfo?) {
        if sidebar.isCopy { previousSidebar = previousSidebar ?? .connected } else { previousSidebar = sidebar }
        copySource = card
        copying = true
        if let card, !isCard(card.id) {
            previousSidebar = nil          // a shelf drive: stay where we are in the sidebar
        } else {
            sidebar = card.map { .card($0.id) } ?? .copyFolder
        }
        if let card { selection = card.id }
    }

    func closeCopy() {
        copying = false
        if sidebar.isCopy { sidebar = previousSidebar ?? .all }
    }

    /// Sidebar clicks: a card or "Copy a Folder…" opens the copy screen, anything else closes it.
    func select(_ item: SidebarItem) {
        switch item {
        case .card(let id): if let c = cards.first(where: { $0.id == id }) { newCopy(from: c) }
        case .copyFolder: newCopy(from: nil)
        default: sidebar = item; copying = false
        }
    }

    // MARK: Projects

    func reloadProjects() {
        projects = (try? catalog.projects()) ?? []
        if case .project(let id) = sidebar, !projects.contains(where: { $0.id == id }) { sidebar = .allFolders }
    }

    func project(_ id: Int64) -> Project? { projects.first { $0.id == id } }

    /// Asks for a name, then creates the project (and adds `items` to it).
    func newProject(adding items: [ProjectTarget] = []) {
        let names = Set(items.map { $0.path.split(separator: "/").last.map(String.init) ?? driveName($0.driveID) })
        naming = NamingRequest(projectID: nil, name: names.count == 1 ? names.first! : "", add: items)
    }

    func rename(_ p: Project) { naming = NamingRequest(projectID: p.id, name: p.name) }

    func finishNaming(_ r: NamingRequest) {
        naming = nil
        let name = r.name.trimmingCharacters(in: .whitespaces)
        guard !name.isEmpty else { return }
        if let id = r.projectID {
            try? catalog.renameProject(id, to: name)
            reloadProjects()
            return
        }
        guard let id = try? catalog.createProject(name: name) else { return }
        for a in r.add { _ = try? catalog.addToProject(id, driveID: a.driveID, path: a.path, isFolder: a.isFolder) }
        reloadProjects()
        projectsChanged += 1
        select(.project(id))
    }

    func add(_ targets: [ProjectTarget], to p: Project) {
        var skipped: [String] = []
        do {
            for t in targets where try !catalog.addToProject(p.id, driveID: t.driveID, path: t.path, isFolder: t.isFolder) {
                skipped.append(t.path.isEmpty ? driveName(t.driveID) : t.path)
            }
        } catch { errorMessage = "Could not add to \(p.name): \(error)" }
        if !skipped.isEmpty {
            errorMessage = skipped.count == 1 ? "\(skipped[0]) is already in \(p.name)."
                : "\(skipped.count) of \(targets.count) were already in \(p.name): \(skipped.prefix(3).joined(separator: ", "))\(skipped.count > 3 ? "…" : "")."
        }
        reloadProjects()
        projectsChanged += 1
    }

    func setBackup(_ item: ProjectItem, of original: ProjectItem?) {
        try? catalog.setBackup(itemID: item.id, of: original?.id)
        projectsChanged += 1
    }

    func makeOriginal(_ item: ProjectItem) {
        try? catalog.makeOriginal(itemID: item.id)
        projectsChanged += 1
    }

    func setCost(_ p: Project, _ cost: String) {
        try? catalog.setCost(p.id, cost)
        reloadProjects()
    }

    func setFinal(_ p: Project, driveID: String?, path: String?) {
        try? catalog.setFinal(p.id, driveID: driveID, path: path)
        reloadProjects()
    }

    /// Picks the final file in an open panel; it has to be on a drive DriveShelf knows.
    func chooseFinal(_ p: Project) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true; panel.canChooseDirectories = false; panel.allowsMultipleSelection = false
        panel.message = "Choose the final file of \(p.name)"
        if let v = connected.values.first { panel.directoryURL = v.url }
        guard panel.runModal() == .OK, let url = panel.url?.standardizedFileURL else { return }
        let match = connected.values
            .filter { url.path.hasPrefix($0.url.standardizedFileURL.path.hasSuffix("/") ? $0.url.standardizedFileURL.path : $0.url.standardizedFileURL.path + "/") }
            .max { $0.url.path.count < $1.url.path.count }
        guard let v = match else {
            errorMessage = "\(url.lastPathComponent) is not on an external drive in the catalog. Choose a file on one of your drives."
            return
        }
        var root = v.url.standardizedFileURL.path
        if !root.hasSuffix("/") { root += "/" }
        setFinal(p, driveID: v.id, path: String(url.path.dropFirst(root.count)))
    }

    func remove(_ item: ProjectItem) {
        try? catalog.removeFromProject(itemID: item.id)
        reloadProjects()
        projectsChanged += 1
    }

    func delete(_ p: Project) {
        try? catalog.deleteProject(p.id)
        reloadProjects()
    }

    func saveNotes(_ p: Project, _ notes: String) {
        try? catalog.updateProject(p.id, notes: notes.isEmpty ? nil : notes, color: p.color)
        reloadProjects()
    }

    /// Bumped whenever project items change, so open project views reload.
    var projectsChanged = 0

    func reveal(driveID: String, path: String) {
        guard let v = connected[driveID] else { return }
        NSWorkspace.shared.activateFileViewerSelecting([path.isEmpty ? v.url : v.url.appendingPathComponent(path)])
    }

    // MARK: Search

    private func runSearch() {
        let q = searchText
        searchResults = (try? catalog.search(q)) ?? []
    }

    func driveName(_ id: String) -> String { drives.first { $0.id == id }?.name ?? "Unknown drive" }

    // MARK: This Mac

    /// Adds a folder from the home folder to This Mac's index and indexes it.
    func addThisMacFolder() {
        guard let mac = thisMac else { return }
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true; panel.canChooseFiles = false; panel.allowsMultipleSelection = true
        panel.directoryURL = mac.url.appendingPathComponent("Movies"); panel.prompt = "Index"
        guard panel.runModal() == .OK else { return }
        let home = mac.url.standardizedFileURL.path
        let rels = panel.urls.map(\.standardizedFileURL.path).filter { $0.hasPrefix(home + "/") }.map { String($0.dropFirst(home.count + 1)) }
        if rels.count < panel.urls.count { errorMessage = "Only folders inside your home folder can be indexed on This Mac." }
        try? catalog.addLocalFolders(driveID: mac.id, rels)
        index(volume: mac)
    }

    func removeThisMacFolder(_ path: String) {
        guard let mac = thisMac else { return }
        try? catalog.removeLocalFolder(driveID: mac.id, path)
        index(volume: mac)
    }

    // MARK: Jobs

    private func run(_ job: Job, keys: Set<String>, _ work: @escaping @Sendable (Job) async throws -> String) {
        jobs.insert(job, at: 0)
        let lock = lock
        job.task = Task {
            await lock.acquire(keys)
            if Task.isCancelled { await lock.release(keys); job.state = .cancelled; return }
            job.state = .running
            do {
                job.detail = try await work(job)
                job.speed = nil
                job.state = .done
                job.fraction = 1
            } catch is CancellationError {
                job.speed = nil
                job.state = .cancelled; job.detail = "Cancelled"
            } catch {
                job.speed = nil
                job.state = .failed; job.detail = "\(error)"
            }
            await lock.release(keys)
            reloadDrives()
        }
    }

    func cancel(_ job: Job) { job.task?.cancel() }

    func clearFinished() { jobs.removeAll { !$0.isActive } }

    func index(_ d: Drive) {
        guard let v = connected[d.id] else { return }
        index(volume: v)
    }

    func index(volume v: VolumeInfo) {
        if jobs.contains(where: { $0.isActive && $0.title == "Index · \(v.name)" }) { return }
        let job = Job(title: "Index · \(v.name)", detail: waitingDetail(for: [v]))
        let catalog = catalog
        run(job, keys: ResourceLock.keys(for: [v])) { job in
            let r = try await Task.detached {
                try Indexer(catalog: catalog).index(volume: v) { p in
                    Task { @MainActor in job.detail = "\(p.files.formatted()) files · \(Fmt.bytes(p.bytes))" }
                }
            }.value
            return "\(r.files.formatted()) files · \(Fmt.bytes(r.bytes))"
        }
    }

    private func waitingDetail(for vols: [VolumeInfo]) -> String {
        let shared = vols.compactMap(\.enclosureID)
        let busy = connected.values.contains { v in v.enclosureID.map(shared.contains) ?? false }
        return busy ? "Waiting: drives in one enclosure run one at a time" : "Queued"
    }

    struct CopyRequest {
        var source: URL
        var sourceName: String
        var sourceVolume: VolumeInfo?
        var destinations: [VolumeInfo]
        var items: [CopyEngine.CopyItem]   // already placed in their folders
        var verify: Bool
        var indexAfter: Bool
        var ejectSource: Bool
    }

    func startCopy(_ r: CopyRequest) {
        let roots = r.destinations.map(\.url)
        let names = r.destinations.map(\.name).joined(separator: " + ")
        let job = Job(title: "Copy · \(r.sourceName) → \(names)", detail: "Queued")
        var vols = r.destinations
        if let s = r.sourceVolume { vols.append(s) }
        var e = CopyEngine(); e.verify = r.verify
        let engine = e
        run(job, keys: ResourceLock.keys(for: vols)) { job in
            let report = try await engine.run(items: r.items, roots: roots) { p in
                Task { @MainActor in
                    guard job.state == .running else { return }
                    job.fraction = p.fraction
                    let phase = p.phase == .verifying ? "Verifying" : "Copying"
                    job.speed = Fmt.speed(p.bytesPerSecond, left: p.secondsLeft)
                    job.detail = "\(phase) · \(p.filesDone)/\(p.filesTotal) files · \(p.currentFile)"
                }
            }
            let speed = report.seconds > 0 ? Double(report.bytes) / report.seconds : 0
            if !report.ok {
                let first = report.failures.first.map { "\($0.relativePath): \($0.reason)" } ?? ""
                throw CopyError(message: "\(report.failures.count) problem(s). \(first)")
            }
            await MainActor.run {
                // Folders written on This Mac join its index.
                if let mac = self.thisMac {
                    let home = mac.url.standardizedFileURL.path
                    for v in r.destinations where v.isThisMac {
                        let base = String(v.url.standardizedFileURL.path.dropFirst(home.count)).trimmingCharacters(in: CharacterSet(charactersIn: "/"))
                        try? self.catalog.addLocalFolders(driveID: mac.id, CopyEngine.topFolders(of: r.items, under: base))
                    }
                }
                if r.indexAfter { for v in r.destinations { self.index(volume: self.connected[v.id] ?? v) } }
                if r.ejectSource, let s = r.sourceVolume { self.eject(s.url) }
            }
            let verified = r.verify ? "verified on \(roots.count) drive(s)" : "not verified"
            return "\(report.files.count) files · \(Fmt.bytes(report.bytes)) · \(Fmt.bytes(Int64(speed)))/s · \(verified)"
        }
    }
}

/// A folder or file to put in a project.
struct ProjectTarget: Hashable {
    var driveID: String
    var path: String
    var isFolder: Bool
}

struct CopyError: Error, CustomStringConvertible { let message: String; var description: String { message } }

enum Fmt {
    static func bytes(_ b: Int64) -> String { ByteCountFormatter.string(fromByteCount: b, countStyle: .file) }
    /// "182 MB/s · 4 min left"; nil while the speed is unknown.
    static func speed(_ bytesPerSecond: Double, left: Double?) -> String? {
        guard bytesPerSecond > 0 else { return nil }
        var s = "\(bytes(Int64(bytesPerSecond)))/s"
        if let left { s += " · \(duration(left)) left" }
        return s
    }
    static func duration(_ seconds: Double) -> String {
        if seconds < 60 { return "<1 min" }
        let f = DateComponentsFormatter()
        f.allowedUnits = seconds < 3600 ? [.minute] : [.hour, .minute]
        f.unitsStyle = .abbreviated
        return f.string(from: seconds) ?? ""
    }
    static func ago(_ d: Date?) -> String {
        guard let d else { return "never" }
        if Date().timeIntervalSince(d) < 60 { return "just now" }
        let f = RelativeDateTimeFormatter(); f.unitsStyle = .full
        return f.localizedString(for: d, relativeTo: Date())
    }
}

enum LabelColor: String, CaseIterable, Identifiable {
    case blue, green, orange, purple, red, teal, yellow, gray
    var id: String { rawValue }
    var color: Color {
        switch self {
        case .blue: .blue; case .green: .green; case .orange: .orange; case .purple: .purple
        case .red: .red; case .teal: .teal; case .yellow: .yellow; case .gray: .gray
        }
    }
    static func of(_ d: Drive) -> Color { LabelColor(rawValue: d.color ?? "")?.color ?? .gray }
}

private final class UnmountContext {
    let model: AppModel; let name: String; let session: DASession
    init(model: AppModel, name: String, session: DASession) { self.model = model; self.name = name; self.session = session }
}
