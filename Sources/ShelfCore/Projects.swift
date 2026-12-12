import Foundation

/// A named group of folders and files, which may sit on different drives.
public struct Project: Identifiable, Sendable, Hashable {
    public var id: Int64
    public var name: String
    public var notes: String?
    public var color: String?
    public var created: Date?
    public var itemCount: Int
}

/// One folder or file in a project, with its size and file count as the catalog knows them now.
public struct ProjectItem: Identifiable, Sendable, Hashable {
    public var id: Int64
    public var projectID: Int64
    public var driveID: String
    public var path: String          // relative to the volume root; "" = the whole drive
    public var isFolder: Bool
    public var added: Date?
    public var bytes: Int64 = 0
    public var files: Int = 0
    /// False when the catalog has nothing at this path any more (moved, deleted, or the drive was forgotten).
    public var found = false

    public var name: String { path.split(separator: "/").last.map(String.init) ?? "" }
    public var parent: String { path.split(separator: "/").dropLast().joined(separator: "/") }
}

extension Catalog {
    public func projects() throws -> [Project] {
        try db.query("""
        select p.*, (select count(*) from project_items i where i.project_id=p.id) n
        from projects p order by p.name collate nocase
        """).map {
            Project(id: $0.int("id") ?? 0, name: $0.text("name") ?? "", notes: $0.text("notes"), color: $0.text("color"),
                    created: ISO.date($0.text("created")), itemCount: Int($0.int("n") ?? 0))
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
            try db.execute("insert into project_items(project_id, drive_id, path, is_folder, added) values(?,?,?,?,?)",
                           [.int(id), .text(driveID), .text(path), .int(isFolder ? 1 : 0), SQLValue(ISO.string(now))])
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
                                 isFolder: r.int("is_folder") == 1, added: ISO.date(r.text("added")))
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
