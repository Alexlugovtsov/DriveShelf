import Foundation

/// The catalog of every drive the user has ever connected and the files on it.
public final class Catalog: Sendable {
    public let db: Database
    public let url: URL

    /// `DRIVESHELF_CATALOG` overrides the location (tests, development).
    public static var defaultURL: URL {
        if let p = ProcessInfo.processInfo.environment["DRIVESHELF_CATALOG"], !p.isEmpty { return URL(fileURLWithPath: p) }
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        let dir = base.appendingPathComponent("DriveShelf", isDirectory: true)
        // Pre-1.0 builds were called Shelf; carry their catalog over once.
        let old = base.appendingPathComponent("Shelf", isDirectory: true)
        let fm = FileManager.default
        if !fm.fileExists(atPath: dir.path), fm.fileExists(atPath: old.appendingPathComponent("catalog.sqlite").path) {
            try? fm.moveItem(at: old, to: dir)
        }
        return dir.appendingPathComponent("catalog.sqlite")
    }

    public init(url: URL = Catalog.defaultURL) throws {
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        self.url = url
        db = try Database(path: url.path)
        try migrate()
    }

    private func migrate() throws {
        try db.executeScript("""
        create table if not exists drives(
          id text primary key, name text not null, serial text, model text, medium text default 'unknown',
          bus text, enclosure text, enclosure_name text, filesystem text,
          capacity integer default 0, free integer default 0, file_count integer default 0,
          grp text, color text, notes text,
          first_seen text, last_seen text, last_indexed text, health text default 'ok');
        create table if not exists files(
          id integer primary key, drive_id text not null references drives(id) on delete cascade,
          path text not null, name text not null, ext text, kind text, size integer, modified text,
          hash text, scan integer default 0, unique(drive_id, path));
        create index if not exists files_name on files(name collate nocase);
        create index if not exists files_size_name on files(size, name);
        create table if not exists jobs(
          id text primary key, kind text, title text, state text, detail text,
          started text, finished text, bytes integer default 0, files integer default 0);
        create table if not exists projects(
          id integer primary key, name text not null, notes text, color text, created text);
        create table if not exists project_items(
          id integer primary key, project_id integer not null references projects(id) on delete cascade,
          drive_id text not null, path text not null, is_folder integer not null default 1, added text,
          unique(project_id, drive_id, path));
        create table if not exists local_folders(
          drive_id text not null, path text not null, added text, primary key(drive_id, path));
        update drives set serial=null where serial is not null and trim(serial, '0 -_.F')='';
        """)
        try migrateProjects()
    }

    // MARK: Drives

    private func drive(from r: Row) -> Drive {
        Drive(id: r.text("id") ?? "", name: r.text("name") ?? "", serial: r.text("serial"), model: r.text("model"),
              medium: DriveMedium(rawValue: r.text("medium") ?? "") ?? .unknown, bus: r.text("bus"),
              enclosure: r.text("enclosure"), enclosureName: r.text("enclosure_name"), filesystem: r.text("filesystem"),
              capacity: r.int("capacity") ?? 0, free: r.int("free") ?? 0, fileCount: r.int("file_count") ?? 0,
              group: r.text("grp"), color: r.text("color"), notes: r.text("notes"),
              firstSeen: ISO.date(r.text("first_seen")), lastSeen: ISO.date(r.text("last_seen")),
              lastIndexed: ISO.date(r.text("last_indexed")),
              health: DriveHealth(rawValue: r.text("health") ?? "") ?? .ok)
    }

    public func drives() throws -> [Drive] {
        try db.query("select * from drives order by name collate nocase").map(drive(from:))
    }

    public func drive(id: String) throws -> Drive? {
        try db.query("select * from drives where id=?", [.text(id)]).first.map(drive(from:))
    }

    /// Records that a volume is connected now. Keeps the user's own fields (group, colour, notes).
    public func driveSeen(_ v: VolumeInfo, at now: Date = Date()) throws {
        let t = ISO.string(now)
        try db.execute("""
        insert into drives(id,name,serial,model,medium,bus,enclosure,enclosure_name,filesystem,capacity,free,first_seen,last_seen)
        values(?,?,?,?,?,?,?,?,?,?,?,?,?)
        on conflict(id) do update set name=excluded.name, serial=coalesce(excluded.serial,serial),
          model=coalesce(excluded.model,model),
          medium=case when excluded.medium='unknown' then medium else excluded.medium end,
          bus=excluded.bus, enclosure=excluded.enclosure, enclosure_name=excluded.enclosure_name,
          filesystem=excluded.filesystem, capacity=excluded.capacity, free=excluded.free, last_seen=excluded.last_seen
        """, [.text(v.id), .text(v.name), SQLValue(v.serial), SQLValue(v.model), .text(v.medium.rawValue),
              SQLValue(v.bus), SQLValue(v.enclosureID), SQLValue(v.enclosureName), SQLValue(v.filesystem),
              .int(v.capacity), .int(v.free), SQLValue(t), SQLValue(t)])
    }

    public func update(driveID: String, group: String?, color: String?, notes: String?) throws {
        try db.execute("update drives set grp=?, color=?, notes=? where id=?",
                       [SQLValue(group), SQLValue(color), SQLValue(notes), .text(driveID)])
    }

    public func setHealth(driveID: String, _ h: DriveHealth) throws {
        try db.execute("update drives set health=? where id=?", [.text(h.rawValue), .text(driveID)])
    }

    public func forget(driveID: String) throws {
        try db.execute("delete from drives where id=?", [.text(driveID)])
    }

    // MARK: Folders indexed on This Mac

    /// Folders (relative to the home folder) indexed on This Mac.
    public func localFolders(driveID: String) throws -> [String] {
        try db.query("select path from local_folders where drive_id=? order by path", [.text(driveID)]).compactMap { $0.text("path") }
    }

    /// Adds folders to index on This Mac. A folder inside one already listed is not added again;
    /// a folder that holds listed ones replaces them.
    public func addLocalFolders(driveID: String, _ paths: [String], at now: Date = Date()) throws {
        try db.transaction {
            var have = try localFolders(driveID: driveID)
            for raw in paths {
                let p = raw.split(separator: "/").joined(separator: "/")
                if p.isEmpty || have.contains(where: { p == $0 || p.hasPrefix($0 + "/") }) { continue }
                for inner in have where inner.hasPrefix(p + "/") {
                    try db.execute("delete from local_folders where drive_id=? and path=?", [.text(driveID), .text(inner)])
                }
                have.removeAll { $0.hasPrefix(p + "/") }
                try db.execute("insert or ignore into local_folders(drive_id,path,added) values(?,?,?)",
                               [.text(driveID), .text(p), SQLValue(ISO.string(now))])
                have.append(p)
            }
        }
    }

    public func removeLocalFolder(driveID: String, _ path: String) throws {
        try db.execute("delete from local_folders where drive_id=? and path=?", [.text(driveID), .text(path)])
    }

    // MARK: Files

    public struct ScannedFile: Sendable {
        public var path: String, size: Int64, modified: Date?
        public init(path: String, size: Int64, modified: Date?) { self.path = path; self.size = size; self.modified = modified }
    }

    /// Writes one batch of files found during scan number `scan`.
    public func upsertFiles(driveID: String, scan: Int64, _ files: [ScannedFile]) throws {
        try db.transaction {
            for f in files {
                let name = (f.path as NSString).lastPathComponent
                let ext = (name as NSString).pathExtension.lowercased()
                try db.execute("""
                insert into files(drive_id,path,name,ext,kind,size,modified,scan) values(?,?,?,?,?,?,?,?)
                on conflict(drive_id,path) do update set
                  hash=case when files.size=excluded.size and files.modified is excluded.modified then files.hash else null end,
                  size=excluded.size, modified=excluded.modified, kind=excluded.kind, scan=excluded.scan
                """, [.text(driveID), .text(f.path), .text(name), .text(ext), .text(MediaKind.from(ext: ext).rawValue),
                      .int(f.size), SQLValue(ISO.string(f.modified)), .int(scan)])
            }
        }
    }

    /// Ends a full scan: drops files that were not seen and updates the drive's counters.
    public func finishScan(driveID: String, scan: Int64, at now: Date = Date()) throws {
        try db.transaction {
            try db.execute("delete from files where drive_id=? and scan<>?", [.text(driveID), .int(scan)])
            try db.execute("""
            update drives set file_count=(select count(*) from files where drive_id=?), last_indexed=? where id=?
            """, [.text(driveID), SQLValue(ISO.string(now)), .text(driveID)])
        }
    }

    public func setHash(driveID: String, path: String, hash: String) throws {
        try db.execute("update files set hash=? where drive_id=? and path=?", [.text(hash), .text(driveID), .text(path)])
    }

    func fileRecord(from r: Row) -> FileRecord { file(from: r) }

    private func file(from r: Row) -> FileRecord {
        FileRecord(id: r.int("id") ?? 0, driveID: r.text("drive_id") ?? "", path: r.text("path") ?? "",
                   name: r.text("name") ?? "", kind: MediaKind(rawValue: r.text("kind") ?? "") ?? .other,
                   size: r.int("size") ?? 0, modified: ISO.date(r.text("modified")), hash: r.text("hash"))
    }

    /// Name search across every drive, connected or not. `*` and `?` work as wildcards.
    public func search(_ text: String, kind: MediaKind? = nil, limit: Int = 500) throws -> [FileRecord] {
        let q = text.trimmingCharacters(in: .whitespaces)
        guard !q.isEmpty else { return [] }
        let esc = q.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "%", with: "\\%")
            .replacingOccurrences(of: "_", with: "\\_").replacingOccurrences(of: "*", with: "%").replacingOccurrences(of: "?", with: "_")
        let pattern = (q.contains("*") || q.contains("?")) ? esc : "%\(esc)%"
        var sql = "select * from files where name like ? escape '\\'"
        var args: [SQLValue] = [.text(pattern)]
        if let kind { sql += " and kind=?"; args.append(.text(kind.rawValue)) }
        sql += " order by name collate nocase, size desc limit ?"
        args.append(.int(Int64(limit)))
        return try db.query(sql, args).map(file(from:))
    }

    /// Other copies of the same file: same hash, or same name and size when hashes are missing.
    public func copies(of f: FileRecord) throws -> [FileRecord] {
        try db.query("""
        select * from files where id<>? and size=? and
          ((hash is not null and hash=?) or (name=? collate nocase))
        """, [.int(f.id), .int(f.size), SQLValue(f.hash), .text(f.name)]).map(file(from:))
    }

    public func kindStats(driveID: String) throws -> [KindStat] {
        try db.query("select kind, count(*) n, sum(size) b from files where drive_id=? group by kind order by b desc",
                     [.text(driveID)]).map {
            KindStat(kind: MediaKind(rawValue: $0.text("kind") ?? "") ?? .other, count: $0.int("n") ?? 0, bytes: $0.int("b") ?? 0)
        }
    }

    /// How much of this drive's media also exists on each other drive (name + size match, files over 1 MB).
    public func overlaps(driveID: String) throws -> [OverlapStat] {
        try db.query("""
        select o.drive_id d, dr.name n, sum(a.size) b, count(*) c
        from files a join files o on o.size=a.size and o.name=a.name collate nocase and o.drive_id<>a.drive_id
        join drives dr on dr.id=o.drive_id
        where a.drive_id=? and a.size>1048576
        group by o.drive_id order by b desc limit 8
        """, [.text(driveID)]).map {
            OverlapStat(driveID: $0.text("d") ?? "", driveName: $0.text("n") ?? "", bytes: $0.int("b") ?? 0, files: $0.int("c") ?? 0)
        }
    }

    /// Total bytes that exist on more than one drive (name + size match, files over 1 MB).
    public func duplicateBytes() throws -> Int64 {
        try db.query("""
        select coalesce(sum(size*(n-1)),0) b from (
          select size, count(distinct drive_id) n from files where size>1048576 group by name collate nocase, size having n>1)
        """).first?.int("b") ?? 0
    }

    public struct DuplicateGroup: Sendable, Identifiable, Hashable {
        public var id: String { "\(name)|\(size)" }
        public var name: String
        public var size: Int64
        public var copies: Int
        public var driveIDs: [String]
        public var wasted: Int64 { size * Int64(max(0, driveIDs.count - 1)) }
    }

    /// Media files (over 1 MB) that exist on more than one drive, biggest waste first.
    public func duplicateGroups(limit: Int = 2000) throws -> [DuplicateGroup] {
        try db.query("""
        select name, size, count(*) n, group_concat(distinct drive_id) ds, count(distinct drive_id) dn
        from files where size>1048576 group by name collate nocase, size having dn>1
        order by size*(dn-1) desc limit ?
        """, [.int(Int64(limit))]).map {
            DuplicateGroup(name: $0.text("name") ?? "", size: $0.int("size") ?? 0, copies: Int($0.int("n") ?? 0),
                           driveIDs: ($0.text("ds") ?? "").split(separator: ",").map(String.init))
        }
    }

    /// Every copy of one duplicate group.
    public func files(named name: String, size: Int64) throws -> [FileRecord] {
        try db.query("select * from files where name=? collate nocase and size=? order by drive_id, path",
                     [.text(name), .int(size)]).map(file(from:))
    }

    /// Folder tree of a drive, from the catalog (works with the drive unplugged).
    public func folderTree(driveID: String) throws -> FolderNode {
        let b = FolderNode.Builder(name: "", path: "")
        for r in try db.query("select path, size, modified from files where drive_id=?", [.text(driveID)]) {
            guard let path = r.text("path") else { continue }
            b.add(components: path.split(separator: "/").dropLast().map(String.init), size: r.int("size") ?? 0, modified: r.text("modified"))
        }
        return b.build()
    }

    /// Folder trees of every drive in one pass over the catalog, keyed by drive id.
    public func allFolderTrees() throws -> [String: FolderNode] {
        var builders: [String: FolderNode.Builder] = [:]
        for r in try db.query("select drive_id, path, size, modified from files") {
            guard let id = r.text("drive_id"), let path = r.text("path") else { continue }
            let b = builders[id] ?? FolderNode.Builder(name: "", path: "")
            builders[id] = b
            b.add(components: path.split(separator: "/").dropLast().map(String.init), size: r.int("size") ?? 0, modified: r.text("modified"))
        }
        return builders.mapValues { $0.build() }
    }

    /// Files directly inside one folder of a drive ("" = the top level), by name.
    public func files(driveID: String, inFolder folder: String) throws -> [FileRecord] {
        let rows: [Row]
        if folder.isEmpty {
            rows = try db.query("select * from files where drive_id=? and instr(path, '/')=0", [.text(driveID)])
        } else {
            // "folder/" <= path < "folder0" ('0' follows '/'), served by the (drive_id, path) index.
            rows = try db.query("select * from files where drive_id=? and path>=? and path<?",
                                [.text(driveID), .text(folder + "/"), .text(folder + "0")])
        }
        let prefix = folder.isEmpty ? 0 : folder.count + 1
        return rows.map(file(from:))
            .filter { !$0.path.dropFirst(prefix).contains("/") }
            .sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
    }

    public func nextScanNumber() -> Int64 { Int64(Date().timeIntervalSince1970 * 1000) }
}

/// A folder with the total size and file count of everything under it.
public struct FolderNode: Sendable, Identifiable, Hashable {
    public var id: String { path }
    public var name: String
    public var path: String
    public var bytes: Int64
    public var files: Int
    public var children: [FolderNode]?   // nil for a folder without subfolders (OutlineGroup convention)
    public var oldest: Date? = nil       // earliest modification date of a file inside

    /// Year in the name ("2026-10-03-Japan", "2026 Japan", "Trip_2025"), else of the oldest file inside.
    public var year: Int? { FolderNode.yearInName(name) ?? oldest.map { Calendar(identifier: .gregorian).component(.year, from: $0) } }

    /// A leading date ("2026-10-03", "2026_10", "2026 …") or a standalone 19xx/20xx anywhere in the name.
    public static func yearInName(_ name: String) -> Int? {
        let chars = Array(name)
        var i = 0
        while i + 4 <= chars.count {
            let w = chars[i..<i + 4]
            let before = i == 0 ? nil : chars[i - 1], after = i + 4 < chars.count ? chars[i + 4] : nil
            if w.allSatisfy(\.isASCIIDigit), before.map({ !$0.isASCIIDigit }) ?? true, after.map({ !$0.isASCIIDigit }) ?? true,
               let y = Int(String(w)), (1980...2099).contains(y) {
                return y
            }
            i += 1
        }
        return nil
    }

    /// True when the name starts with a date, like camera-day and project folders do.
    public var isDated: Bool {
        let c = Array(name.prefix(5))
        return c.count >= 4 && c[0..<4].allSatisfy(\.isASCIIDigit) && (c.count == 4 || !c[4].isASCIIDigit) && FolderNode.yearInName(String(c[0..<4])) != nil
    }

    /// The folders a person thinks of as "projects": the top-level folders, except that a folder
    /// holding dated folders (a backup or archive container) is replaced by what is inside it.
    public func projectFolders() -> [FolderNode] {
        var out: [FolderNode] = []
        func visit(_ n: FolderNode, top: Bool) {
            let kids = n.children ?? []
            if !n.isDated, kids.contains(where: \.isDated) {
                for k in kids { visit(k, top: false) }
            } else if top || n.isDated || !kids.isEmpty || n.files > 0 {
                out.append(n)
            }
        }
        for c in children ?? [] { visit(c, top: true) }
        return out
    }

    final class Builder {
        let name: String, path: String
        var bytes: Int64 = 0, files = 0
        var oldest: String?
        var kids: [String: Builder] = [:]
        init(name: String, path: String) { self.name = name; self.path = path }
        func add(components: [String], size: Int64, modified: String? = nil) {
            bytes += size; files += 1
            if let m = modified, oldest == nil || m < oldest! { oldest = m }
            guard let first = components.first else { return }
            let child = kids[first] ?? Builder(name: first, path: path.isEmpty ? first : path + "/" + first)
            kids[first] = child
            child.add(components: Array(components.dropFirst()), size: size, modified: modified)
        }
        func build() -> FolderNode {
            let c = kids.values.map { $0.build() }.sorted { $0.name.localizedStandardCompare($1.name) == .orderedAscending }
            return FolderNode(name: name, path: path, bytes: bytes, files: files, children: c.isEmpty ? nil : c, oldest: ISO.date(oldest))
        }
    }
}

extension Character {
    var isASCIIDigit: Bool { isASCII && isNumber }
}
