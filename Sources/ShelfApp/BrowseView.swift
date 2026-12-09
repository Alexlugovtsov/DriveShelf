import AppKit
import ShelfCore
import SwiftUI

/// Every drive's folders in one tree, from the catalog, so offline drives can be browsed too.
/// Top level: drives. Typing in the filter lists matching folders across all drives instead.
struct BrowseView: View {
    @Environment(AppModel.self) private var model
    @State private var expanded: Set<String> = []
    @State private var trees: [String: FolderNode] = [:]   // key: drive id + index time
    @State private var filter = ""
    @State private var matches: [Match] = []
    @State private var searching = false

    struct Match: Identifiable, Hashable {
        var id: String { driveID + "/" + node.path }
        let driveID: String
        let node: FolderNode
    }

    private var drives: [Drive] {
        model.drives.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    private func key(_ d: Drive) -> String { "\(d.id)|\(d.lastIndexed?.timeIntervalSince1970 ?? 0)" }

    var body: some View {
        VStack(spacing: 0) {
            HStack(spacing: 10) {
                Text("\(drives.count) drives").font(.headline)
                Spacer()
                TextField("Filter folders", text: $filter)
                    .textFieldStyle(.roundedBorder)
                    .frame(maxWidth: 260)
                Button(expanded.isEmpty ? "Expand All" : "Collapse All") {
                    expanded = expanded.isEmpty ? Set(drives.filter { $0.lastIndexed != nil }.map(\.id)) : []
                }
                .disabled(!filter.isEmpty)
            }
            .padding(.horizontal, 16).padding(.vertical, 10)
            Divider()
            if filter.isEmpty { tree } else { results }
        }
        .task(id: filter) { await runFilter() }
        .task {
            // For screenshots and testing.
            let env = ProcessInfo.processInfo.environment
            if let f = env["DRIVESHELF_BROWSE_FILTER"] { filter = f }
            if let e = env["DRIVESHELF_BROWSE_EXPAND"] {
                for _ in 0..<30 where drives.isEmpty { try? await Task.sleep(for: .milliseconds(100)) }
                expanded = Set(drives.filter { $0.name == e }.map(\.id))
            }
        }
    }

    // MARK: Tree

    private var tree: some View {
        List(selection: Binding(get: { model.selection }, set: { model.selection = $0 })) {
            ForEach(drives) { d in
                DisclosureGroup(isExpanded: Binding(
                    get: { expanded.contains(d.id) },
                    set: { if $0 { expanded.insert(d.id) } else { expanded.remove(d.id) } }
                )) {
                    driveContents(d)
                } label: {
                    driveLabel(d)
                }
                .tag(d.id)
            }
        }
        .listStyle(.inset)
        .overlay {
            if drives.isEmpty {
                ContentUnavailableView("No drives yet", systemImage: "externaldrive",
                                       description: Text("Connect an external drive. DriveShelf remembers it, and you can browse its folders after you unplug it."))
            }
        }
    }

    private func driveLabel(_ d: Drive) -> some View {
        let on = model.isConnected(d)
        return HStack(spacing: 8) {
            Image(systemName: "externaldrive.fill").foregroundStyle(.secondary)
                .overlay(alignment: .bottomTrailing) {
                    Circle().fill(on ? Color.green : Color.gray).frame(width: 7, height: 7).offset(x: 3, y: 2)
                }
            Text(d.name).fontWeight(.medium).lineLimit(1)
            if !on { Text("offline").font(.caption).foregroundStyle(.secondary) }
            Spacer(minLength: 8)
            if d.lastIndexed == nil {
                Text("not indexed").font(.caption).foregroundStyle(.secondary)
            } else {
                Text("\(d.fileCount.formatted()) files · \(Fmt.bytes(d.capacity - d.free))")
                    .font(.caption).monospacedDigit().foregroundStyle(.secondary)
            }
        }
        .contextMenu { DriveMenu(drive: d) }
    }

    @ViewBuilder
    private func driveContents(_ d: Drive) -> some View {
        if d.lastIndexed == nil {
            HStack {
                Text("Index \(d.name) once to see its folders, even after you unplug it.")
                    .font(.callout).foregroundStyle(.secondary)
                if model.isConnected(d) { Button("Update Index") { model.index(d) } }
            }
        } else if let t = trees[key(d)] {
            if let kids = t.children {
                OutlineGroup(kids, children: \.children) { node in folderRow(d, node) }
            } else {
                Text("No folders, files are at the top level.").font(.callout).foregroundStyle(.secondary)
            }
        } else {
            ProgressView().controlSize(.small)
                .task(id: key(d)) { await load(d) }
        }
    }

    private func folderRow(_ d: Drive, _ node: FolderNode, showDrive: Bool = false) -> some View {
        HStack(spacing: 6) {
            Image(systemName: "folder").foregroundStyle(.secondary)
            if showDrive {
                Text(d.name).foregroundStyle(.secondary).lineLimit(1)
                Image(systemName: "chevron.right").font(.caption2).foregroundStyle(.tertiary)
                Text(node.path).lineLimit(1).truncationMode(.middle)
            } else {
                Text(node.name).lineLimit(1).truncationMode(.middle)
            }
            Spacer(minLength: 8)
            Text("\(node.files.formatted()) files").font(.caption).monospacedDigit().foregroundStyle(.tertiary)
            Text(Fmt.bytes(node.bytes)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                .frame(minWidth: 64, alignment: .trailing)
        }
        .help("\(d.name)/\(node.path)\n\(node.files.formatted()) files")
        .contextMenu {
            Button("Show in Finder") { model.reveal(d, path: node.path) }.disabled(!model.isConnected(d))
            Button("Copy Path") {
                NSPasteboard.general.clearContents()
                NSPasteboard.general.setString("\(d.name)/\(node.path)", forType: .string)
            }
        }
    }

    private func load(_ d: Drive) async {
        let catalog = model.catalog, id = d.id, k = key(d)
        if let t = await Task.detached(operation: { try? catalog.folderTree(driveID: id) }).value { trees[k] = t }
    }

    // MARK: Filter

    private var results: some View {
        List(matches) { m in
            if let d = model.drives.first(where: { $0.id == m.driveID }) { folderRow(d, m.node, showDrive: true) }
        }
        .listStyle(.inset)
        .overlay {
            if searching && matches.isEmpty { ProgressView() }
            else if matches.isEmpty {
                ContentUnavailableView.search(text: filter)
            }
        }
        .safeAreaInset(edge: .bottom) {
            if matches.count >= 500 {
                Text("Showing the first 500 folders. Type more to narrow it down.")
                    .font(.caption).foregroundStyle(.secondary).padding(6)
            }
        }
    }

    private func runFilter() async {
        let q = filter.trimmingCharacters(in: .whitespaces)
        guard !q.isEmpty else { matches = []; return }
        searching = true
        defer { searching = false }
        try? await Task.sleep(for: .milliseconds(250))
        if Task.isCancelled { return }
        var found: [Match] = []
        for d in drives where d.lastIndexed != nil {
            if trees[key(d)] == nil { await load(d) }
            if Task.isCancelled { return }
            guard let t = trees[key(d)] else { continue }
            var stack = t.children ?? []
            while let n = stack.popLast(), found.count < 500 {
                if n.name.localizedCaseInsensitiveContains(q) { found.append(Match(driveID: d.id, node: n)) }
                stack.append(contentsOf: n.children ?? [])
            }
            if found.count >= 500 { break }
        }
        matches = found.sorted {
            $0.node.path.localizedStandardCompare($1.node.path) == .orderedAscending
        }
    }
}
