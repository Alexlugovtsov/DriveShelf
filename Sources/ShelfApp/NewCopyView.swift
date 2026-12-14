import ShelfCore
import SwiftUI

struct NewCopyView: View {
    @Environment(AppModel.self) private var model

    @AppStorage("folderPerShootDate") private var perDay = true
    @AppStorage("folderDateTemplate") private var template = "{date}"
    @AppStorage("flatCopy") private var flat = true
    @AppStorage("videoSubfolder") private var videoSubfolder = false
    @AppStorage("shotFilter") private var filterRaw = ShotFilter.all.rawValue
    @State private var project = ""
    @AppStorage("verifyCopies") private var verify = true
    @AppStorage("indexAfterCopy") private var indexAfter = true
    @AppStorage("ejectSourceAfterCopy") private var ejectSource = true
    /// Where copies to This Mac go, relative to the home folder.
    @AppStorage("thisMacFolder") private var macFolder = "Movies"

    @State private var sourceURL: URL?
    @State private var sourceVolume: VolumeInfo?
    @State private var days: [ShootDay]?        // nil while scanning
    @State private var picked: Set<String> = [] // day keys; nothing is selected until the user picks
    @State private var chosen: Set<String> = [] // destination drive ids
    // Copying from a shelf drive: whole top-level folders, structure kept.
    @State private var entries: [TopEntry]?     // nil while listing
    @State private var pickedEntries: Set<String> = []
    @State private var intoFolder = ""
    @State private var preparing = false

    struct TopEntry: Identifiable, Hashable {
        var name: String; var isDir: Bool; var bytes: Int64?; var files: Int?
        var id: String { name }
    }
    private var driveMode: Bool { sourceVolume.map { !$0.isCard && !model.isCard($0.id) } ?? false }
    private var pickedEntryList: [TopEntry] { (entries ?? []).filter { pickedEntries.contains($0.name) } }

    private var sourceName: String { sourceVolume?.name ?? sourceURL?.lastPathComponent ?? "Source" }
    private var filter: ShotFilter { ShotFilter(rawValue: filterRaw) ?? .all }
    private var visibleDays: [ShootDay] { (days ?? []).filter { !$0.shots(filter).isEmpty } }
    private var pickedDays: [ShootDay] { visibleDays.filter { picked.contains($0.key) } }
    private var pickedBytes: Int64 {
        driveMode ? pickedEntryList.reduce(0) { $0 + ($1.bytes ?? 0) }
                  : pickedDays.reduce(0) { $0 + $1.bytes(filter, flat: flat) }
    }
    private var pickedFiles: Int {
        driveMode ? pickedEntryList.reduce(0) { $0 + ($1.files ?? 0) }
                  : pickedDays.reduce(0) { $0 + $1.selection(filter, flat: flat).count }
    }
    private var cleanInto: String {
        intoFolder.split(separator: "/").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty && $0 != ".." }.joined(separator: "/")
    }
    private func folderName(_ date: Date) -> String {
        ShootDates.folderName(dateTemplate: template, project: project, source: sourceName, date: date)
    }
    private var plan: [CopyEngine.CopyItem] {
        ShootDates.plan(pickedDays, filter: filter, flat: flat, perDay: perDay, videoSubfolder: videoSubfolder,
                        dateTemplate: template, project: project, source: sourceName)
    }
    /// Folders that will receive files, with photo/ and video/ shown when a day is split.
    private var folders: [String] { Array(Set(plan.map(\.folder))).sorted() }
    /// Connected drives, then This Mac with its URL pointing at the chosen folder (~/Movies by default).
    private var destinations: [VolumeInfo] {
        model.connected.values.map { v -> VolumeInfo in
            guard v.isThisMac else { return v }
            var m = v; m.url = v.url.appendingPathComponent(macFolder, isDirectory: true); return m
        }
        .filter { v in
            guard let src = sourceURL?.standardizedFileURL.path else { return true }
            let dst = v.url.standardizedFileURL.path
            // No copying into the source, or the source into itself.
            return v.url != sourceVolume?.url && !src.hasPrefix(dst + "/") && src != dst && !dst.hasPrefix(src + "/")
        }
        .sorted { ($0.isThisMac ? 1 : 0, $0.name) < ($1.isThisMac ? 1 : 0, $1.name) }
    }
    private var blocker: String? {
        if sourceURL == nil { return "Choose a card or folder" }
        if driveMode {
            if preparing { return "Preparing the file list…" }
            if pickedEntries.isEmpty { return "Tick the folders to copy" }
        } else if picked.isEmpty { return "Tick the dates to copy" }
        if chosen.isEmpty { return "Choose at least one drive" }
        if destinations.filter({ chosen.contains($0.id) }).contains(where: { $0.free <= pickedBytes }) { return "Not enough space" }
        return nil
    }

    var body: some View {
        VStack(spacing: 0) {
            Form {
                sourceSection
                if driveMode { foldersSection } else { datesSection }
                destinationSection
                if driveMode { intoSection } else { folderSection }
                Section("Options") {
                    Toggle("Verify every copy (XXH64, read back from disk)", isOn: $verify)
                    Toggle("Update the catalog after copying", isOn: $indexAfter)
                    if !driveMode {
                        Toggle("Eject the card when copies are verified", isOn: $ejectSource).disabled(sourceVolume == nil)
                    }
                }
            }
            .formStyle(.grouped)
            Divider()
            HStack {
                Text(blocker ?? "\(pickedFiles.formatted()) files · \(Fmt.bytes(pickedBytes)) to \(chosen.count) drive\(chosen.count == 1 ? "" : "s")")
                    .font(.callout).foregroundStyle(.secondary)
                Spacer()
                Button("Cancel") { model.closeCopy() }.keyboardShortcut(.cancelAction)
                Button("Start Copy") { start() }.keyboardShortcut(.defaultAction).disabled(blocker != nil)
            }
            .padding(14)
        }
        .frame(maxWidth: 680)
        .frame(maxWidth: .infinity)
        .onAppear {
            if let c = model.copySource { pick(c.url, volume: c) }
            else if let p = ProcessInfo.processInfo.environment["DRIVESHELF_COPY_SOURCE"] { pick(URL(fileURLWithPath: p), volume: nil) }
        }
        .onChange(of: destinations.map(\.id), initial: true) { _, ids in
            // With no other drive connected, the Mac is the obvious destination.
            if chosen.isEmpty, ids.count == 1, Volumes.isThisMac(ids[0]) { chosen = [ids[0]] }
        }
    }

    // MARK: Sections

    private var sourceSection: some View {
        Section("Source") {
            if model.cards.isEmpty && sourceURL == nil {
                Text("Insert a camera card, or choose a folder.").foregroundStyle(.secondary)
            }
            ForEach(model.cards) { c in
                choiceRow(c.name, "sdcard", selected: sourceVolume?.id == c.id) { pick(c.url, volume: c) }
            }
            if let v = sourceVolume, driveMode {
                choiceRow(v.name, "externaldrive", selected: true) {}
            }
            if let u = sourceURL, sourceVolume == nil {
                choiceRow(u.lastPathComponent, "folder", selected: true) {}
            }
            Button("Choose Folder…") { chooseFolder() }
        }
    }

    @ViewBuilder private var datesSection: some View {
        if sourceURL != nil {
            Section {
                Picker("Copy", selection: $filterRaw) {
                    Text("All").tag(ShotFilter.all.rawValue)
                    Text("Video").tag(ShotFilter.video.rawValue)
                    Text("Photos").tag(ShotFilter.photo.rawValue)
                }
                .pickerStyle(.segmented)
                if let days {
                    if visibleDays.isEmpty {
                        Text(days.isEmpty ? "No files found." : "Nothing of this kind on the card.").foregroundStyle(.secondary)
                    }
                    ForEach(visibleDays) { d in
                        Toggle(isOn: Binding(get: { picked.contains(d.key) },
                                             set: { if $0 { picked.insert(d.key) } else { picked.remove(d.key) } })) {
                            HStack(alignment: .firstTextBaseline) {
                                VStack(alignment: .leading, spacing: 2) {
                                    Text(d.date.formatted(.dateTime.weekday(.abbreviated).day().month(.abbreviated).year()))
                                    Text(summary(d)).font(.caption).foregroundStyle(.secondary)
                                }
                                Spacer()
                                Text(Fmt.bytes(d.bytes(filter, flat: flat))).monospacedDigit().foregroundStyle(.secondary)
                            }
                        }
                    }
                } else {
                    HStack { ProgressView().controlSize(.small); Text("Reading shooting dates…").foregroundStyle(.secondary) }
                }
            } header: {
                HStack {
                    Text("Shooting dates")
                    Spacer()
                    if !visibleDays.isEmpty {
                        Button("All") { picked.formUnion(visibleDays.map(\.key)) }.buttonStyle(.link)
                        Button("None") { picked = [] }.buttonStyle(.link)
                    }
                }
            } footer: {
                Text("Nothing is copied until you tick a date.")
            }
        }
    }

    @ViewBuilder private var foldersSection: some View {
        Section {
            if let entries {
                if entries.isEmpty { Text("The drive is empty.").foregroundStyle(.secondary) }
                ForEach(entries) { e in
                    Toggle(isOn: Binding(get: { pickedEntries.contains(e.name) },
                                         set: { if $0 { pickedEntries.insert(e.name) } else { pickedEntries.remove(e.name) } })) {
                        HStack {
                            Label(e.name, systemImage: e.isDir ? "folder" : "doc")
                            Spacer()
                            if let b = e.bytes {
                                Text(e.isDir ? "\((e.files ?? 0).formatted()) files · \(Fmt.bytes(b))" : Fmt.bytes(b))
                                    .monospacedDigit().foregroundStyle(.secondary)
                            } else {
                                ProgressView().controlSize(.mini)
                            }
                        }
                    }
                }
            } else {
                HStack { ProgressView().controlSize(.small); Text("Reading folders…").foregroundStyle(.secondary) }
            }
        } header: {
            HStack {
                Text("Folders")
                Spacer()
                if let entries, !entries.isEmpty {
                    Button("All") { pickedEntries = Set(entries.map(\.name)) }.buttonStyle(.link)
                    Button("None") { pickedEntries = [] }.buttonStyle(.link)
                }
            }
        } footer: {
            Text("Folders are copied with everything inside, as they are. The originals stay; delete them yourself once the copies are verified.")
        }
    }

    private var intoSection: some View {
        Section {
            TextField("Into folder", text: $intoFolder, prompt: Text("top of the drive"))
            LabeledContent("Result") {
                VStack(alignment: .trailing, spacing: 2) {
                    let names = pickedEntryList.map(\.name)
                    if names.isEmpty { Text(cleanInto.isEmpty ? "/" : cleanInto + "/").foregroundStyle(.secondary) }
                    ForEach(names.prefix(4), id: \.self) { Text(cleanInto.isEmpty ? $0 : cleanInto + "/" + $0) }
                    if names.count > 4 { Text("and \(names.count - 4) more").foregroundStyle(.secondary) }
                }
            }
        } header: { Text("Folder") } footer: {
            Text("Leave empty to put the folders at the top of each drive. / makes subfolders.")
        }
    }

    private var destinationSection: some View {
        Section("Destinations") {
            if destinations.isEmpty { Text("Connect a drive to copy to.").foregroundStyle(.secondary) }
            ForEach(destinations) { v in
                Toggle(isOn: Binding(get: { chosen.contains(v.id) },
                                     set: { if $0 { chosen.insert(v.id) } else { chosen.remove(v.id) } })) {
                    HStack {
                        if v.isThisMac {
                            VStack(alignment: .leading, spacing: 1) {
                                Text(v.name)
                                Text(macFolder.isEmpty ? "~" : "~/" + macFolder).font(.caption).foregroundStyle(.secondary)
                            }
                            Button("Change…") { chooseMacFolder() }.controlSize(.small)
                        } else {
                            Text(v.name)
                        }
                        Spacer()
                        fitLabel(v)
                    }
                }
            }
        }
    }

    private var folderSection: some View {
        Section {
            Toggle("A folder for each shooting date", isOn: $perDay)
            TextField("Date", text: $template, prompt: Text("{date}"))
            TextField("Project", text: $project, prompt: Text("optional"))
            Toggle("Keep the card's folders", isOn: Binding(get: { !flat }, set: { flat = !$0 }))
            if flat {
                Toggle("Video in a video folder", isOn: $videoSubfolder)
                    .help("When a day has both photos and video, photos always go into photo/. Video stays at the top unless this is on.")
            }
            LabeledContent("Result") {
                VStack(alignment: .trailing, spacing: 2) {
                    if folders.isEmpty { Text(folderName(Date())).foregroundStyle(.secondary) }
                    ForEach(folders.prefix(4), id: \.self) { Text($0) }
                    if folders.count > 4 { Text("and \(folders.count - 4) more").foregroundStyle(.secondary) }
                }
            }
        } header: { Text("Folder") } footer: {
            Text((perDay ? "{date} is the shooting date" : "{date} is today")
                 + ". Also {year}, {month}, {day}, {source}; / makes subfolders. "
                 + (flat ? "Files go straight into the folder; a day with photos and video puts photos in photo/. Thumbnails and card indexes stay on the card."
                         : "The card's own folders, sidecars and indexes are copied as they are."))
        }
    }

    // MARK: Helpers

    private func summary(_ d: ShootDay) -> String {
        var parts: [String] = []
        if filter != .photo && d.videos > 0 { parts.append("\(d.videos) video\(d.videos == 1 ? "" : "s")") }
        if filter != .video && d.photos > 0 { parts.append("\(d.photos) photo\(d.photos == 1 ? "" : "s")") }
        if filter != .photo && d.audio > 0 { parts.append("\(d.audio) audio") }
        if let (a, b) = d.span(filter) {
            let t = Date.FormatStyle(date: .omitted, time: .shortened)
            parts.append(a == b ? a.formatted(t) : "\(a.formatted(t))–\(b.formatted(t))")
        }
        return parts.joined(separator: " · ")
    }

    private func choiceRow(_ name: String, _ icon: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack {
                Label(name, systemImage: icon)
                Spacer()
                if selected { Image(systemName: "checkmark").foregroundStyle(Color.accentColor) }
            }
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    @ViewBuilder private func fitLabel(_ v: VolumeInfo) -> some View {
        if picked.isEmpty {
            Text("\(Fmt.bytes(v.free)) free").foregroundStyle(.secondary)
        } else if v.free > pickedBytes {
            Text("fits · \(Fmt.bytes(v.free)) free").foregroundStyle(.green)
        } else {
            Text("needs \(Fmt.bytes(pickedBytes - v.free)) more").foregroundStyle(.red)
        }
    }

    private func pick(_ url: URL, volume: VolumeInfo?) {
        guard url != sourceURL else { return }
        sourceURL = url; sourceVolume = volume; days = nil; picked = []
        entries = nil; pickedEntries = []
        if driveMode { listTop(url, driveID: volume?.id); return }
        Task.detached {
            let d = ShootDates.scan(url)
            await MainActor.run { if sourceURL == url { days = d } }
        }
    }

    nonisolated private static let skipAtRoot: Set<String> = ["System Volume Information", "$RECYCLE.BIN", "RECYCLER", "lost+found"]

    /// Top-level folders with sizes: from the catalog when the drive is indexed, otherwise counted live.
    private func listTop(_ url: URL, driveID: String?) {
        let catalog = model.catalog
        Task.detached {
            let fm = FileManager.default
            let names = ((try? fm.contentsOfDirectory(atPath: url.path)) ?? [])
                .filter { !$0.hasPrefix(".") && !Self.skipAtRoot.contains($0) }
                .sorted { $0.localizedStandardCompare($1) == .orderedAscending }
            var known: [String: (Int64, Int)] = [:]
            if let driveID, let tree = try? catalog.folderTree(driveID: driveID) {
                for c in tree.children ?? [] { known[c.name] = (c.bytes, c.files) }
            }
            var list: [TopEntry] = names.map { n in
                var isDir: ObjCBool = false
                fm.fileExists(atPath: url.appendingPathComponent(n).path, isDirectory: &isDir)
                if !isDir.boolValue {
                    let size = (try? fm.attributesOfItem(atPath: url.appendingPathComponent(n).path)[.size] as? NSNumber)?.int64Value
                    return TopEntry(name: n, isDir: false, bytes: size ?? 0, files: 1)
                }
                return TopEntry(name: n, isDir: true, bytes: known[n]?.0, files: known[n]?.1)
            }
            let first = list
            await MainActor.run { if sourceURL == url { entries = first } }
            for i in list.indices where list[i].bytes == nil {
                let items = CopyEngine.sourceFiles(url.appendingPathComponent(list[i].name))
                list[i].bytes = items.reduce(0) { $0 + $1.size }
                list[i].files = items.count
                let snapshot = list
                await MainActor.run { if sourceURL == url { entries = snapshot } }
            }
        }
    }

    private func chooseMacFolder() {
        guard let home = model.thisMac?.url.standardizedFileURL else { return }
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true; panel.canChooseFiles = false; panel.canCreateDirectories = true
        panel.directoryURL = home.appendingPathComponent(macFolder); panel.prompt = "Copy Here"
        guard panel.runModal() == .OK, let u = panel.url?.standardizedFileURL else { return }
        if u.path == home.path { macFolder = ""; return }
        guard u.path.hasPrefix(home.path + "/") else {
            model.errorMessage = "Choose a folder inside your home folder."; return
        }
        macFolder = String(u.path.dropFirst(home.path.count + 1))
    }

    private func chooseFolder() {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true; panel.canChooseFiles = false; panel.allowsMultipleSelection = false
        panel.prompt = "Choose"
        if panel.runModal() == .OK, let u = panel.url { pick(u, volume: nil) }
    }

    private func start() {
        guard let src = sourceURL else { return }
        if driveMode { startDriveCopy(src); return }
        let items = plan
        let label = pickedDays.count == 1 ? pickedDays[0].key : "\(pickedDays.count) dates"
        model.startCopy(.init(source: src, sourceName: "\(sourceName) (\(label))", sourceVolume: sourceVolume,
                              destinations: destinations.filter { chosen.contains($0.id) }, items: items,
                              verify: verify, indexAfter: indexAfter, ejectSource: ejectSource && sourceVolume != nil))
        model.closeCopy()
    }

    private func startDriveCopy(_ src: URL) {
        let picks = pickedEntryList
        let into = cleanInto
        let dests = destinations.filter { chosen.contains($0.id) }
        let name = sourceName
        let label = picks.count == 1 ? picks[0].name : "\(picks.count) folders"
        let (v, idx) = (verify, indexAfter)
        let vol = sourceVolume
        preparing = true
        Task.detached {
            var items: [CopyEngine.CopyItem] = []
            for e in picks {
                let u = src.appendingPathComponent(e.name)
                if e.isDir {
                    for var it in CopyEngine.sourceFiles(u) { it.rel = e.name + "/" + it.rel; it.folder = into; items.append(it) }
                } else if let a = try? FileManager.default.attributesOfItem(atPath: u.path) {
                    var it = CopyEngine.CopyItem(url: u, rel: e.name, size: (a[.size] as? NSNumber)?.int64Value ?? 0,
                                                 modified: a[.modificationDate] as? Date, created: a[.creationDate] as? Date)
                    it.folder = into
                    items.append(it)
                }
            }
            let all = items
            await MainActor.run {
                preparing = false
                model.startCopy(.init(source: src, sourceName: "\(name) (\(label))", sourceVolume: vol, destinations: dests,
                                      items: all, verify: v, indexAfter: idx, ejectSource: false))
                model.closeCopy()
            }
        }
    }
}
