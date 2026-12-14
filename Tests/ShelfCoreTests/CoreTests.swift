import Foundation
import Testing
@testable import ShelfCore

func tempDir(_ name: String = UUID().uuidString) throws -> URL {
    let u = FileManager.default.temporaryDirectory.appendingPathComponent("shelf-tests").appendingPathComponent(name)
    try FileManager.default.createDirectory(at: u, withIntermediateDirectories: true)
    return u
}

func write(_ data: Data, to url: URL) throws {
    try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
    try data.write(to: url)
}

@Suite struct XXHashTests {
    // Reference values from `xxhsum -H1`.
    @Test func knownVectors() {
        #expect(XXHash64.hash(Data()) == "ef46db3751d8e999")
        #expect(XXHash64.hash(Data("abc".utf8)) == "44bc2cf5ad770999")
        let pattern = Data((0..<5).flatMap { _ in (0..<256).map { UInt8($0) } })
        #expect(XXHash64.hash(pattern) == "afc184ad7938a354")
    }

    @Test func streamingMatchesOneShot() {
        let data = Data((0..<10_000).map { UInt8(truncatingIfNeeded: $0 &* 31) })
        for split in [1, 7, 31, 32, 33, 4096] {
            var h = XXHash64()
            var i = 0
            while i < data.count { let j = min(data.count, i + split); h.update(data[i..<j]); i = j }
            #expect(h.hexDigest == XXHash64.hash(data))
        }
    }
}

@Suite struct CatalogTests {
    func vol(_ id: String, _ name: String, root: URL) -> VolumeInfo {
        VolumeInfo(id: id, name: name, url: root, capacity: 1_000_000_000, free: 400_000_000)
    }

    @Test func indexSearchAndRescan() throws {
        let dir = try tempDir()
        let cat = try Catalog(url: dir.appendingPathComponent("c.sqlite"))
        let root = dir.appendingPathComponent("vol")
        try write(Data(repeating: 1, count: 2_000_000), to: root.appendingPathComponent("DCIM/C0001.MP4"))
        try write(Data(repeating: 2, count: 10), to: root.appendingPathComponent("notes.txt"))
        try write(Data(repeating: 3, count: 10), to: root.appendingPathComponent("CacheClip/junk.bin"))

        let v = vol("UUID-A", "Archive A", root: root)
        let r = try Indexer(catalog: cat).index(volume: v)
        #expect(r.files == 2)
        let d = try #require(try cat.drive(id: "UUID-A"))
        #expect(d.fileCount == 2)
        #expect(d.capacity == 1_000_000_000)

        let hits = try cat.search("c0001")
        #expect(hits.map(\.path) == ["DCIM/C0001.MP4"])
        #expect(hits.first?.kind == .video)
        #expect(try cat.search("C*.mp4").count == 1)

        try FileManager.default.removeItem(at: root.appendingPathComponent("notes.txt"))
        try Indexer(catalog: cat).index(volume: v)
        #expect(try cat.drive(id: "UUID-A")?.fileCount == 1)
    }

    @Test func userFieldsSurviveReconnect() throws {
        let dir = try tempDir()
        let cat = try Catalog(url: dir.appendingPathComponent("c.sqlite"))
        try cat.driveSeen(vol("U1", "Old name", root: dir))
        try cat.update(driveID: "U1", group: "Archive", color: "blue", notes: "shelf 2")
        try cat.driveSeen(vol("U1", "New name", root: dir))
        let d = try #require(try cat.drive(id: "U1"))
        #expect(d.name == "New name")
        #expect(d.group == "Archive")
        #expect(d.notes == "shelf 2")
    }

    @Test func overlapsAcrossDrives() throws {
        let dir = try tempDir()
        let cat = try Catalog(url: dir.appendingPathComponent("c.sqlite"))
        let a = dir.appendingPathComponent("a"), b = dir.appendingPathComponent("b")
        let big = Data(repeating: 7, count: 3_000_000)
        try write(big, to: a.appendingPathComponent("x/A001.MOV"))
        try write(big, to: b.appendingPathComponent("backup/A001.MOV"))
        try Indexer(catalog: cat).index(volume: vol("A", "Disk A", root: a))
        try Indexer(catalog: cat).index(volume: vol("B", "Disk B", root: b))
        let o = try cat.overlaps(driveID: "A")
        #expect(o.first?.driveName == "Disk B")
        let groups = try cat.duplicateGroups()
        #expect(groups.count == 1 && groups[0].name == "A001.MOV" && Set(groups[0].driveIDs) == ["A", "B"])
        #expect(try cat.files(named: "a001.mov", size: 3_000_000).count == 2)
        let tree = try cat.folderTree(driveID: "B")
        #expect(tree.files == 1 && tree.children?.first?.name == "backup" && tree.children?.first?.bytes == 3_000_000)
        #expect(o.first?.bytes == 3_000_000)
        #expect(try cat.duplicateBytes() == 3_000_000)
        let f = try #require(try cat.search("A001").first)
        #expect(try cat.copies(of: f).count == 1)
    }

    @Test func folderFilesAndAllTrees() throws {
        let dir = try tempDir()
        let cat = try Catalog(url: dir.appendingPathComponent("c.sqlite"))
        let a = dir.appendingPathComponent("a")
        for p in ["P/one.mov", "P/two.mov", "P/sub/three.mov", "P0/x.mov", "top.txt"] {
            try write(Data(repeating: 1, count: 10), to: a.appendingPathComponent(p))
        }
        try Indexer(catalog: cat).index(volume: vol("A", "Disk A", root: a))
        #expect(try cat.files(driveID: "A", inFolder: "P").map(\.name) == ["one.mov", "two.mov"])
        #expect(try cat.files(driveID: "A", inFolder: "").map(\.name) == ["top.txt"])
        let all = try cat.allFolderTrees()
        #expect(all["A"]?.files == 5 && all["A"]?.oldest != nil)
    }

    @Test func projectsGroupFoldersAcrossDrives() throws {
        let dir = try tempDir()
        let cat = try Catalog(url: dir.appendingPathComponent("c.sqlite"))
        let a = dir.appendingPathComponent("a"), b = dir.appendingPathComponent("b")
        for p in ["Japan/day1/A.mov", "Japan/day2/B.mov", "Japan0/x.mov"] { try write(Data(repeating: 1, count: 10), to: a.appendingPathComponent(p)) }
        try write(Data(repeating: 2, count: 30), to: b.appendingPathComponent("Edit/japan.drp"))
        try Indexer(catalog: cat).index(volume: vol("A", "Disk A", root: a))
        try Indexer(catalog: cat).index(volume: vol("B", "Disk B", root: b))

        let id = try cat.createProject(name: "  Japan 2026 ")
        #expect(try cat.projects().map(\.name) == ["Japan 2026"])
        #expect(try cat.addToProject(id, driveID: "A", path: "Japan/day1/A.mov", isFolder: false))
        #expect(try cat.addToProject(id, driveID: "A", path: "Japan", isFolder: true))      // replaces the file inside it
        #expect(try !cat.addToProject(id, driveID: "A", path: "Japan/day2", isFolder: true)) // already inside Japan
        #expect(try cat.addToProject(id, driveID: "B", path: "Edit/japan.drp", isFolder: false))
        #expect(try cat.addToProject(id, driveID: "B", path: "Gone", isFolder: true))

        let items = try cat.projectItems(id)
        #expect(items.map(\.path) == ["Japan", "Edit/japan.drp", "Gone"])
        #expect(items[0].files == 2 && items[0].bytes == 20)   // Japan0 is not inside Japan
        #expect(items[1].bytes == 30 && items[1].found)
        #expect(!items[2].found)
        #expect(try cat.projects().first?.itemCount == 3)
        #expect(try cat.projects(containing: "A", path: "Japan/day2/B.mov") == [id])
        #expect(try cat.projects(containing: "A", path: "Japan0/x.mov").isEmpty)

        let tree = try cat.folderTree(driveID: "A", under: "Japan")
        #expect(tree.files == 2 && tree.children?.map(\.path) == ["Japan/day1", "Japan/day2"])

        try cat.removeFromProject(itemID: items[2].id)
        try cat.renameProject(id, to: "Japan")
        #expect(try cat.projects().first?.name == "Japan" && cat.projects().first?.itemCount == 2)
        try cat.deleteProject(id)
        #expect(try cat.projects().isEmpty)
        #expect(try cat.db.query("select count(*) n from project_items").first?.int("n") == 0)
        #expect(try cat.drive(id: "A")?.fileCount == 3)        // deleting a project leaves the files alone
    }

    @Test func projectBackupsCostAndFinal() throws {
        let dir = try tempDir()
        let cat = try Catalog(url: dir.appendingPathComponent("c.sqlite"))
        let a = dir.appendingPathComponent("a"), b = dir.appendingPathComponent("b"), c = dir.appendingPathComponent("c")
        try write(Data(repeating: 1, count: 10), to: a.appendingPathComponent("Japan/A.mov"))
        try write(Data(repeating: 1, count: 10), to: b.appendingPathComponent("backup/Japan/A.mov"))
        try write(Data(repeating: 1, count: 4), to: c.appendingPathComponent("Japan/A.mov"))
        try write(Data(repeating: 1, count: 10), to: a.appendingPathComponent("Old/Japan/A.mov"))
        try write(Data(repeating: 9, count: 50), to: c.appendingPathComponent("Export/Japan final.mp4"))
        for (id, root) in [("A", a), ("B", b), ("C", c)] { try Indexer(catalog: cat).index(volume: vol(id, "Disk \(id)", root: root)) }

        let p = try cat.createProject(name: "Japan")
        try cat.addToProject(p, driveID: "A", path: "Japan", isFolder: true)
        try cat.addToProject(p, driveID: "B", path: "backup/Japan", isFolder: true)   // same name on another drive → backup
        try cat.addToProject(p, driveID: "C", path: "Japan", isFolder: true)
        try cat.addToProject(p, driveID: "A", path: "Old/Japan", isFolder: true)      // same drive → not linked
        var items = try cat.projectItems(p)
        func item(_ d: String, _ path: String) -> ProjectItem { items.first { $0.driveID == d && $0.path == path }! }
        let orig = item("A", "Japan")
        #expect(orig.backupOf == nil && item("B", "backup/Japan").backupOf == orig.id && item("C", "Japan").backupOf == orig.id)
        #expect(item("A", "Old/Japan").backupOf == nil)
        #expect(item("B", "backup/Japan").backupState(original: orig) == .ok)
        #expect(item("C", "Japan").backupState(original: orig) == .differs)

        try cat.setBackup(itemID: item("A", "Old/Japan").id, of: item("C", "Japan").id)    // attaches to the group's original
        items = try cat.projectItems(p)
        #expect(item("A", "Old/Japan").backupOf == orig.id && item("A", "Old/Japan").backupState(original: orig) == .sameDrive)

        try cat.makeOriginal(itemID: item("B", "backup/Japan").id)
        items = try cat.projectItems(p)
        let newOrig = item("B", "backup/Japan")
        #expect(newOrig.backupOf == nil)
        #expect(Set(items.filter { $0.id != newOrig.id }.map(\.backupOf)) == [newOrig.id])

        try cat.setBackup(itemID: newOrig.id, of: item("A", "Japan").id)                 // swap back through the API
        items = try cat.projectItems(p)
        #expect(item("A", "Japan").backupOf == nil && item("B", "backup/Japan").backupOf == item("A", "Japan").id)

        try cat.removeFromProject(itemID: item("A", "Japan").id)                         // backups become originals
        #expect(try cat.projectItems(p).allSatisfy { $0.backupOf == nil })

        try cat.setCost(p, " 1 500 € ")
        try cat.setFinal(p, driveID: "C", path: "Export/Japan final.mp4")
        let pr = try #require(try cat.projects().first)
        #expect(pr.cost == "1 500 €" && pr.finalDriveID == "C" && pr.finalPath == "Export/Japan final.mp4")
        #expect(try cat.fileInfo(driveID: "C", path: "Export/Japan final.mp4")?.size == 50)
        try cat.setCost(p, ""); try cat.setFinal(p, driveID: nil, path: nil)
        #expect(try cat.projects().first.map { $0.cost == nil && $0.finalPath == nil } == true)
    }

    @Test func projectFoldersAndYears() {
        func n(_ name: String, _ kids: [FolderNode]? = nil, files: Int = 1) -> FolderNode {
            FolderNode(name: name, path: name, bytes: 1, files: files, children: kids)
        }
        #expect(FolderNode.yearInName("2026-10-03-Japan") == 2026)
        #expect(FolderNode.yearInName("Trip_2025") == 2025)
        #expect(FolderNode.yearInName("C0001") == nil)
        #expect(FolderNode.yearInName("20261003") == nil)
        #expect(n("2026-10-03-Japan").isDated && !n("Japan 2026").isDated)

        let root = n("", [
            n("_from-4TB1", [n("2026-10-03-Japan"), n("2026-10-04-Japan"), n("misc")]),
            n("2025-05-18-Wine", [n("A7S3")]),
            n("CroftMotion", [n("japan")]),
        ])
        #expect(root.projectFolders().map(\.name) == ["2026-10-03-Japan", "2026-10-04-Japan", "misc", "2025-05-18-Wine", "CroftMotion"])
        let old = FolderNode(name: "Stuff", path: "Stuff", bytes: 1, files: 1, children: nil,
                             oldest: ISO8601DateFormatter().date(from: "2019-06-01T00:00:00Z"))
        #expect(old.year == 2019)
    }
}

@Suite struct CopyEngineTests {
    @Test func copiesToTwoDestinationsAndVerifies() async throws {
        let dir = try tempDir()
        let src = dir.appendingPathComponent("card")
        let payload = Data((0..<20_000_000).map { UInt8(truncatingIfNeeded: $0 &* 7) })
        try write(payload, to: src.appendingPathComponent("PRIVATE/M4ROOT/CLIP/C0001.MP4"))
        try write(Data("hello".utf8), to: src.appendingPathComponent("DCIM/IMG_0001.JPG"))
        try write(Data("x".utf8), to: src.appendingPathComponent(".hidden"))

        let d1 = dir.appendingPathComponent("disk1/2026-12-09_CARD"), d2 = dir.appendingPathComponent("disk2/2026-12-09_CARD")
        var engine = CopyEngine(); engine.chunkSize = 1 << 20
        let report = try await engine.run(source: src, destinations: [d1, d2])
        #expect(report.ok)
        #expect(report.files.count == 2)
        for d in [d1, d2] {
            let got = try Data(contentsOf: d.appendingPathComponent("PRIVATE/M4ROOT/CLIP/C0001.MP4"))
            #expect(got == payload)
            #expect(!FileManager.default.fileExists(atPath: d.appendingPathComponent(".hidden").path))
            let manifest = try String(contentsOf: d.appendingPathComponent(report.manifestName), encoding: .utf8)
            #expect(manifest.contains("\(XXHash64.hash(payload))  PRIVATE/M4ROOT/CLIP/C0001.MP4"))
        }

        // Second run finds identical files and skips them.
        let again = try await engine.run(source: src, destinations: [d1, d2])
        #expect(again.ok)
        #expect(again.files.allSatisfy { $0.skippedExisting })
    }

    @Test func reportsUnwritableDestination() async throws {
        let dir = try tempDir()
        let src = dir.appendingPathComponent("card")
        try write(Data("abc".utf8), to: src.appendingPathComponent("a.MP4"))
        let good = dir.appendingPathComponent("good"), ro = dir.appendingPathComponent("ro")
        try FileManager.default.createDirectory(at: ro, withIntermediateDirectories: true)
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: ro.path)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: ro.path) }
        let report = try await CopyEngine().run(source: src, destinations: [good, ro])
        #expect(!report.ok)
        #expect(report.failures.contains { $0.destination.hasPrefix(ro.path) })
        #expect(FileManager.default.fileExists(atPath: good.appendingPathComponent("a.MP4").path))
    }

    @Test func folderTemplate() {
        var c = DateComponents(); c.year = 2026; c.month = 12; c.day = 9; c.hour = 14; c.minute = 5
        let d = Calendar(identifier: .gregorian).date(from: c)!
        #expect(FolderTemplate.render("{date}_{source}", source: "CARD_A", date: d) == "2026-12-09_CARD_A")
        #expect(FolderTemplate.render("{year}/{month}-{day} {time}", source: "x", date: d) == "2026/12-09 1405")
        #expect(FolderTemplate.render("{source}", source: "A:B", date: d) == "A-B")
    }
}

@Suite struct ResourceLockTests {
    @Test func sameEnclosureRunsOneAtATime() async {
        let lock = ResourceLock()
        await lock.acquire(["usb:1"])
        let order = OrderBox()
        let waiter = Task {
            await lock.acquire(["usb:1"])
            await order.add("second")
            await lock.release(["usb:1"])
        }
        await lock.acquire(["usb:2"])   // other enclosure is free
        await order.add("other")
        try? await Task.sleep(nanoseconds: 50_000_000)
        await order.add("first-done")
        await lock.release(["usb:1"])
        await waiter.value
        #expect(await order.items == ["other", "first-done", "second"])
    }
}

actor OrderBox {
    var items: [String] = []
    func add(_ s: String) { items.append(s) }
}

@Suite struct ShootDateTests {
    func day(_ y: Int, _ m: Int, _ d: Int, _ h: Int = 12) -> Date {
        var c = DateComponents(); c.year = y; c.month = m; c.day = d; c.hour = h
        return Calendar.current.date(from: c)!
    }

    func card() throws -> URL {
        let card = try tempDir().appendingPathComponent("card")
        let fm = FileManager.default
        func put(_ rel: String, _ bytes: Int, _ t: Date) throws {
            let u = card.appendingPathComponent(rel)
            try write(Data(repeating: 9, count: bytes), to: u)
            try fm.setAttributes([.creationDate: t, .modificationDate: t], ofItemAtPath: u.path)
        }
        try put("PRIVATE/M4ROOT/CLIP/C0001.MP4", 1000, day(2026, 12, 7, 23))
        try put("PRIVATE/M4ROOT/CLIP/C0001M01.XML", 10, day(2026, 12, 9))          // sidecar next to its clip
        try put("PRIVATE/M4ROOT/THMBNL/20261207_C0001T01.JPG", 5, day(2026, 12, 7)) // thumbnail elsewhere
        try put("PRIVATE/M4ROOT/CLIP/C0002.MP4", 2000, day(2026, 12, 8, 9))
        try put("PRIVATE/M4ROOT/MEDIAPRO.XML", 50, day(2026, 12, 8, 10))            // card index
        try put("DCIM/100MSDCF/DSC00001.ARW", 300, day(2026, 12, 8, 11))
        try put("DCIM/101MSDCF/DSC00001.ARW", 400, day(2026, 12, 8, 12))            // same name, other folder
        try put("PRIVATE/M4ROOT/THMBNL/20261009_C2651T01.JPG", 5, day(2026, 10, 9)) // clip long gone
        return card
    }

    @Test func groupsByDayWithRoles() throws {
        let days = ShootDates.scan(try card())
        #expect(days.map(\.key) == ["2026-12-08", "2026-12-07"])
        let d7 = try #require(days.first { $0.key == "2026-12-07" })
        #expect(d7.videos == 1 && d7.photos == 0)
        #expect(Set(d7.files.map(\.item.rel)) == ["PRIVATE/M4ROOT/CLIP/C0001.MP4", "PRIVATE/M4ROOT/CLIP/C0001M01.XML",
                                                  "PRIVATE/M4ROOT/THMBNL/20261207_C0001T01.JPG"])
        let d8 = try #require(days.first { $0.key == "2026-12-08" })
        #expect(d8.videos == 1 && d8.photos == 2)
        #expect(d8.shots(.photo).count == 2 && d8.shots(.video).count == 1)
        #expect(d8.bytes(.photo, flat: true) == 700)
    }

    @Test func flatCopyPutsShotsInTheDateFolder() async throws {
        let days = ShootDates.scan(try card())
        let d7 = try #require(days.first { $0.key == "2026-12-07" })
        let d8 = try #require(days.first { $0.key == "2026-12-08" })

        let items = ShootDates.plan([d7, d8], filter: .all, flat: true)
        // The 8th has video and photos: photos go to photo/, video stays at the top.
        #expect(Set(items.map(\.dest)) == ["2026-12-07/C0001.MP4", "2026-12-07/C0001M01.XML",
                                            "2026-12-08/C0002.MP4", "2026-12-08/photo/DSC00001.ARW", "2026-12-08/photo/DSC00001-2.ARW"])
        let split = ShootDates.plan([d8], flat: true, videoSubfolder: true)
        #expect(Set(split.map(\.dest)) == ["2026-12-08/video/C0002.MP4", "2026-12-08/photo/DSC00001.ARW", "2026-12-08/photo/DSC00001-2.ARW"])

        let photos = ShootDates.plan([d8], filter: .photo, flat: true, project: "Wedding")
        #expect(Set(photos.map(\.dest)) == ["2026-12-08-Wedding/DSC00001.ARW", "2026-12-08-Wedding/DSC00001-2.ARW"])

        let root = try tempDir().appendingPathComponent("drive")
        let r = try await CopyEngine().run(items: ShootDates.plan([d7], filter: .video), roots: [root])
        #expect(r.ok)
        #expect(r.folders == ["2026-12-07"])
        let fm = FileManager.default
        #expect(fm.fileExists(atPath: root.appendingPathComponent("2026-12-07/C0001.MP4").path))
        #expect(fm.fileExists(atPath: root.appendingPathComponent("2026-12-07/C0001M01.XML").path))
        let manifest = try String(contentsOf: root.appendingPathComponent("2026-12-07").appendingPathComponent(r.manifestName), encoding: .utf8)
        #expect(manifest.contains("  C0001.MP4"))
    }

    @Test func keepCardFoldersCopiesSidecarsAndIndexes() {
        let days = (try? ShootDates.scan(card())) ?? []
        let d8 = days.first { $0.key == "2026-12-08" }!
        let items = ShootDates.plan([d8], flat: false)
        #expect(items.contains { $0.dest == "2026-12-08/PRIVATE/M4ROOT/MEDIAPRO.XML" })
        #expect(items.contains { $0.dest == "2026-12-08/DCIM/101MSDCF/DSC00001.ARW" })
    }

    @Test func folderNames() {
        let d = day(2026, 12, 9)
        #expect(ShootDates.folderName(dateTemplate: "{date}", project: "", source: "x", date: d) == "2026-12-09")
        #expect(ShootDates.folderName(dateTemplate: "{date}", project: " Spain ", source: "x", date: d) == "2026-12-09-Spain")
        #expect(ShootDates.folderName(dateTemplate: "{year}/{date}", project: "Spain", source: "x", date: d) == "2026/2026-12-09-Spain")
    }
}
@Suite struct CardRulesTests {
    @Test func whatCountsAsACard() {
        let gb: Int64 = 1_000_000_000
        // Zoom H6 card in the built-in slot: no DCIM, still a card.
        #expect(Volumes.looksLikeCard(rootNames: ["FOLDER01", "FOLDER02"], protocol: "Secure Digital", removable: true, capacity: 64 * gb))
        #expect(Volumes.looksLikeCard(rootNames: [], protocol: "USB", removable: true, capacity: 256 * gb))
        #expect(Volumes.looksLikeCard(rootNames: ["DCIM"], protocol: "USB", removable: false, capacity: 256 * gb))
        // External SSD with old footage folders is a drive, as is a big fixed disk.
        #expect(!Volumes.looksLikeCard(rootNames: ["2026-05-01-Project"], protocol: "USB", removable: false, capacity: 480 * gb))
        #expect(!Volumes.looksLikeCard(rootNames: ["DCIM"], protocol: "USB", removable: false, capacity: 4000 * gb))
    }

    @Test func leftoverThumbnailsDoNotMakeDates() throws {
        let card = try tempDir().appendingPathComponent("card")
        var c = DateComponents(); c.year = 2026; c.month = 10; c.day = 9; c.hour = 15
        let oct9 = Calendar.current.date(from: c)!
        let u = card.appendingPathComponent("PRIVATE/M4ROOT/THMBNL/20261009_C2651T01.JPG")
        try write(Data(repeating: 1, count: 100), to: u)
        try FileManager.default.setAttributes([.creationDate: oct9], ofItemAtPath: u.path)
        try write(Data(repeating: 1, count: 100), to: card.appendingPathComponent("PRIVATE/M4ROOT/CLIP/C2700.MP4"))
        let days = ShootDates.scan(card)
        #expect(days.count == 1)
        #expect(days.first?.files.contains { $0.item.rel.contains("C2651") } == false)
    }

    @Test func plainFolderWithoutMediaStillCopies() throws {
        let dir = try tempDir().appendingPathComponent("docs")
        try write(Data("a".utf8), to: dir.appendingPathComponent("notes.txt"))
        let days = ShootDates.scan(dir)
        #expect(days.count == 1)
        #expect(ShootDates.plan(days).count == 1)
    }
}

@Suite struct SpeedMeterTests {
    @Test func slidingWindow() {
        var m = SpeedMeter(window: 5)
        m.add(0, at: 0)
        #expect(m.bytesPerSecond == 0)
        for t in 1...10 { m.add(100, at: Double(t)) }          // 100 B/s
        #expect(abs(m.bytesPerSecond - 100) < 0.01)
        for t in 11...20 { m.add(400, at: Double(t)) }         // speeds up: old samples drop out
        #expect(abs(m.bytesPerSecond - 400) < 0.01)
        var p = CopyProgress(phase: .copying, bytesDone: 1000, bytesTotal: 5000, filesDone: 0, filesTotal: 1, currentFile: "")
        #expect(p.secondsLeft == nil)
        p.bytesPerSecond = 400
        #expect(p.secondsLeft == 10)
    }
}

@Suite struct ThisMacTests {
    @Test func indexesOnlyListedFolders() throws {
        let home = FileManager.default.temporaryDirectory.appendingPathComponent("ds-mac-\(UUID().uuidString)")
        let fm = FileManager.default
        for p in ["Movies/2026-12-14/a.mp4", "Movies/2026-12-14/photo/b.jpg", "Movies/other/c.mov", "Documents/secret.txt"] {
            let u = home.appendingPathComponent(p)
            try fm.createDirectory(at: u.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data(repeating: 1, count: 10).write(to: u)
        }
        let cat = try Catalog(url: home.appendingPathComponent(".cat.sqlite"))
        let mac = VolumeInfo(id: Volumes.thisMacPrefix + "TEST", name: "This Mac", url: home)
        #expect(mac.isThisMac)
        try cat.addLocalFolders(driveID: mac.id, ["Movies/2026-12-14/photo", "Movies/2026-12-14", "Movies/2026-12-14/photo"])
        #expect(try cat.localFolders(driveID: mac.id) == ["Movies/2026-12-14"])
        try Indexer(catalog: cat).index(volume: mac)
        #expect(try cat.search("*").map(\.path).sorted() == ["Movies/2026-12-14/a.mp4", "Movies/2026-12-14/photo/b.jpg"])
        // A listed folder that is gone is dropped, and so are its files.
        try fm.removeItem(at: home.appendingPathComponent("Movies/2026-12-14"))
        try Indexer(catalog: cat).index(volume: mac)
        #expect(try cat.localFolders(driveID: mac.id).isEmpty)
        #expect(try cat.search("*").isEmpty)
    }

    @Test func topFoldersOfACopy() {
        func item(_ folder: String, _ rel: String) -> CopyEngine.CopyItem {
            var i = CopyEngine.CopyItem(url: URL(fileURLWithPath: "/x/" + rel), rel: rel, size: 1); i.folder = folder; return i
        }
        let card = [item("2026-12-10", "a.mp4"), item("2026-12-10/photo", "b.jpg"), item("2026-12-11-Athens", "c.mp4")]
        #expect(CopyEngine.topFolders(of: card, under: "Movies") == ["Movies/2026-12-10", "Movies/2026-12-11-Athens"])
        #expect(CopyEngine.topFolders(of: [item("", "Project/x.mov")], under: "") == ["Project"])
        #expect(CopyEngine.topFolders(of: [item("", "loose.mov")], under: "Movies/In") == ["Movies/In"])
    }
}
