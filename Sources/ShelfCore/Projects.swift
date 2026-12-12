import Foundation

/// A named group of folders and files, which may sit on different drives.
public struct Project: Identifiable, Sendable, Hashable {
    public var id: Int64
    public var name: String
    public var notes: String?
    public var color: String?
    public var created: Date?
    public var itemCount: Int
    /// Free text: a fee, a budget ("1 500 €"). Optional.
    public var cost: String? = nil
    /// Where the finished film or export lives. Optional.
    public var finalDriveID: String? = nil
    public var finalPath: String? = nil
}

/// One folder or file in a project, with its size and file count as the catalog knows them now.
public struct ProjectItem: Identifiable, Sendable, Hashable {
    public var id: Int64
    public var projectID: Int64
    public var driveID: String
    public var path: String          // relative to the volume root; "" = the whole drive
    public var isFolder: Bool
    public var added: Date?
    /// Set when this item is a backup: the id of the item it backs up (the original).
    public var backupOf: Int64? = nil
    public var bytes: Int64 = 0
    public var files: Int = 0
    /// False when the catalog has nothing at this path any more (moved, deleted, or the drive was forgotten).
    public var found = false

    public var name: String { path.split(separator: "/").last.map(String.init) ?? "" }
    public var parent: String { path.split(separator: "/").dropLast().joined(separator: "/") }
}

/// How a backup compares with its original.
public enum BackupState: Sendable, Equatable {
    case ok            // another drive, same size and file count
    case differs       // another drive, but size or file count differ
    case sameDrive     // on the original's drive: does not protect against losing that drive
    case missing       // the backup or the original is not in the catalog
}

extension ProjectItem {
    public func backupState(original o: ProjectItem) -> BackupState {
        if !found || !o.found { return .missing }
        if driveID == o.driveID { return .sameDrive }
        return bytes == o.bytes && files == o.files ? .ok : .differs
    }
}

extension Catalog {
    func migrateProjects() throws {
        func add(_ table: String, _ column: String, _ decl: String) throws {
            let have = try db.query("pragma table_info(\(table))").compactMap { $0.text("name") }
            if !have.contains(column) { try db.execute("alter table \(table) add column \(column) \(decl)") }
        }
        try add("projects", "cost", "text")
        try add("projects", "final_drive_id", "text")
        try add("projects", "final_path", "text")
        try add("project_items", "backup_of", "integer references project_items(id) on delete set null")
    }

    public func projects() throws -> [Project] {
        try db.query("""
        select p.*, (select count(*) from project_items i where i.project_id=p.id) n
        from projects p order by p.name collate nocase
        """).map {
            Project(id: $0.int("id") ?? 0, name: $0.text("name") ?? "", notes: $0.text("notes"), color: $0.text("color"),
                    created: ISO.date($0.text("created")), itemCount: Int($0.int("n") ?? 0), cost: $0.text("cost"),
                    finalDriveID: $0.text("final_drive_id"), finalPath: $0.text("final_path"))
        }
    }

    @discardableResult
    public func createProject(name: String, at now: Date = Date()) throws -> Int64 {
        let n = name.trimmingCharacters(in: .whitespaces)
        try db.execute("insert into projects(name, created) values(?, ?)", [.text(n.isEmpty ? "Untitled Project" : n), SQLValue(ISO.string(now))])
        return try db.query("select max(id) id from projects").first?.int("id") ?? 0
    }

    public func renameProject(_ id: Int64, to name: String) throws {
        let n = name.trimmingCharacters(in: .whitespaces)
        guard !n.isEmpty else { return }
        try db.execute("update projects set name=? where id=?", [.text(n), .int(id)])
    }

    public func updateProject(_ id: Int64, notes: String?, color: String?) throws {
        try db.execute("update projects set notes=?, color=? where id=?", [SQLValue(notes), SQLValue(color), .int(id)])
    }

    public func setCost(_ id: Int64, _ cost: String?) throws {
        let c = cost?.trimmingCharacters(in: .whitespaces)
        try db.execute("update projects set cost=? where id=?", [SQLValue(c?.isEmpty == true ? nil : c), .int(id)])
    }

    /// The finished file of the project (nil clears it). It does not have to be one of the project's items.
    public func setFinal(_ id: Int64, driveID: String?, path: String?) throws {
        try db.execute("update projects set final_drive_id=?, final_path=? where id=?",
                       [SQLValue(path == nil ? nil : driveID), SQLValue(driveID == nil ? nil : path), .int(id)])
    }

    /// Size and presence of a file as the catalog knows it.
    public func fileInfo(driveID: String, path: String) throws -> FileRecord? {
        try db.query("select * from files where drive_id=? and path=?", [.text(driveID), .text(path)]).first.map(fileRecord(from:))
    }

    /// Marks an item as a backup of another item of the same project (nil = an original again).
    public func setBackup(itemID: Int64, of original: Int64?) throws {
        try db.transaction {
            if let o = original {
                guard o != itemID else { return }
                // Backups hang off one original: point at the original's own original, and move this item's backups too.
                let root = try db.query("select coalesce(backup_of, id) r from project_items where id=?", [.int(o)]).first?.int("r") ?? o
                // `o` is one of this item's backups: swap them, and this item comes along as o's backup.
                guard root != itemID else { return try makeOriginalInTransaction(o) }
                try db.execute("update project_items set backup_of=? where backup_of=?", [.int(root), .int(itemID)])
                try db.execute("update project_items set backup_of=? where id=?", [.int(root), .int(itemID)])
            } else {
                try db.execute("update project_items set backup_of=null where id=?", [.int(itemID)])
            }
        }
    }

    /// Makes a backup the original of its group: the old original and the other backups become its backups.
    public func makeOriginal(itemID: Int64) throws {
        try db.transaction { try makeOriginalInTransaction(itemID) }
    }

    private func makeOriginalInTransaction(_ itemID: Int64) throws {
        guard let old = try db.query("select backup_of from project_items where id=?", [.int(itemID)]).first?.int("backup_of") else { return }
        try db.execute("update project_items set backup_of=? where (backup_of=? or id=?) and id<>?", [.int(itemID), .int(old), .int(old), .int(itemID)])
        try db.execute("update project_items set backup_of=null where id=?", [.int(itemID)])
    }

    /// Deletes the project, not the folders and files in it.
    public func deleteProject(_ id: Int64) throws {
        try db.execute("delete from projects where id=?", [.int(id)])
    }

    /// Adds a folder or file. Returns false when it is already in the project, directly or inside a folder that is.
    @discardableResult
    public func addToProject(_ id: Int64, driveID: String, path: String, isFolder: Bool, at now: Date = Date()) throws -> Bool {
        try db.transaction {
            let existing = try db.query("select path, is_folder from project_items where project_id=? and drive_id=?", [.int(id), .text(driveID)])
            for r in existing {
                let p = r.text("path") ?? ""
                if p == path { return false }
                if r.int("is_folder") == 1, p.isEmpty || path.hasPrefix(p + "/") { return false }
            }
            // A folder takes the place of anything of its own that was added before.
            if isFolder {
                if path.isEmpty {
                    try db.execute("delete from project_items where project_id=? and drive_id=?", [.int(id), .text(driveID)])
                } else {
                    try db.execute("delete from project_items where project_id=? and drive_id=? and path>=? and path<?",
                                   [.int(id), .text(driveID), .text(path + "/"), .text(path + "0")])
                }
            }
            // Same name as an original on another drive: most likely a copy of it, so it starts as its backup.
            let name = path.split(separator: "/").last.map(String.init) ?? ""
            var original: Int64?
            if !name.isEmpty {
                for r in try db.query("select id, path from project_items where project_id=? and drive_id<>? and is_folder=? and backup_of is null order by id",
                                      [.int(id), .text(driveID), .int(isFolder ? 1 : 0)]) {
                    let other = (r.text("path") ?? "").split(separator: "/").last.map(String.init) ?? ""
                    if other.caseInsensitiveCompare(name) == .orderedSame { original = r.int("id"); break }
                }
            }
            try db.execute("insert into project_items(project_id, drive_id, path, is_folder, added, backup_of) values(?,?,?,?,?,?)",
                           [.int(id), .text(driveID), .text(path), .int(isFolder ? 1 : 0), SQLValue(ISO.string(now)), SQLValue(original)])
            return true
        }
    }

    public func removeFromProject(itemID: Int64) throws {
        try db.execute("delete from project_items where id=?", [.int(itemID)])
    }

    /// The project's items with their current size and file count, by drive and then path.
    public func projectItems(_ id: Int64) throws -> [ProjectItem] {
        try db.query("select * from project_items where project_id=? order by drive_id, path", [.int(id)]).map { r in
            var it = ProjectItem(id: r.int("id") ?? 0, projectID: id, driveID: r.text("drive_id") ?? "", path: r.text("path") ?? "",
                                 isFolder: r.int("is_folder") == 1, added: ISO.date(r.text("added")), backupOf: r.int("backup_of"))
            let s: Row?
            if !it.isFolder {
                s = try db.query("select count(*) n, coalesce(sum(size),0) b from files where drive_id=? and path=?",
                                 [.text(it.driveID), .text(it.path)]).first
            } else if it.path.isEmpty {
                s = try db.query("select count(*) n, coalesce(sum(size),0) b from files where drive_id=?", [.text(it.driveID)]).first
            } else {
                s = try db.query("select count(*) n, coalesce(sum(size),0) b from files where drive_id=? and path>=? and path<?",
                                 [.text(it.driveID), .text(it.path + "/"), .text(it.path + "0")]).first
            }
            it.files = Int(s?.int("n") ?? 0)
            it.bytes = s?.int("b") ?? 0
            it.found = it.files > 0
            return it
        }
    }

    /// Projects that hold this folder or file, or a folder it is inside.
    public func projects(containing driveID: String, path: String) throws -> [Int64] {
        try db.query("""
        select distinct project_id from project_items where drive_id=? and
          (path=? or (is_folder=1 and (path='' or substr(?, 1, length(path)+1)=path || '/')))
        """, [.text(driveID), .text(path), .text(path)]).compactMap { $0.int("project_id") }
    }

    /// Folder tree below one folder of a drive ("" = the whole drive); paths stay relative to the volume root.
    public func folderTree(driveID: String, under folder: String) throws -> FolderNode {
        if folder.isEmpty { return try folderTree(driveID: driveID) }
        let b = FolderNode.Builder(name: folder.split(separator: "/").last.map(String.init) ?? folder, path: folder)
        let skip = folder.count + 1
        for r in try db.query("select path, size, modified from files where drive_id=? and path>=? and path<?",
                              [.text(driveID), .text(folder + "/"), .text(folder + "0")]) {
            guard let path = r.text("path") else { continue }
            b.add(components: String(path.dropFirst(skip)).split(separator: "/").dropLast().map(String.init),
                  size: r.int("size") ?? 0, modified: r.text("modified"))
        }
        return b.build()
    }
}
