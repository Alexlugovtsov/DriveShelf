namespace DriveShelf.Core;

/// A named group of folders and files, which may sit on different drives.
public sealed record Project(long Id, string Name, string? Notes, string? Color, DateTimeOffset? Created, int ItemCount)
{
    /// Free text: a fee, a budget ("1 500 €"). Optional.
    public string? Cost { get; init; }
    /// Where the finished film or export lives. Optional.
    public string? FinalDriveId { get; init; }
    public string? FinalPath { get; init; }
}

/// How a backup compares with its original.
public enum BackupState
{
    Ok,         // another drive, same size and file count
    Differs,    // another drive, but size or file count differ
    SameDrive,  // on the original's drive: does not protect against losing that drive
    Missing,    // the backup or the original is not in the catalog
}

/// One folder or file in a project, with its size and file count as the catalog knows them now.
public sealed record ProjectItem(long Id, long ProjectId, string DriveId, string Path, bool IsFolder, DateTimeOffset? Added)
{
    /// Set when this item is a backup: the id of the item it backs up (the original).
    public long? BackupOf { get; init; }
    public long Bytes { get; init; }
    public int Files { get; init; }
    /// False when the catalog has nothing at this path any more (moved, deleted, or the drive was forgotten).
    public bool Found => Files > 0;
    public string Name => Path.Length == 0 ? "" : Path[(Path.LastIndexOf('/') + 1)..];
    public string Parent => Path.LastIndexOf('/') is var i and > 0 ? Path[..i] : "";

    public BackupState BackupStateFor(ProjectItem original) =>
        !Found || !original.Found ? BackupState.Missing
        : DriveId == original.DriveId ? BackupState.SameDrive
        : Bytes == original.Bytes && Files == original.Files ? BackupState.Ok : BackupState.Differs;
}

public sealed partial class Catalog
{
    void MigrateProjects()
    {
        void Add(string table, string column, string decl)
        {
            if (!Query($"pragma table_info({table})", r => Text(r, "name")).Contains(column))
                Exec($"alter table {table} add column {column} {decl}");
        }
        Add("projects", "cost", "text");
        Add("projects", "final_drive_id", "text");
        Add("projects", "final_path", "text");
        Add("project_items", "backup_of", "integer references project_items(id) on delete set null");
    }

    public List<Project> Projects() => Query("""
        select p.*, (select count(*) from project_items i where i.project_id=p.id) n
        from projects p order by p.name collate nocase
        """, r => new Project(Int(r, "id"), Text(r, "name") ?? "", Text(r, "notes"), Text(r, "color"),
                              Iso.Parse(Text(r, "created")), (int)Int(r, "n"))
        { Cost = Text(r, "cost"), FinalDriveId = Text(r, "final_drive_id"), FinalPath = Text(r, "final_path") });

    public void SetCost(long id, string? cost)
    {
        var c = cost?.Trim();
        Exec("update projects set cost=$1 where id=$2", string.IsNullOrEmpty(c) ? null : c, id);
    }

    /// The finished file of the project (null clears it). It does not have to be one of the project's items.
    public void SetFinal(long id, string? driveId, string? path) =>
        Exec("update projects set final_drive_id=$1, final_path=$2 where id=$3", path == null ? null : driveId, driveId == null ? null : path, id);

    /// Size and presence of a file as the catalog knows it.
    public FileRecord? FileInfo(string driveId, string path) =>
        Query("select * from files where drive_id=$1 and path=$2", FileFrom, driveId, path).FirstOrDefault();

    /// Marks an item as a backup of another item of the same project (null = an original again).
    public void SetBackup(long itemId, long? original)
    {
        lock (gate)
        {
            if (original is not { } o) { Exec("update project_items set backup_of=null where id=$1", itemId); return; }
            if (o == itemId) return;
            // Backups hang off one original: point at the original's own original, and move this item's backups too.
            var root = Query("select coalesce(backup_of, id) from project_items where id=$1", r => r.GetInt64(0), o).FirstOrDefault(o);
            // `o` is one of this item's backups: swap them, and this item comes along as o's backup.
            if (root == itemId) { MakeOriginal(o); return; }
            Exec("update project_items set backup_of=$1 where backup_of=$2", root, itemId);
            Exec("update project_items set backup_of=$1 where id=$2", root, itemId);
        }
    }

    /// Makes a backup the original of its group: the old original and the other backups become its backups.
    public void MakeOriginal(long itemId)
    {
        lock (gate)
        {
            var old = Query("select backup_of from project_items where id=$1", r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0), itemId).FirstOrDefault();
            if (old is not { } o) return;
            Exec("update project_items set backup_of=$1 where (backup_of=$2 or id=$2) and id<>$1", itemId, o);
            Exec("update project_items set backup_of=null where id=$1", itemId);
        }
    }

    public long CreateProject(string name, DateTimeOffset? now = null)
    {
        var n = name.Trim();
        lock (gate)
        {
            Exec("insert into projects(name, created) values($1, $2)", n.Length == 0 ? "Untitled Project" : n, Iso.Format(now ?? DateTimeOffset.Now));
            return Query("select last_insert_rowid() id", r => r.GetInt64(0)).First();
        }
    }

    public void RenameProject(long id, string name)
    {
        var n = name.Trim();
        if (n.Length > 0) Exec("update projects set name=$1 where id=$2", n, id);
    }

    public void UpdateProject(long id, string? notes, string? color) =>
        Exec("update projects set notes=$1, color=$2 where id=$3", notes, color, id);

    /// Deletes the project, not the folders and files in it.
    public void DeleteProject(long id) => Exec("delete from projects where id=$1", id);

    /// Adds a folder or file. Returns false when it is already in the project, directly or inside a folder that is.
    public bool AddToProject(long id, string driveId, string path, bool isFolder, DateTimeOffset? now = null)
    {
        lock (gate)
        {
            foreach (var (p, folder) in Query("select path, is_folder from project_items where project_id=$1 and drive_id=$2",
                         r => (Text(r, "path") ?? "", Int(r, "is_folder") == 1), id, driveId))
            {
                if (p == path) return false;
                if (folder && (p.Length == 0 || path.StartsWith(p + "/", StringComparison.Ordinal))) return false;
            }
            // A folder takes the place of anything of its own that was added before.
            if (isFolder)
            {
                if (path.Length == 0) Exec("delete from project_items where project_id=$1 and drive_id=$2", id, driveId);
                else Exec("delete from project_items where project_id=$1 and drive_id=$2 and path>=$3 and path<$4", id, driveId, path + "/", path + "0");
            }
            // Same name as an original on another drive: most likely a copy of it, so it starts as its backup.
            var name = path[(path.LastIndexOf('/') + 1)..];
            long? original = null;
            if (name.Length > 0)
                foreach (var (oid, op) in Query("select id, path from project_items where project_id=$1 and drive_id<>$2 and is_folder=$3 and backup_of is null order by id",
                             r => (r.GetInt64(0), Text(r, "path") ?? ""), id, driveId, isFolder ? 1 : 0))
                    if (string.Equals(op[(op.LastIndexOf('/') + 1)..], name, StringComparison.OrdinalIgnoreCase)) { original = oid; break; }
            Exec("insert into project_items(project_id, drive_id, path, is_folder, added, backup_of) values($1,$2,$3,$4,$5,$6)",
                 id, driveId, path, isFolder ? 1 : 0, Iso.Format(now ?? DateTimeOffset.Now), original);
            return true;
        }
    }

    public void RemoveFromProject(long itemId) => Exec("delete from project_items where id=$1", itemId);

    /// The project's items with their current size and file count, by drive and then path.
    public List<ProjectItem> ProjectItems(long id)
    {
        var items = Query("select * from project_items where project_id=$1 order by drive_id, path",
            r => new ProjectItem(Int(r, "id"), id, Text(r, "drive_id") ?? "", Text(r, "path") ?? "", Int(r, "is_folder") == 1, Iso.Parse(Text(r, "added")))
            { BackupOf = r.IsDBNull(r.GetOrdinal("backup_of")) ? null : Int(r, "backup_of") }, id);
        return items.Select(it =>
        {
            var (n, b) = (!it.IsFolder
                ? Query("select count(*), coalesce(sum(size),0) from files where drive_id=$1 and path=$2", Pair, it.DriveId, it.Path)
                : it.Path.Length == 0
                    ? Query("select count(*), coalesce(sum(size),0) from files where drive_id=$1", Pair, it.DriveId)
                    : Query("select count(*), coalesce(sum(size),0) from files where drive_id=$1 and path>=$2 and path<$3", Pair, it.DriveId, it.Path + "/", it.Path + "0")).First();
            return it with { Files = (int)n, Bytes = b };
        }).ToList();
    }

    static (long, long) Pair(Microsoft.Data.Sqlite.SqliteDataReader r) => (r.GetInt64(0), r.GetInt64(1));

    /// Projects that hold this folder or file, or a folder it is inside.
    public List<long> ProjectsContaining(string driveId, string path) => Query("""
        select distinct project_id from project_items where drive_id=$1 and
          (path=$2 or (is_folder=1 and (path='' or substr($2, 1, length(path)+1)=path || '/')))
        """, r => r.GetInt64(0), driveId, path);

    /// Folder tree below one folder of a drive ("" = the whole drive); paths stay relative to the volume root.
    public FolderNode FolderTree(string driveId, string under)
    {
        if (under.Length == 0) return FolderTree(driveId);
        var root = new FolderNode(under[(under.LastIndexOf('/') + 1)..], under);
        foreach (var (path, size, modified) in Query("select path, size, modified from files where drive_id=$1 and path>=$2 and path<$3",
                     r => (Text(r, "path") ?? "", Int(r, "size"), Text(r, "modified")), driveId, under + "/", under + "0"))
        {
            var parts = path[(under.Length + 1)..].Split('/');
            root.Add(parts.AsSpan(0, parts.Length - 1), size, modified);
        }
        root.Sort();
        return root;
    }
}
