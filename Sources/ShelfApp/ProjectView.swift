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
                        ForEach(g.items) { ProjectItemRow(item: $0) }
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
        .onAppear { notes = project.notes ?? "" }
    }

    private var header: some View {
        let bytes = items.reduce(Int64(0)) { $0 + $1.bytes }
        let files = items.reduce(0) { $0 + $1.files }
        let online = driveIDs.filter { model.connected[$0] != nil }.count
        let missing = items.filter { !$0.found }.count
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
                stat("\(driveIDs.count)", driveIDs.count == 1 ? "drive" : "drives")
                stat("\(online) of \(driveIDs.count)", "connected")
                if missing > 0 {
                    Label("\(missing) not found", systemImage: "exclamationmark.triangle")
                        .font(.caption).foregroundStyle(.orange)
                        .help("Moved, renamed or deleted since it was added, or the drive was forgotten. Update the drive's index to check.")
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

    @ViewBuilder private var menu: some View {
        Button("Show in Finder") { model.reveal(driveID: item.driveID, path: item.path) }
            .disabled(model.connected[item.driveID] == nil || !item.found)
        Button("Copy Path") {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString("\(model.driveName(item.driveID))/\(item.path)", forType: .string)
        }
        Divider()
        Button("Remove from Project") { model.remove(item) }
    }
}
