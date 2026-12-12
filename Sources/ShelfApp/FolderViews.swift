import AppKit
import ShelfCore
import SwiftUI

extension MediaKind {
    var symbol: String {
        switch self { case .video: "film"; case .photo: "photo"; case .audio: "waveform"; case .other: "doc" }
    }
}

/// A catalog folder that opens to its subfolders and files. Files are read from the catalog
/// when the folder is opened, so even huge drives stay quick.
struct FolderDisclosure<Label: View>: View {
    let drive: Drive
    let node: FolderNode
    var menu = true          // false when the list shows its own menu for selected rows
    @ViewBuilder var label: () -> Label
    @State private var open = false

    var body: some View {
        DisclosureGroup(isExpanded: $open) {
            if open { FolderContents(drive: drive, path: node.path, subfolders: node.children ?? []) }
        } label: {
            if menu { label().contextMenu { PathMenu(drive: drive, path: node.path, isFolder: true) } } else { label() }
        }
        .onAppear {
            // For screenshots and testing: DRIVESHELF_OPEN_FOLDER="<drive>/<path>[;…]".
            let want = ProcessInfo.processInfo.environment["DRIVESHELF_OPEN_FOLDER"]?.split(separator: ";").map(String.init) ?? []
            if want.contains(drive.name + "/" + node.path) { open = true }
        }
    }
}

/// Subfolders, then the files directly inside.
struct FolderContents: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    let path: String
    let subfolders: [FolderNode]
    @State private var files: [FileRecord]?

    var body: some View {
        ForEach(subfolders) { n in
            FolderDisclosure(drive: drive, node: n) { FolderLabel(node: n) }
        }
        if let files {
            ForEach(files) { FileRow(drive: drive, file: $0) }
        } else {
            ProgressView().controlSize(.small)
                .task(id: drive.id + "|" + path) {
                    let catalog = model.catalog, id = drive.id, p = path
                    files = await Task.detached { (try? catalog.files(driveID: id, inFolder: p)) ?? [] }.value
                }
        }
    }
}

struct FolderLabel: View {
    let node: FolderNode
    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: "folder").foregroundStyle(.secondary)
            Text(node.name).lineLimit(1).truncationMode(.middle)
            Spacer(minLength: 8)
            Text("\(node.files.formatted()) files").font(.caption).monospacedDigit().foregroundStyle(.tertiary)
            Text(Fmt.bytes(node.bytes)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                .frame(minWidth: 64, alignment: .trailing)
        }
        .help("\(node.path)\n\(node.files.formatted()) files")
    }
}

struct FileRow: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    let file: FileRecord

    var body: some View {
        HStack(spacing: 6) {
            Image(systemName: file.kind.symbol).foregroundStyle(.tertiary).frame(width: 16)
            Text(file.name).lineLimit(1).truncationMode(.middle)
            Spacer(minLength: 8)
            if let m = file.modified {
                Text(m.formatted(date: .abbreviated, time: .shortened)).font(.caption).monospacedDigit().foregroundStyle(.tertiary)
            }
            Text(Fmt.bytes(file.size)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                .frame(minWidth: 64, alignment: .trailing)
        }
        .padding(.leading, 18)   // line up with folder names, which sit after a disclosure arrow
        .help(file.path)
        .contextMenu {
            Button("Show in Finder") { model.reveal(file) }.disabled(!model.isConnected(drive))
            PathMenu(drive: drive, path: file.path, isFolder: false, showReveal: false)
        }
    }
}

struct PathMenu: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    let path: String
    let isFolder: Bool
    var showReveal = true

    var body: some View {
        if showReveal {
            Button("Show in Finder") { model.reveal(drive, path: path) }.disabled(!model.isConnected(drive))
        }
        Button("Copy Path") {
            NSPasteboard.general.clearContents()
            NSPasteboard.general.setString("\(drive.name)/\(path)", forType: .string)
        }
        Divider()
        AddToProjectMenu(targets: [ProjectTarget(driveID: drive.id, path: path, isFolder: isFolder)])
        if !isFolder, !model.projects.isEmpty {
            Menu("Set as Final File of") {
                ForEach(model.projects) { p in Button(p.name) { model.setFinal(p, driveID: drive.id, path: path) } }
            }
        }
    }
}

/// "Add to Project" submenu: every project, then "New Project…".
struct AddToProjectMenu: View {
    @Environment(AppModel.self) private var model
    let targets: [ProjectTarget]
    var title: String? = nil

    var body: some View {
        Menu(title ?? (targets.count > 1 ? "Add \(targets.count) to Project" : "Add to Project")) {
            ForEach(model.projects) { p in
                Button(p.name) { model.add(targets, to: p) }
            }
            if !model.projects.isEmpty { Divider() }
            Button("New Project…") { model.newProject(adding: targets) }
        }
    }
}
