import AppKit
import ShelfCore
import SwiftUI

/// Every drive's project folders in one list, as if they were all on one drive: grouped by year,
/// sorted by name, so the same folder on two drives sits on two neighbouring rows.
struct AllFoldersView: View {
    @Environment(AppModel.self) private var model
    @State private var entries: [Entry] = []
    @State private var loading = true
    @State private var filter = ""
    @State private var duplicatesOnly = false
    @State private var newestFirst = true
    @State private var selected: Set<String> = []

    struct Entry: Identifiable {
        var id: String { drive.id + "/" + node.path }
        let drive: Drive
        let node: FolderNode
        let year: Int?
        var copies = 1          // drives holding a folder with this name
        var identical = true    // all copies have the same size and file count
    }

    private var signature: String {
        model.drives.map { "\($0.id)|\($0.lastIndexed?.timeIntervalSince1970 ?? 0)" }.sorted().joined(separator: ",")
    }

    private var visible: [Entry] {
        let q = filter.trimmingCharacters(in: .whitespaces)
        return entries.filter {
            (!duplicatesOnly || $0.copies > 1) &&
            (q.isEmpty || $0.node.name.localizedCaseInsensitiveContains(q) || $0.drive.name.localizedCaseInsensitiveContains(q))
        }
    }

    private var sections: [(year: Int?, entries: [Entry])] {
        let groups = Dictionary(grouping: visible, by: \.year)
        let years = groups.keys.sorted { a, b in
            switch (a, b) {
            case (nil, _): return false
            case (_, nil): return true
            case let (x?, y?): return newestFirst ? x > y : x < y
            }
        }
        return years.map { ($0, groups[$0]!) }
    }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Text(loading ? "Reading the catalog…" : "\(visible.count.formatted()) folders")
                    .font(.headline)
                if !chosen.isEmpty {
                    Text("\(chosen.count) selected · \(Fmt.bytes(chosen.reduce(0) { $0 + $1.node.bytes }))")
                        .font(.callout).foregroundStyle(.secondary)
                    AddToProjectMenu(targets: targets(chosen), title: "Add to Project")
                        .fixedSize()
                        .help("Shift-click or ⌘-click folders to select several")
                    Button("Deselect") { selected = [] }.buttonStyle(.link)
                }
                Spacer()
                Toggle("Duplicates only", isOn: $duplicatesOnly).toggleStyle(.checkbox)
                Picker("", selection: $newestFirst) {
                    Text("Newest first").tag(true)
                    Text("Oldest first").tag(false)
                }
                .labelsHidden().fixedSize()
                TextField("Filter folders or drives", text: $filter)
                    .textFieldStyle(.roundedBorder).frame(maxWidth: 240)
            }
            .padding(.horizontal, 16).padding(.vertical, 10)
            Divider()
            List(selection: $selected) {
                ForEach(sections, id: \.year) { section in
                    Section {
                        ForEach(section.entries) { e in
                            FolderDisclosure(drive: e.drive, node: e.node, menu: false) { EntryLabel(entry: e) }
                                .tag(e.id)
                        }
                    } header: {
                        HStack {
                            Text(section.year.map(String.init) ?? "No date").font(.title3.weight(.semibold))
                            Spacer()
                            Text("\(section.entries.count) folders · \(Fmt.bytes(section.entries.reduce(0) { $0 + $1.node.bytes }))")
                                .font(.caption).foregroundStyle(.secondary)
                        }
                    }
                }
            }
            .listStyle(.inset)
            .contextMenu(forSelectionType: String.self) { ids in
                let picked = entries.filter { ids.contains($0.id) }
                if picked.count == 1, let e = picked.first {
                    PathMenu(drive: e.drive, path: e.node.path, isFolder: true)
                } else if !picked.isEmpty {
                    AddToProjectMenu(targets: targets(picked))
                    Button("Copy Paths") {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString(picked.map { "\($0.drive.name)/\($0.node.path)" }.joined(separator: "\n"), forType: .string)
                    }
                }
            }
            .overlay {
                if loading { ProgressView() }
                else if visible.isEmpty {
                    if entries.isEmpty {
                        ContentUnavailableView("No folders yet", systemImage: "folder",
                                               description: Text("Index a drive to see its folders here."))
                    } else {
                        ContentUnavailableView.search(text: filter)
                    }
                }
            }
        }
        .task(id: signature) { await load() }
        .onAppear { if let f = ProcessInfo.processInfo.environment["DRIVESHELF_BROWSE_FILTER"] { filter = f } }
    }

    /// Selected folders that are still on screen (the filter may hide some).
    private var chosen: [Entry] { visible.filter { selected.contains($0.id) } }

    private func targets(_ list: [Entry]) -> [ProjectTarget] {
        list.map { ProjectTarget(driveID: $0.drive.id, path: $0.node.path, isFolder: true) }
    }

    private func load() async {
        loading = entries.isEmpty
        let catalog = model.catalog
        let drives = Dictionary(uniqueKeysWithValues: model.drives.map { ($0.id, $0) })
        let built: [Entry] = await Task.detached {
            let trees = (try? catalog.allFolderTrees()) ?? [:]
            var out: [Entry] = []
            for (id, tree) in trees {
                guard let d = drives[id] else { continue }
                for n in tree.projectFolders() { out.append(Entry(drive: d, node: n, year: n.year)) }
            }
            // Same name (ignoring case) on more than one drive = a duplicate.
            let byName = Dictionary(grouping: out.indices, by: { out[$0].node.name.lowercased() })
            for idx in byName.values where Set(idx.map { out[$0].drive.id }).count > 1 {
                let first = out[idx[0]].node
                let same = idx.allSatisfy { out[$0].node.bytes == first.bytes && out[$0].node.files == first.files }
                for i in idx { out[i].copies = Set(idx.map { out[$0].drive.id }).count; out[i].identical = same }
            }
            return out.sorted {
                let c = $0.node.name.localizedStandardCompare($1.node.name)
                if c != .orderedSame { return c == .orderedAscending }
                return $0.drive.name.localizedStandardCompare($1.drive.name) == .orderedAscending
            }
        }.value
        entries = built
        loading = false
    }

    struct EntryLabel: View {
        @Environment(AppModel.self) private var model
        let entry: Entry

        var body: some View {
            let on = model.isConnected(entry.drive)
            let parent = entry.node.path.split(separator: "/").dropLast().joined(separator: "/")
            HStack(spacing: 8) {
                Image(systemName: "folder").foregroundStyle(.secondary)
                Text(entry.node.name).lineLimit(1).truncationMode(.middle)
                if !parent.isEmpty {
                    Text(parent + "/").font(.caption).foregroundStyle(.tertiary).lineLimit(1).truncationMode(.head)
                }
                if entry.copies > 1 {
                    Label(entry.identical ? "\(entry.copies) copies" : "\(entry.copies) copies, differ",
                          systemImage: entry.identical ? "doc.on.doc" : "exclamationmark.triangle")
                        .font(.caption)
                        .foregroundStyle(entry.identical ? Color.secondary : Color.orange)
                        .help(entry.identical ? "Same size and file count on every drive"
                                              : "Different size or file count: one copy may be incomplete")
                }
                Spacer(minLength: 8)
                HStack(spacing: 4) {
                    Circle().fill(on ? Color.green : Color.gray).frame(width: 6, height: 6)
                    Text(entry.drive.name).font(.caption.weight(.medium))
                }
                .padding(.horizontal, 7).padding(.vertical, 2)
                .background(.quaternary, in: Capsule())
                .frame(minWidth: 90, alignment: .trailing)
                Text("\(entry.node.files.formatted()) files").font(.caption).monospacedDigit().foregroundStyle(.tertiary)
                    .frame(minWidth: 70, alignment: .trailing)
                Text(Fmt.bytes(entry.node.bytes)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                    .frame(minWidth: 64, alignment: .trailing)
            }
            .help("\(entry.drive.name)/\(entry.node.path)")
        }
    }
}
