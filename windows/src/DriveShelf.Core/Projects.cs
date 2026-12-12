namespace DriveShelf.Core;

/// A named group of folders and files, which may sit on different drives.
public sealed record Project(long Id, string Name, string? Notes, string? Color, DateTimeOffset? Created, int ItemCount);

/// One folder or file in a project, with its size and file count as the catalog knows them now.
public sealed record ProjectItem(long Id, long ProjectId, string DriveId, string Path, bool IsFolder, DateTimeOffset? Added)
{
    public long Bytes { get; init; }
    public int Files { get; init; }
    /// False when the catalog has nothing at this path any more (moved, deleted, or the drive was forgotten).
    public bool Found => Files > 0;
    public string Name => Path.Length == 0 ? "" : Path[(Path.LastIndexOf('/') + 1)..];
    public string Parent => Path.LastIndexOf('/') is var i and > 0 ? Path[..i] : "";
}

public sealed partial class Catalog
{
    public List<Project> Projects() => Query("""
        select p.*, (select count(*) from project_items i where i.project_id=p.id) n
        from projects p order by p.name collate nocase
        """, r => new Project(Int(r, "id"), Text(r, "name") ?? "", Text(r, "notes"), Text(r, "color"),
                              Iso.Parse(Text(r, "created")), (int)Int(r, "n")));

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
            Exec("insert into project_items(project_id, drive_id, path, is_folder, added) values($1,$2,$3,$4,$5)",
                 id, driveId, path, isFolder ? 1 : 0, Iso.Format(now ?? DateTimeOffset.Now));
            return true;
        }
    }

    public void RemoveFromProject(long itemId) => Exec("delete from project_items where id=$1", itemId);

    /// The project's items with their current size and file count, by drive and then path.
    public List<ProjectItem> ProjectItems(long id)
    {
        var items = Query("select * from project_items where project_id=$1 order by drive_id, path",
            r => new ProjectItem(Int(r, "id"), id, Text(r, "drive_id") ?? "", Text(r, "path") ?? "", Int(r, "is_folder") == 1, Iso.Parse(Text(r, "added"))), id);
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
