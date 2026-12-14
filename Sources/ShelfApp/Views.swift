import ShelfCore
import SwiftUI

struct MainView: View {
    @Environment(AppModel.self) private var model
    @State private var showInspector = true

    var body: some View {
        @Bindable var model = model
        NavigationSplitView {
            SidebarView()
                .navigationSplitViewColumnWidth(min: 180, ideal: 210)
        } detail: {
            VStack(spacing: 0) {
                if model.copying { NewCopyView().id(model.copySource?.id ?? "folder") }
                else if !model.searchText.isEmpty { SearchResultsView() }
                else if model.sidebar == .duplicates { DuplicatesView() }
                else if model.sidebar == .browse { BrowseView() }
                else if model.sidebar == .allFolders { AllFoldersView() }
                else if case .project(let id) = model.sidebar, let p = model.project(id) { ProjectView(project: p).id(p.id) }
                else { ShelfGrid() }
                if !model.jobs.isEmpty {
                    Divider()
                    JobsView().frame(maxHeight: 200)
                }
            }
            .inspector(isPresented: $showInspector) {
                Group {
                    if let d = model.selectedDrive {
                        if model.isCard(d) { CardInspector(drive: d).id(d.id) } else { InspectorView(drive: d).id(d.id) }
                    }
                    else { ContentUnavailableView("No drive selected", systemImage: "externaldrive", description: Text("Select a drive on the shelf.")) }
                }
                .inspectorColumnWidth(min: 260, ideal: 320, max: 460)
            }
        }
        .searchable(text: $model.searchText, placement: .toolbar, prompt: "Search all drives")
        .toolbar {
            ToolbarItemGroup {
                Button { model.refresh() } label: { Label("Rescan", systemImage: "arrow.clockwise") }
                    .help("Look for connected drives")
                Button { model.newCopy(from: model.cards.first) } label: { Label("New Copy", systemImage: "plus.square.on.square") }
                    .help("Copy a card or folder to one or more drives")
                Button { showInspector.toggle() } label: { Label("Inspector", systemImage: "sidebar.right") }
            }
        }
        .alert("DriveShelf", isPresented: Binding(get: { model.errorMessage != nil }, set: { if !$0 { model.errorMessage = nil } })) {
            Button("OK") { model.errorMessage = nil }
        } message: { Text(model.errorMessage ?? "") }
        .alert(model.naming?.projectID == nil ? "New Project" : "Rename Project",
               isPresented: Binding(get: { model.naming != nil }, set: { if !$0 { model.naming = nil } })) {
            TextField("Name", text: Binding(get: { model.naming?.name ?? "" }, set: { model.naming?.name = $0 }))
            Button(model.naming?.projectID == nil ? "Create" : "Rename") { if let r = model.naming { model.finishNaming(r) } }
            Button("Cancel", role: .cancel) { model.naming = nil }
        } message: {
            Text("A project groups folders and files, even when they are on different drives.")
        }
    }
}

struct SidebarView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        @Bindable var model = model
        List(selection: Binding(get: { model.sidebar }, set: { if let v = $0 { model.select(v) } })) {
            Section("Library") {
                row("All Drives", "square.stack.3d.up", model.drives.count + model.cards.count).tag(SidebarItem.all)
                row("Connected", "bolt.horizontal.circle", model.drives.filter(model.isConnected).count + model.cards.count).tag(SidebarItem.connected)
                row("Offline", "moon.zzz", model.drives.filter { !model.isConnected($0) }.count).tag(SidebarItem.offline)
                row("Needs Attention", "exclamationmark.triangle", model.drives.filter(model.needsAttention).count).tag(SidebarItem.attention)
            }
            if !model.groups.isEmpty {
                Section("Groups") {
                    ForEach(model.groups, id: \.self) { g in
                        row(g, "folder", model.drives.filter { $0.group == g }.count).tag(SidebarItem.group(g))
                    }
                }
            }
            Section("Cards") {
                ForEach(model.cards) { c in
                    Label(c.name, systemImage: "sdcard")
                        .badge(Text(Fmt.bytes(c.capacity - c.free)))
                        .tag(SidebarItem.card(c.id))
                        .help("Copy \(c.name) (\(Fmt.bytes(c.capacity - c.free))) to your drives")
                    .contextMenu {
                        Button("Copy…") { model.newCopy(from: c) }
                        Button("Eject") { model.eject(c.url) }
                        Button("Unmount") { model.unmount(c.url) }
                    }
                }
                Label(model.cards.isEmpty ? "Copy a Card or Folder…" : "Copy a Folder…", systemImage: "plus.square.on.square")
                    .tag(SidebarItem.copyFolder)
            }
            Section("Projects") {
                ForEach(model.projects) { p in
                    Label(p.name, systemImage: "square.stack")
                        .badge(p.itemCount)
                        .tag(SidebarItem.project(p.id))
                        .contextMenu {
                            Button("Rename…") { model.rename(p) }
                            Button("Delete Project", role: .destructive) { model.delete(p) }
                        }
                }
                Button { model.newProject() } label: { Label("New Project…", systemImage: "plus") }
                    .buttonStyle(.plain).foregroundStyle(.secondary)
                    .help("Group folders and files from any drives into a project")
            }
            Section("Catalog") {
                Label("All Folders", systemImage: "folder.badge.plus")
                    .help("Every drive's folders in one list by year, as if they were on one drive")
                    .tag(SidebarItem.allFolders)
                Label("Browse by Drive", systemImage: "folder")
                    .help("Folders and files of every drive in one tree, including drives that are not connected")
                    .tag(SidebarItem.browse)
                if model.duplicateBytes > 0 {
                    Label("Duplicates", systemImage: "doc.on.doc").badge(Text(Fmt.bytes(model.duplicateBytes)))
                        .help("Media files stored on more than one drive")
                        .tag(SidebarItem.duplicates)
                }
            }
        }
        .listStyle(.sidebar)
    }

    private func row(_ title: String, _ icon: String, _ n: Int) -> some View {
        Label(title, systemImage: icon).badge(n)
    }
}

struct ShelfGrid: View {
    @Environment(AppModel.self) private var model
    @AppStorage("shelfLayout") private var layout = "list"
    @AppStorage("driveColumns") private var columnsData = Data()
    @State private var columns = TableColumnCustomization<Drive>()

    private static let optional: [(id: String, title: String)] = [
        ("indexed", "Indexed"), ("lastSeen", "Last Seen"), ("connection", "Connection"),
        ("files", "Files"), ("capacity", "Capacity"), ("free", "Free"), ("used", "Used"),
    ]

    var body: some View {
        let list = model.visibleDrives
        if model.drives.isEmpty {
            ContentUnavailableView {
                Label("Your shelf is empty", systemImage: "externaldrive.badge.plus")
            } description: {
                Text("Connect an external drive. DriveShelf remembers it, and you can browse its catalog after you unplug it.")
            } actions: {
                Button("Rescan") { model.refresh() }
            }
        } else {
            VStack(spacing: 0) {
                HStack {
                    Text("\(list.count) drive\(list.count == 1 ? "" : "s")").foregroundStyle(.secondary)
                    Spacer()
                    if layout == "list" {
                        Menu("Columns") {
                            ForEach(Self.optional, id: \.id) { c in
                                Toggle(c.title, isOn: Binding(get: { columns[visibility: c.id] != .hidden },
                                                               set: { columns[visibility: c.id] = $0 ? .visible : .hidden }))
                            }
                        }
                        .fixedSize()
                    }
                    if layout == "grid" {
                        Picker("Sort by", selection: Binding(get: { model.sort }, set: { model.sort = $0 })) {
                            ForEach(DriveSort.allCases) { Text($0.title).tag($0) }
                        }
                        .pickerStyle(.menu).fixedSize()
                    }
                    Picker("Layout", selection: $layout) {
                        Image(systemName: "list.bullet").tag("list").help("List")
                        Image(systemName: "square.grid.2x2").tag("grid").help("Tiles")
                    }
                    .pickerStyle(.segmented).labelsHidden().fixedSize()
                }
                .padding(.horizontal, 16).padding(.vertical, 10)
                if layout == "grid" {
                    ScrollView {
                        LazyVGrid(columns: [GridItem(.adaptive(minimum: 150, maximum: 200), spacing: 12)], spacing: 12) {
                            ForEach(list) { d in
                                DriveCard(drive: d, selected: model.selection == d.id)
                                    .onTapGesture(count: 2) { if model.isCard(d) { model.newCopy(from: model.volume(d.id)) } else { model.reveal(d) } }
                                    .onTapGesture { model.selection = d.id }
                                    .contextMenu { DriveMenu(drive: d) }
                            }
                        }
                        .padding(.horizontal, 16).padding(.bottom, 16)
                    }
                } else {
                    DriveTable(drives: list, columns: $columns)
                }
            }
            .background(.background)
            .onAppear {
                if let c = try? JSONDecoder().decode(TableColumnCustomization<Drive>.self, from: columnsData) { columns = c }
            }
            .onChange(of: columns) { _, c in columnsData = (try? JSONEncoder().encode(c)) ?? Data() }
        }
    }
}

extension Drive {
    var lastSeenOrPast: Date { lastSeen ?? .distantPast }
    var lastIndexedOrPast: Date { lastIndexed ?? .distantPast }
    var enclosureLabel: String { [bus, enclosureName].compactMap { $0 }.joined(separator: " · ") }
}

struct DriveTable: View {
    @Environment(AppModel.self) private var model
    let drives: [Drive]
    @State private var order = [KeyPathComparator(\Drive.name, comparator: .localizedStandard)]
    @Binding var columns: TableColumnCustomization<Drive>

    var body: some View {
        @Bindable var model = model
        Table(drives.sorted(using: order), selection: $model.selection, sortOrder: $order, columnCustomization: $columns) {
            TableColumn("Name", value: \.name, comparator: .localizedStandard) { d in
                HStack(spacing: 6) {
                    Circle().fill(statusColor(d)).frame(width: 7, height: 7).help(statusText(d))
                    Image(systemName: model.isCard(d) ? "sdcard" : d.medium == .ssd ? "internaldrive" : "externaldrive")
                        .foregroundStyle(d.color == nil ? Color.secondary : LabelColor.of(d))
                    Text(d.name).fontWeight(.medium)
                }
                .opacity(model.isConnected(d) ? 1 : 0.6)
            }
            .width(min: 120, ideal: 170)
            .customizationID("name").disabledCustomizationBehavior(.visibility)
            TableColumn("Used", value: \.fill) { d in
                HStack(spacing: 6) {
                    FillBar(fraction: d.fill).frame(width: 70)
                    Text(d.fill.formatted(.percent.precision(.fractionLength(0)))).monospacedDigit().foregroundStyle(.secondary)
                }
            }
            .width(min: 110, ideal: 120).customizationID("used")
            TableColumn("Free", value: \.free) { d in Text(Fmt.bytes(d.free)).monospacedDigit() }
                .width(min: 70, ideal: 85).customizationID("free")
            TableColumn("Capacity", value: \.capacity) { d in Text(Fmt.bytes(d.capacity)).monospacedDigit() }
                .width(min: 70, ideal: 80).customizationID("capacity")
            TableColumn("Files", value: \.fileCount) { d in
                Text(model.isCard(d) ? "card" : d.lastIndexed == nil ? "–" : d.fileCount.formatted())
                    .monospacedDigit().foregroundStyle(model.isCard(d) ? .secondary : .primary)
            }
            .width(min: 50, ideal: 70).customizationID("files")
            TableColumn("Indexed", value: \.lastIndexedOrPast) { d in Text(model.isCard(d) ? "" : Fmt.ago(d.lastIndexed)).foregroundStyle(.secondary) }
                .width(min: 80, ideal: 110).customizationID("indexed").defaultVisibility(.hidden)
            TableColumn("Last Seen", value: \.lastSeenOrPast) { d in
                Text(model.isConnected(d) ? "Connected" : Fmt.ago(d.lastSeen)).foregroundStyle(.secondary)
            }
            .width(min: 80, ideal: 110).customizationID("lastSeen").defaultVisibility(.hidden)
            TableColumn("Connection", value: \.enclosureLabel) { d in Text(d.enclosureLabel).foregroundStyle(.secondary).lineLimit(1) }
                .width(min: 80, ideal: 160).customizationID("connection").defaultVisibility(.hidden)
        }
        .contextMenu(forSelectionType: String.self) { ids in
            if let id = ids.first, let d = drives.first(where: { $0.id == id }) { DriveMenu(drive: d) }
        } primaryAction: { ids in
            guard let id = ids.first, let d = drives.first(where: { $0.id == id }) else { return }
            if model.isCard(d) { model.newCopy(from: model.volume(d.id)) } else { model.reveal(d) }
        }
    }

    private func statusColor(_ d: Drive) -> Color {
        if model.isCard(d) { return .green }
        if d.health == .failing { return .red }
        if d.health == .warning || model.isStale(d) { return .orange }
        return model.isConnected(d) ? .green : .gray
    }

    private func statusText(_ d: Drive) -> String {
        if model.isCard(d) { return "Card inserted" }
        if d.health == .failing { return "I/O errors" }
        if model.isConnected(d) { return d.lastIndexed == nil ? "Connected, not indexed yet" : "Connected" }
        return "Offline, seen \(Fmt.ago(d.lastSeen))"
    }
}

struct CardInspector: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    var body: some View {
        Form {
            Section {
                VStack(alignment: .leading, spacing: 8) {
                    Label(drive.name, systemImage: "sdcard").font(.title2.weight(.semibold))
                    FillBar(fraction: drive.fill, height: 8)
                    Text("\(Fmt.bytes(drive.used)) on the card").font(.caption).foregroundStyle(.secondary)
                }
            }
            Section("Card") {
                if let b = drive.bus { LabeledContent("Reader", value: b) }
                if let f = drive.filesystem { LabeledContent("Format", value: f) }
                LabeledContent("Capacity", value: Fmt.bytes(drive.capacity))
            }
            Section {
                Button("Copy…") { model.newCopy(from: model.volume(drive.id)) }.buttonStyle(.borderedProminent)
                HStack {
                    Button("Show in Finder") { model.reveal(drive) }
                    Button("Eject") { model.eject(drive) }
                    Button("Unmount") { model.unmount(drive) }
                }
            }
        }
        .formStyle(.grouped)
    }
}

struct DriveMenu: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    var body: some View {
        let on = model.isConnected(drive)
        if model.isCard(drive) {
            Button("Copy…") { model.newCopy(from: model.volume(drive.id)) }
            Button("Show in Finder") { model.reveal(drive) }
            Button("Eject") { model.eject(drive) }
            Button("Unmount") { model.unmount(drive) }
        } else {
        Button("Copy…") { model.newCopy(from: model.volume(drive.id)) }.disabled(!on)
            .help("Copy or move folders from this drive to other drives, with verification")
        Button("Update Index") { model.index(drive) }.disabled(!on)
        Button("Show in Finder") { model.reveal(drive) }.disabled(!on)
        if !Volumes.isThisMac(drive.id) {
        Button("Eject") { model.eject(drive) }.disabled(!on)
            .help("Unmount every volume on this disk and power it down, ready to unplug")
        Button("Unmount") { model.unmount(drive) }.disabled(!on)
            .help("Unmount only this volume; the disk stays attached")
        }
        AddToProjectMenu(targets: [ProjectTarget(driveID: drive.id, path: "", isFolder: true)])
        Divider()
        Menu("Label Color") {
            ForEach(LabelColor.allCases) { c in
                Button(c.rawValue.capitalized) { var d = drive; d.color = c.rawValue; model.save(d) }
            }
        }
        Divider()
        Button("Forget Drive…", role: .destructive) { model.forget(drive) }.disabled(on)
        }
    }
}

struct FillBar: View {
    let fraction: Double
    var height: CGFloat = 6
    var tint: Color { fraction > 0.95 ? .red : fraction > 0.85 ? .orange : .accentColor }
    var body: some View {
        GeometryReader { g in
            ZStack(alignment: .leading) {
                Capsule().fill(.quaternary)
                Capsule().fill(tint).frame(width: max(height, g.size.width * min(1, fraction)))
            }
        }
        .frame(height: height)
    }
}

struct DriveCard: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    let selected: Bool

    var body: some View {
        let on = model.isConnected(drive)
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 6) {
                Image(systemName: model.isCard(drive) ? "sdcard" : drive.medium == .ssd ? "internaldrive" : "externaldrive")
                    .foregroundStyle(.secondary)
                Text(drive.name).font(.headline).lineLimit(1)
            }
            Text("\(Fmt.bytes(drive.capacity)) \(drive.medium == .unknown ? "drive" : drive.medium.rawValue.uppercased())")
                .font(.caption).foregroundStyle(.secondary)
            FillBar(fraction: drive.fill)
            HStack(spacing: 5) {
                Circle().fill(statusColor(on)).frame(width: 7, height: 7)
                Text(statusText(on)).font(.caption).foregroundStyle(.secondary).lineLimit(1)
            }
        }
        .padding(.horizontal, 12).padding(.top, 14).padding(.bottom, 10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 10).fill(.quinary))
        .overlay(alignment: .top) {
            if drive.color != nil {
                UnevenRoundedRectangle(bottomLeadingRadius: 3, bottomTrailingRadius: 3)
                    .fill(LabelColor.of(drive)).frame(height: 4).padding(.horizontal, 12)
            }
        }
        .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(selected ? Color.accentColor : .clear, lineWidth: 2))
        .opacity(on ? 1 : 0.62)
        .contentShape(RoundedRectangle(cornerRadius: 10))
        .accessibilityElement(children: .combine)
    }

    private func statusColor(_ on: Bool) -> Color {
        if model.isCard(drive) { return .green }
        if drive.health == .failing { return .red }
        if drive.health == .warning || model.isStale(drive) { return .orange }
        return on ? .green : .gray
    }

    private func statusText(_ on: Bool) -> String {
        if model.isCard(drive) { return "Card · double-click to copy" }
        if drive.health == .failing { return "I/O errors" }
        if on {
            if drive.lastIndexed == nil { return "Not indexed yet" }
            return "\(Fmt.bytes(drive.free)) free"
        }
        return "Seen \(Fmt.ago(drive.lastSeen))"
    }
}

struct InspectorView: View {
    @Environment(AppModel.self) private var model
    @State var drive: Drive
    @AppStorage("inspectorTab") private var tab = "folders"

    var body: some View {
        VStack(spacing: 0) {
            Picker("", selection: $tab) {
                Text("Folders").tag("folders")
                Text("Info").tag("info")
            }
            .pickerStyle(.segmented).labelsHidden()
            .padding(.horizontal, 12).padding(.vertical, 8)
            Group {
                if tab == "folders" { FolderTreeView(drive: drive) } else { DriveInfoView(drive: drive) }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
        .frame(maxHeight: .infinity, alignment: .top)
    }
}

struct FolderTreeView: View {
    @Environment(AppModel.self) private var model
    let drive: Drive
    @State private var tree: FolderNode?

    var body: some View {
        Group {
            if drive.lastIndexed == nil {
                ContentUnavailableView {
                    Label("Not indexed yet", systemImage: "folder.badge.questionmark")
                } description: {
                    Text(Volumes.isThisMac(drive.id) ? "Folders you copy to this Mac appear here. Only those folders are indexed, not the whole disk." : "Index \(drive.name) once to see its folders, even after you unplug it.")
                } actions: {
                    Button("Update Index") { model.index(drive) }.disabled(!model.isConnected(drive))
                }
            } else if let tree {
                List {
                    HStack {
                        Text(drive.name).font(.headline)
                        Spacer()
                        Text("\(tree.files.formatted()) files · \(Fmt.bytes(tree.bytes))").font(.caption).foregroundStyle(.secondary)
                    }
                    OutlineGroup(tree.children ?? [], children: \.children) { node in
                        HStack(spacing: 6) {
                            Image(systemName: "folder").foregroundStyle(.secondary)
                            Text(node.name).lineLimit(1).truncationMode(.middle)
                            Spacer(minLength: 8)
                            Text(Fmt.bytes(node.bytes)).font(.caption).monospacedDigit().foregroundStyle(.secondary)
                        }
                        .help("\(node.path)\n\(node.files.formatted()) files")
                        .contextMenu {
                            Button("Show in Finder") { model.reveal(drive, path: node.path) }.disabled(!model.isConnected(drive))
                            Button("Copy Path") {
                                NSPasteboard.general.clearContents()
                                NSPasteboard.general.setString("\(drive.name)/\(node.path)", forType: .string)
                            }
                        }
                    }
                }
                .listStyle(.sidebar)
            } else {
                ProgressView().frame(maxWidth: .infinity, maxHeight: .infinity)
            }
        }
        .task(id: "\(drive.id)|\(drive.lastIndexed?.timeIntervalSince1970 ?? 0)") {
            tree = nil
            let catalog = model.catalog, id = drive.id
            tree = await Task.detached { try? catalog.folderTree(driveID: id) }.value
        }
    }
}

struct DriveInfoView: View {
    @Environment(AppModel.self) private var model
    @State var drive: Drive
    @State private var stats: [KindStat] = []
    @State private var overlaps: [OverlapStat] = []

    var body: some View {
        let on = model.isConnected(drive)
        Form {
            Section {
                VStack(alignment: .leading, spacing: 8) {
                    Text(drive.name).font(.title2.weight(.semibold))
                    FillBar(fraction: drive.fill, height: 8)
                    Text("\(Fmt.bytes(drive.used)) used of \(Fmt.bytes(drive.capacity))").font(.caption).foregroundStyle(.secondary)
                }
            }
            Section("Drive") {
                LabeledContent("Status", value: on ? "Connected" : "Offline, seen \(Fmt.ago(drive.lastSeen))")
                LabeledContent("Free", value: Fmt.bytes(drive.free))
                if let b = drive.bus { LabeledContent("Connection", value: [b, drive.enclosureName].compactMap { $0 }.joined(separator: " · ")) }
                if let f = drive.filesystem { LabeledContent("Format", value: f) }
                if let m = drive.model { LabeledContent("Model", value: m) }
                if let s = drive.serial { LabeledContent("Serial", value: s).textSelection(.enabled) }
                LabeledContent("Indexed", value: drive.lastIndexed == nil ? "Never" : "\(Fmt.ago(drive.lastIndexed)), \(drive.fileCount.formatted()) files")
            }
            if !stats.isEmpty {
                Section("Contents") {
                    ForEach(stats, id: \.kind) { s in
                        LabeledContent(s.kind.rawValue.capitalized, value: "\(Fmt.bytes(s.bytes)) · \(s.count.formatted())")
                    }
                }
            }
            if !overlaps.isEmpty {
                Section("Also stored elsewhere") {
                    ForEach(overlaps, id: \.driveID) { o in
                        LabeledContent(o.driveName, value: Fmt.bytes(o.bytes))
                    }
                }
            }
            Section("Your notes") {
                TextField("Group", text: Binding(get: { drive.group ?? "" }, set: { drive.group = $0 }))
                    .onSubmit { model.save(drive) }
                Picker("Label", selection: Binding(get: { drive.color ?? "gray" }, set: { drive.color = $0; model.save(drive) })) {
                    ForEach(LabelColor.allCases) { c in Text(c.rawValue.capitalized).tag(c.rawValue) }
                }
                TextField("Where it lives, what's on it", text: Binding(get: { drive.notes ?? "" }, set: { drive.notes = $0 }), axis: .vertical)
                    .lineLimit(2...5)
                    .onSubmit { model.save(drive) }
                Button("Save Notes") { model.save(drive) }
            }
            Section {
                Button("Copy…") { model.newCopy(from: model.volume(drive.id)) }.disabled(!on)
                HStack {
                    Button("Update Index") { model.index(drive) }.disabled(!on)
                    Button("Show in Finder") { model.reveal(drive) }.disabled(!on)
                    if !Volumes.isThisMac(drive.id) {
                    Menu("Eject") {
                        Button("Eject Disk") { model.eject(drive) }
                        Button("Unmount Volume Only") { model.unmount(drive) }
                    } primaryAction: { model.eject(drive) }
                    .fixedSize()
                    .disabled(!on)
                    }
                }
            }
            if Volumes.isThisMac(drive.id) { ThisMacFoldersSection(driveID: drive.id) }
        }
        .formStyle(.grouped)
        .task(id: drive.lastIndexed) {
            stats = (try? model.catalog.kindStats(driveID: drive.id)) ?? []
            overlaps = (try? model.catalog.overlaps(driveID: drive.id)) ?? []
        }
    }
}

struct SearchResultsView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        if model.searchResults.isEmpty {
            ContentUnavailableView.search(text: model.searchText)
        } else {
            Table(model.searchResults) {
                TableColumn("Name") { f in
                    Label(f.name, systemImage: icon(f.kind))
                }
                TableColumn("Drive") { f in
                    HStack(spacing: 5) {
                        Circle().fill(model.connected[f.driveID] != nil ? .green : .gray).frame(width: 7, height: 7)
                        Text(model.driveName(f.driveID))
                    }
                }.width(min: 90, ideal: 130)
                TableColumn("Size") { f in Text(Fmt.bytes(f.size)).monospacedDigit() }.width(min: 60, ideal: 80)
                TableColumn("Modified") { f in Text(f.modified?.formatted(date: .abbreviated, time: .omitted) ?? "") }.width(min: 80, ideal: 100)
                TableColumn("Folder") { f in Text((f.path as NSString).deletingLastPathComponent).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle) }
            }
            .contextMenu(forSelectionType: FileRecord.ID.self) { ids in
                if let id = ids.first, let f = model.searchResults.first(where: { $0.id == id }) {
                    Button("Show in Finder") { model.reveal(f) }.disabled(model.connected[f.driveID] == nil)
                    Button("Copy Path") {
                        NSPasteboard.general.clearContents()
                        NSPasteboard.general.setString("\(model.driveName(f.driveID))/\(f.path)", forType: .string)
                    }
                    AddToProjectMenu(targets: [ProjectTarget(driveID: f.driveID, path: f.path, isFolder: false)])
                }
            } primaryAction: { ids in
                if let id = ids.first, let f = model.searchResults.first(where: { $0.id == id }) { model.reveal(f) }
            }
            .safeAreaInset(edge: .bottom) {
                Text("\(model.searchResults.count) results · searched offline").font(.caption).foregroundStyle(.secondary).padding(6)
            }
        }
    }

    private func icon(_ k: MediaKind) -> String {
        switch k { case .video: "film"; case .photo: "photo"; case .audio: "waveform"; case .other: "doc" }
    }
}

struct JobsView: View {
    @Environment(AppModel.self) private var model

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack {
                Text("Jobs").font(.headline)
                Spacer()
                Button("Clear Finished") { model.clearFinished() }.buttonStyle(.link)
                    .disabled(!model.jobs.contains { !$0.isActive })
            }
            .padding(.horizontal, 14).padding(.vertical, 8)
            List(model.jobs) { job in JobRow(job: job) }
                .listStyle(.plain)
        }
    }
}

struct JobRow: View {
    @Environment(AppModel.self) private var model
    let job: Job
    var body: some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack {
                Text(job.title).lineLimit(1)
                Spacer()
                switch job.state {
                case .waiting: Text("Waiting").foregroundStyle(.secondary)
                case .running:
                    if let speed = job.speed { Text(speed).font(.caption).foregroundStyle(.secondary).monospacedDigit() }
                    if let f = job.fraction { Text(f.formatted(.percent.precision(.fractionLength(0)))).monospacedDigit() }
                case .done: Image(systemName: "checkmark.circle.fill").foregroundStyle(.green)
                case .failed: Image(systemName: "xmark.octagon.fill").foregroundStyle(.red)
                case .cancelled: Text("Cancelled").foregroundStyle(.secondary)
                }
                if job.isActive {
                    Button { model.cancel(job) } label: { Image(systemName: "xmark.circle") }.buttonStyle(.borderless).help("Cancel")
                }
            }
            if job.state == .running, let f = job.fraction { ProgressView(value: f) }
            Text(job.detail).font(.caption).foregroundStyle(job.state == .failed ? .red : .secondary).lineLimit(2)
        }
        .padding(.vertical, 2)
    }
}

struct DuplicatesView: View {
    @Environment(AppModel.self) private var model
    @State private var groups: [Catalog.DuplicateGroup] = []
    @State private var selection: Catalog.DuplicateGroup.ID?
    @State private var order = [KeyPathComparator(\Catalog.DuplicateGroup.wasted, order: .reverse)]
    @State private var copies: [FileRecord] = []

    var body: some View {
        VSplitView {
            Table(groups, selection: $selection, sortOrder: $order) {
                TableColumn("Name", value: \.name, comparator: .localizedStandard) { g in
                    Label(g.name, systemImage: "doc.on.doc").help(g.name)
                }
                .width(min: 160, ideal: 260)
                TableColumn("Size", value: \.size) { g in Text(Fmt.bytes(g.size)).monospacedDigit() }.width(min: 60, ideal: 80)
                TableColumn("Drives", value: \.driveCount) { g in
                    Text(g.driveIDs.map(model.driveName).sorted().joined(separator: ", ")).lineLimit(1)
                }
                TableColumn("Extra space", value: \.wasted) { g in Text(Fmt.bytes(g.wasted)).monospacedDigit() }.width(min: 70, ideal: 90)
            }
            .onChange(of: order) { _, o in groups.sort(using: o) }
            .frame(minHeight: 200)
            .safeAreaInset(edge: .top) {
                HStack {
                    Text("\(groups.count.formatted()) files on more than one drive · \(Fmt.bytes(model.duplicateBytes)) in extra copies")
                    Spacer()
                }
                .font(.callout).foregroundStyle(.secondary).padding(.horizontal, 12).padding(.vertical, 6)
            }
            List(copies) { f in
                HStack(spacing: 6) {
                    Circle().fill(model.connected[f.driveID] != nil ? .green : .gray).frame(width: 7, height: 7)
                    Text(model.driveName(f.driveID)).fontWeight(.medium)
                    Text(f.path).foregroundStyle(.secondary).lineLimit(1).truncationMode(.middle)
                    Spacer()
                    Button("Show") { model.reveal(f) }.disabled(model.connected[f.driveID] == nil)
                }
            }
            .overlay { if copies.isEmpty { Text("Select a file to see where its copies are.").foregroundStyle(.secondary) } }
            .frame(minHeight: 120)
        }
        .task(id: model.duplicateBytes) {
            let catalog = model.catalog
            groups = await Task.detached { (try? catalog.duplicateGroups()) ?? [] }.value.sorted(using: order)
        }
        .onChange(of: selection) { _, id in
            guard let g = groups.first(where: { $0.id == id }) else { copies = []; return }
            copies = (try? model.catalog.files(named: g.name, size: g.size)) ?? []
        }
    }
}

extension Catalog.DuplicateGroup {
    var driveCount: Int { driveIDs.count }
}

/// This Mac is not indexed whole: only the folders DriveShelf copied to, plus any added here.
struct ThisMacFoldersSection: View {
    @Environment(AppModel.self) private var model
    let driveID: String
    @State private var folders: [String] = []

    var body: some View {
        Section {
            if folders.isEmpty { Text("None yet. Folders you copy to on this Mac appear here.").foregroundStyle(.secondary) }
            ForEach(folders, id: \.self) { f in
                HStack {
                    Image(systemName: "folder")
                    Text("~/" + f).lineLimit(1).truncationMode(.middle)
                    Spacer()
                    Button { model.removeThisMacFolder(f); reload() } label: { Image(systemName: "minus.circle") }
                        .buttonStyle(.borderless).help("Stop indexing this folder; nothing is deleted")
                }
            }
            Button("Add Folder…") { model.addThisMacFolder(); reload() }
        } header: { Text("Indexed Folders") } footer: {
            Text("The Mac's own disk is not indexed whole, only these folders.")
        }
        .task(id: model.drives) { reload() }
    }

    private func reload() { folders = (try? model.catalog.localFolders(driveID: driveID)) ?? [] }
}
