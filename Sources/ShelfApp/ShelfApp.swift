import ShelfCore
import SwiftUI

@main
struct ShelfApp: App {
    @State private var model = AppModel()

    var body: some Scene {
        Window("DriveShelf", id: "main") {
            MainView()
                .environment(model)
                .frame(minWidth: 820, minHeight: 520)
        }
        .commands {
            CommandGroup(after: .newItem) {
                Button("New Copy…") { model.newCopy(from: model.cards.first) }.keyboardShortcut("n")
            }
        }

        MenuBarExtra {
            MenuBarView().environment(model)
        } label: {
            Image(systemName: model.jobs.contains { $0.state == .running } ? "externaldrive.fill.badge.timemachine" : "externaldrive")
        }
        .menuBarExtraStyle(.window)
    }
}

struct MenuBarView: View {
    @Environment(AppModel.self) private var model
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        let on = model.drives.filter { model.isConnected($0) && !Volumes.isThisMac($0.id) }
        VStack(alignment: .leading, spacing: 10) {
            ForEach(on.filter(model.isStale)) { d in
                VStack(alignment: .leading, spacing: 4) {
                    Text("\(d.name) connected").font(.headline)
                    Text(d.lastIndexed == nil ? "Not in the catalog yet" : "Last indexed \(Fmt.ago(d.lastIndexed))")
                        .font(.caption).foregroundStyle(.secondary)
                    HStack { Spacer(); Button("Update Index") { model.index(d) }.buttonStyle(.borderedProminent) }
                }
                .padding(10)
                .background(RoundedRectangle(cornerRadius: 8).fill(.quinary))
            }
            ForEach(model.jobs.filter(\.isActive)) { j in
                VStack(alignment: .leading, spacing: 4) {
                    Text(j.title).lineLimit(1)
                    if let f = j.fraction { ProgressView(value: f) }
                    if let speed = j.speed { Text(speed).font(.caption).monospacedDigit() }
                    Text(j.detail).font(.caption).foregroundStyle(.secondary).lineLimit(1)
                }
            }
            if !model.cards.isEmpty {
                Button { open(); model.newCopy(from: model.cards.first) } label: {
                    Label("Copy \(model.cards.map(\.name).joined(separator: ", "))…", systemImage: "sdcard")
                }
            }
            Divider()
            HStack {
                Text("\(on.count) drive\(on.count == 1 ? "" : "s") connected").foregroundStyle(.secondary)
                Spacer()
                Menu("Eject All") {
                    Button("Eject All") { model.ejectAll() }
                    Button("Unmount All") { model.ejectAll(unmountOnly: true) }
                } primaryAction: { model.ejectAll() }
                .fixedSize()
                .disabled(on.isEmpty && model.cards.isEmpty)
            }
            HStack {
                Button("Open DriveShelf") { open() }
                Spacer()
                Button("Quit") { NSApplication.shared.terminate(nil) }
            }
        }
        .padding(14)
        .frame(width: 300)
    }

    private func open() {
        openWindow(id: "main")
        NSApplication.shared.activate(ignoringOtherApps: true)
    }
}
