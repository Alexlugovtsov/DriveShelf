import AppKit
import ShelfCore
import SwiftUI

/// One project: its folders and files from any drives, with totals and where everything is.
struct ProjectView: View {
    @Environment(AppModel.self) private var model
    let project: Project
    @State private var items: [ProjectItem] = []
    @State private var loading = true
    @State private var notes = ""
    @State private var cost = ""
    @State private var finalFile: FileRecord?

    private var signature: String {
        "\(project.id)|\(model.projectsChanged)|" + model.drives.map { "\($0.id)|\($0.lastIndexed?.timeIntervalSince1970 ?? 0)" }.joined(separator: ",")
    }

    private var driveIDs: [String] { Array(Set(items.map(\.driveID))) }

    var body: some View {
        VStack(spacing: 0) {
            header
            Divider()
            List {
                ForEach(groups, id: \.driveID) { g in
                    Section {
                        ForEach(g.items) { ProjectItemRow(item: $0, all: items) }
                    } header: { driveHeader(g.driveID, g.items) }
                }
            }
            .listStyle(.inset)
            .overlay {
                if loading { ProgressView() }
                else if items.isEmpty {
                    ContentUnavailableView {
                        Label("Nothing in \(project.name) yet", systemImage: "square.stack")
                    } description: {
                        Text("Right-click a folder or file in All Folders, Browse by Drive or search results and choose Add to Project. Folders and files can be on different drives.")
                    } actions: {
                        Button("Open All Folders") { model.select(.allFolders) }
                    }
                }
            }
        }
        .task(id: signature) { await load() }
        .onAppear { notes = project.notes ?? ""; cost = project.cost ?? "" }
        .task(id: "\(project.finalDriveID ?? "")|\(project.finalPath ?? "")|\(signature)") {
            let catalog = model.catalog
            guard let d = project.finalDriveID, let p = project.finalPath else { finalFile = nil; return }
            finalFile = await Task.detached { try? catalog.fileInfo(driveID: d, path: p) }.value
        }
    }

    private var header: some View {
        // Totals count originals only; backups are copies of them.
        let bytes = items.filter { $0.backupOf == nil }.reduce(Int64(0)) { $0 + $1.bytes }
        let files = items.filter { $0.backupOf == nil }.reduce(0) { $0 + $1.files }
        let backupBytes = items.filter { $0.backupOf != nil }.reduce(Int64(0)) { $0 + $1.bytes }
        let online = driveIDs.filter { model.connected[$0] != nil }.count
        let missing = items.filter { !$0.found }.count
        let byID = Dictionary(uniqueKeysWithValues: items.map { ($0.id, $0) })
        let backups = items.compactMap { b in b.backupOf.flatMap { byID[$0] }.map { b.backupState(original: $0) } }
        let badBackups = backups.filter { $0 != .ok }.count
        let originals = items.filter { $0.backupOf == nil }
        let unprotected = originals.filter { o in !items.contains { $0.backupOf == o.id && $0.backupState(original: o) == .ok } }.count
        return VStack(alignment: .leading, spacing: 8) {
            HStack(alignment: .firstTextBaseline, spacing: 10) {
                Text(project.name).font(.title2.weight(.semibold)).lineLimit(1)
                Spacer()
                Menu {
                    Button("Rename…") { model.rename(project) }
                    Divider()
                    Button("Delete Project", role: .destructive) { model.delete(project) }
                } label: { Image(systemName: "ellipsis.circle") }
                .menuStyle(.borderlessButton).fixedSize()
                .help("Deleting a project leaves its folders and files on the drives")
            }
            HStack(spacing: 14) {
                stat("\(items.count)", items.count == 1 ? "item" : "items")
                stat(Fmt.bytes(bytes), "\(files.formatted()) files")
                if backupBytes > 0 { stat("+ \(Fmt.bytes(backupBytes))", "in backups") }
                stat("\(driveIDs.count)", driveIDs.count == 1 ? "drive" : "drives")
                stat("\(online) of \(driveIDs.count)", "connected")
                if !backups.isEmpty {
                    Label(badBackups == 0 ? "\(backups.count) backups OK" : "\(badBackups) of \(backups.count) backups need a look",
                          systemImage: badBackups == 0 ? "checkmark.shield" : "exclamationmark.shield")
                        .font(.caption).foregroundStyle(badBackups == 0 ? Color.green : Color.orange)
                        .help("A good backup sits on another drive and has the same size and number of files as its original")
                }
                if !backups.isEmpty, unprotected > 0 {
                    Text("\(unprotected) without a good backup").font(.caption).foregroundStyle(.secondary)
                        .help("Originals that have no backup on another drive with the same size and file count")
                }
                if missing > 0 {
                    Label("\(missing) not found", systemImage: "exclamationmark.triangle")
                        .font(.caption).foregroundStyle(.orange)
                        .help("Moved, renamed or deleted since it was added, or the drive was forgotten. Update the drive's index to check.")
                }
            }
            HStack(spacing: 10) {
                Image(systemName: "film").foregroundStyle(.secondary).help("Final file")
                finalRow
                Spacer(minLength: 12)
                Image(systemName: "banknote").foregroundStyle(.secondary).help("Cost")
                TextField("Cost (optional)", text: $cost)
                    .textFieldStyle(.roundedBorder).frame(width: 150)
                    .onSubmit { model.setCost(project, cost) }
                    .onChange(of: cost) { _, c in
                        Task { try? await Task.sleep(for: .milliseconds(600)); if c == cost, c != (project.cost ?? "") { model.setCost(project, c) } }
                    }
            }
            TextField("Notes", text: $notes, axis: .vertical)
                .textFieldStyle(.roundedBorder).lineLimit(1...3)
                .onSubmit { model.saveNotes(project, notes) }
                .onChange(of: notes) { _, n in
                    Task { try? await Task.sleep(for: .milliseconds(600)); if n == notes, n != (project.notes ?? "") { model.saveNotes(project, n) } }
                }
        }
        .padding(.horizontal, 16).padding(.vertical, 12)
    }

    /// The project's final file: where it is, whether that drive is connected; or a button to choose one.
    @ViewBuilder private var finalRow: some View {
        if let d = project.finalDriveID, let path = project.finalPath {
            let on = model.connected[d] != nil
            let name = path.split(separator: "/").last.map(String.init) ?? path
            HStack(spacing: 6) {
                Text(name).fontWeight(.medium).lineLimit(1).truncationMode(.middle)
                HStack(spacing: 4) {
                    Circle().fill(on ? Color.green : Color.gray).frame(width: 6, height: 6)
                    Text(model.driveName(d)).font(.caption.weight(.medium))
                }
                .padding(.horizontal, 7).padding(.vertical, 2).background(.quaternary, in: Capsule())
                if let f = finalFile { Text(Fmt.bytes(f.size)).font(.caption).monospacedDigit().foregroundStyle(.secondary) }
                else { Text("not in the catalog").font(.caption).foregroundStyle(.orange) }
                Menu {
                    Button("Show in Finder") { model.reveal(driveID: d, path: path) }.disabled(!on)
                    Button("Copy Path") {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString("\(model.driveName(d))/\(path)", forType: .string)
                    }
                    Divider()
                    Button("Choose Another…") { model.chooseFinal(project) }
                    Button("Clear") { model.setFinal(project, driveID: nil, path: nil) }
                } label: { Image(systemName: "ellipsis.circle") }
                .menuStyle(.borderlessButton).fixedSize()
            }
            .help("Final file: \(model.driveName(d))/\(path)")
        } else {
            Button("Set Final File…") { model.chooseFinal(project) }
                .help("Optional: the finished film or export. Or right-click any file and choose Set as Final File.")
        }
    }

    private func stat(_ value: String, _ label: String) -> some View {
        HStack(alignment: .firstTextBaseline, spacing: 4) {
            Text(value).font(.callout.weight(.medium)).monospacedDigit()
            Text(label).font(.caption).foregroundStyle(.secondary)
        }
    }

    /// Items grouped by drive: connected drives first, then by name.
    private var groups: [(driveID: String, items: [ProjectItem])] {
        Dictionary(grouping: items, by: \.driveID)
            .map { ($0.key, $0.value.sorted { $0.path.localizedStandardCompare($1.path) == .orderedAscending }) }
            .sorted {
                let a = model.connected[$0.0] != nil, b = model.connected[$1.0] != nil
                if a != b { return a }
                return model.driveName($0.0).localizedStandardCompare(model.driveName($1.0)) == .orderedAscending
            }
    }

    private func driveHeader(_ id: String, _ items: [ProjectItem]) -> some View {
        let on = model.connected[id] != nil
        let known = model.drives.contains { $0.id == id }
        return HStack(spacing: 6) {
            Circle().fill(on ? Color.green : Color.gray).frame(width: 7, height: 7)
            Text(known ? model.driveName(id) : "Forgotten drive").font(.headline)
            if !on { Text(known ? "offline" : "not in the catalog").font(.caption).foregroundStyle(.secondary) }
            Spacer()
            Text("\(items.count) · \(Fmt.bytes(items.reduce(0) { $0 + $1.bytes }))").font(.caption).foregroundStyle(.secondary)
        }
    }

    private func load() async {
        let catalog = model.catalog, id = project.id
        items = await Task.detached { (try? catalog.projectItems(id)) ?? [] }.value
        loading = false
    }
}

/// A project folder opens to its subfolders and files, read from the catalog, so it works offline too.
struct ProjectItemRow: View {
    @Environment(AppModel.self) private var model
    let item: ProjectItem
    let all: [ProjectItem]

    private var original: ProjectItem? { item.backupOf.flatMap { id in all.first { $0.id == id } } }
    private var backups: [ProjectItem] { all.filter { $0.backupOf == item.id } }
    @State private var open = false
    @State private var tree: FolderNode?

    private var drive: Drive? { model.drives.first { $0.id == item.driveID } }

    var body: some View {
        if item.isFolder, item.found, let drive {
            DisclosureGroup(isExpanded: $open) {
                if let tree {
                    FolderContents(drive: drive, path: item.path, subfolders: tree.children ?? [])
                } else if open {
                    ProgressView().controlSize(.small)
                        .task {
                            let catalog = model.catalog, id = item.driveID, p = item.path
                            tree = await Task.detached { try? catalog.folderTree(driveID: id, under: p) }.value
                        }
                }
            } label: { label.contextMenu { menu } }
            .onAppear {
                // For screenshots and testing: DRIVESHELF_OPEN_FOLDER="<drive>/<path>[;…]".
                let want = ProcessInfo.processInfo.environment["DRIVESHELF_OPEN_FOLDER"]?.split(separator: ";").map(String.init) ?? []
                if want.contains(drive.name + "/" + item.path) { open = true }
            }
        } else {
            label.padding(.leading, 18).contextMenu { menu }
        }
    }

    private var label: some View {
        HStack(spacing: 8) {
            Image(systemName: item.isFolder ? (item.path.isEmpty ? "externaldrive" : "folder") : "doc")
                .foregroundStyle(item.found ? Color.secondary : Color.orange)
            Text(item.path.isEmpty ? "Whole drive" : item.name).lineLimit(1).truncationMode(.middle)
            if !item.parent.isEmpty {
                Text(item.parent + "/").font(.caption).foregroundStyle(.tertiary).lineLimit(1).truncationMode(.head)
            }
            if !item.found {
                Text("not found").font(.caption).foregroundStyle(.orange)
            }
            backupBadge
            Spacer(minLength: 8)
            if item.isFolder, item.found {
                Text("\(item.files.formatted()) files").font(.caption).monospacedDigit().foregroundStyle(.tertiary)
            }
            if item.found {
                Text(Fmt.bytes(item.bytes)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                    .frame(minWidth: 64, alignment: .trailing)
            }
        }
        .help("\(model.driveName(item.driveID))/\(item.path)")
    }

    /// "Backup of X · OK" on a backup; "2 backups" or "No backup" on an original that has backups or could.
    @ViewBuilder private var backupBadge: some View {
        if let o = original {
            let st = item.backupState(original: o)
            let (text, color, why): (String, Color, String) = switch st {
            case .ok: ("Backup · OK", .green, "Same size and file count as \(o.path) on \(model.driveName(o.driveID))")
            case .differs: ("Backup · differs", .orange, "Size or file count differ from \(o.path) on \(model.driveName(o.driveID)): the backup may be incomplete or out of date")
            case .sameDrive: ("Backup on the same drive", .red, "Lies on \(model.driveName(o.driveID)) like its original: it does not protect against losing that drive")
            case .missing: ("Backup · not found", .orange, "The backup or its original is not in the catalog")
            }
            Label(text, systemImage: st == .ok ? "checkmark.shield" : "exclamationmark.shield")
                .font(.caption).foregroundStyle(color)
                .help("Backup of \(model.driveName(o.driveID))/\(o.path)\n\(why)")
        } else if !backups.isEmpty {
            let good = backups.filter { $0.backupState(original: item) == .ok }.count
            Label(good == backups.count ? "\(backups.count) backup\(backups.count == 1 ? "" : "s")" : "\(good) of \(backups.count) backups OK",
                  systemImage: "shield").font(.caption).foregroundStyle(good > 0 ? Color.secondary : Color.orange)
                .help(backups.map { "\(model.driveName($0.driveID))/\($0.path)" }.joined(separator: "\n"))
        }
    }

    @ViewBuilder private var menu: some View {
        Button("Show in Finder") { model.reveal(driveID: item.driveID, path: item.path) }
            .disabled(model.connected[item.driveID] == nil || !item.found)
        Button("Copy Path") {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString("\(model.driveName(item.driveID))/\(item.path)", forType: .string)
        }
        Divider()
        let candidates = all.filter { $0.id != item.id && $0.backupOf == nil && $0.isFolder == item.isFolder }
        if !candidates.isEmpty {
            Menu("Backup Of") {
                ForEach(candidates) { o in
                    Button("\(o.path.isEmpty ? "Whole drive" : o.name) — \(model.driveName(o.driveID))\(o.driveID == item.driveID ? " (same drive)" : "")") {
                        model.setBackup(item, of: o)
                    }
                }
            }
        }
        if item.backupOf != nil {
            Button("Make This the Original") { model.makeOriginal(item) }
            Button("Not a Backup") { model.setBackup(item, of: nil) }
        }
        if !item.isFolder, let p = model.project(item.projectID) {
            Button("Set as Final File") { model.setFinal(p, driveID: item.driveID, path: item.path) }
        }
        Divider()
        Button("Remove from Project") { model.remove(item) }
    }
}
