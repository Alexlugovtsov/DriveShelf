using Microsoft.Data.Sqlite;

namespace DriveShelf.Core;

/// The catalog of every drive the user has ever connected and the files on it.
/// Same SQLite schema as the macOS app.
public sealed partial class Catalog : IDisposable
{
    readonly SqliteConnection db;
    readonly Lock gate = new();
    public string Path { get; }

    /// `DRIVESHELF_CATALOG` overrides the location (tests, development).
    public static string DefaultPath
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("DRIVESHELF_CATALOG");
            if (!string.IsNullOrEmpty(env)) return env;
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveShelf");
            return System.IO.Path.Combine(dir, "catalog.sqlite");
        }
    }

    public Catalog(string? path = null)
    {
        Path = path ?? DefaultPath;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Pooling = false }.ToString());
        db.Open();
        Exec("pragma journal_mode=wal; pragma foreign_keys=on; pragma synchronous=normal;");
        Migrate();
    }

    public void Dispose() => db.Dispose();

    void Migrate()
    {
        Exec("""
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
        """);
        MigrateProjects();
    }

    // MARK: plumbing

    int Exec(string sql, params object?[] args)
    {
        lock (gate)
        {
            using var c = Command(sql, args);
            return c.ExecuteNonQuery();
        }
    }

    List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params object?[] args)
    {
        lock (gate)
        {
            using var c = Command(sql, args);
            using var r = c.ExecuteReader();
            var list = new List<T>();
            while (r.Read()) list.Add(map(r));
            return list;
        }
    }

    SqliteCommand Command(string sql, object?[] args)
    {
        var c = db.CreateCommand();
        c.CommandText = sql;
        for (int i = 0; i < args.Length; i++) c.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
        return c;
    }

    static string? Text(SqliteDataReader r, string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? null : r.GetString(i); }
    static long Int(SqliteDataReader r, string col) { var i = r.GetOrdinal(col); return r.IsDBNull(i) ? 0 : r.GetInt64(i); }

    // MARK: folders indexed on This PC

    /// Folders (relative to the profile folder, with /) indexed on This PC.
    public List<string> LocalFolders(string driveId) =>
        Query("select path from local_folders where drive_id=$1 order by path", r => r.GetString(0), driveId);

    /// Adds folders to index on This PC. A folder inside one already listed is not added again;
    /// a folder that holds listed ones replaces them.
    public void AddLocalFolders(string driveId, IEnumerable<string> paths, DateTimeOffset? now = null)
    {
        var have = LocalFolders(driveId);
        foreach (var raw in paths)
        {
            var p = string.Join('/', raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
            if (p.Length == 0 || have.Any(h => p.Equals(h, StringComparison.OrdinalIgnoreCase) || p.StartsWith(h + "/", StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var inner in have.Where(h => h.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                Exec("delete from local_folders where drive_id=$1 and path=$2", driveId, inner);
                have.Remove(inner);
            }
            Exec("insert or ignore into local_folders(drive_id,path,added) values($1,$2,$3)", driveId, p, Iso.Format(now ?? DateTimeOffset.Now));
            have.Add(p);
        }
    }

    public void RemoveLocalFolder(string driveId, string path) =>
        Exec("delete from local_folders where drive_id=$1 and path=$2", driveId, path);

    // MARK: drives

    static Drive DriveFrom(SqliteDataReader r) => new()
    {
        Id = Text(r, "id") ?? "",
        Name = Text(r, "name") ?? "",
        Serial = Text(r, "serial"),
        Model = Text(r, "model"),
        Medium = Text(r, "medium") switch { "ssd" => DriveMedium.Ssd, "hdd" => DriveMedium.Hdd, _ => DriveMedium.Unknown },
        Bus = Text(r, "bus"),
        Enclosure = Text(r, "enclosure"),
        EnclosureName = Text(r, "enclosure_name"),
        Filesystem = Text(r, "filesystem"),
        Capacity = Int(r, "capacity"),
        Free = Int(r, "free"),
        FileCount = Int(r, "file_count"),
        Group = Text(r, "grp"),
        Color = Text(r, "color"),
        Notes = Text(r, "notes"),
        FirstSeen = Iso.Parse(Text(r, "first_seen")),
        LastSeen = Iso.Parse(Text(r, "last_seen")),
        LastIndexed = Iso.Parse(Text(r, "last_indexed")),
        Health = Text(r, "health") switch { "warning" => DriveHealth.Warning, "failing" => DriveHealth.Failing, _ => DriveHealth.Ok },
    };

    public List<Drive> Drives() => Query("select * from drives order by name collate nocase", DriveFrom);

    public Drive? Drive(string id) => Query("select * from drives where id=$1", DriveFrom, id).FirstOrDefault();

    /// Records that a volume is connected now. Keeps the user's own fields (group, colour, notes).
    public void DriveSeen(VolumeInfo v, DateTimeOffset? now = null)
    {
        var t = Iso.Format(now ?? DateTimeOffset.Now);
        Exec("""
            insert into drives(id,name,serial,model,medium,bus,enclosure,enclosure_name,filesystem,capacity,free,first_seen,last_seen)
            values($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13)
            on conflict(id) do update set name=excluded.name, serial=coalesce(excluded.serial,serial),
              model=coalesce(excluded.model,model),
              medium=case when excluded.medium='unknown' then medium else excluded.medium end,
              bus=excluded.bus, enclosure=excluded.enclosure, enclosure_name=excluded.enclosure_name,
              filesystem=excluded.filesystem, capacity=excluded.capacity, free=excluded.free, last_seen=excluded.last_seen
            """, v.Id, v.Name, v.Serial, v.Model, v.Medium.ToString().ToLowerInvariant(), v.Bus, v.EnclosureId,
             v.EnclosureName, v.Filesystem, v.Capacity, v.Free, t, t);
    }

    public void Update(string driveId, string? group, string? color, string? notes) =>
        Exec("update drives set grp=$1, color=$2, notes=$3 where id=$4", group, color, notes, driveId);

    public void SetHealth(string driveId, DriveHealth h) =>
        Exec("update drives set health=$1 where id=$2", h.ToString().ToLowerInvariant(), driveId);

    public void Forget(string driveId) => Exec("delete from drives where id=$1", driveId);

    // MARK: files

    public readonly record struct ScannedFile(string Path, long Size, DateTimeOffset? Modified);

    /// Writes one batch of files found during scan number `scan`.
    public void UpsertFiles(string driveId, long scan, IEnumerable<ScannedFile> files)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            using var c = db.CreateCommand();
            c.Transaction = tx;
            c.CommandText = """
                insert into files(drive_id,path,name,ext,kind,size,modified,scan) values($1,$2,$3,$4,$5,$6,$7,$8)
                on conflict(drive_id,path) do update set
                  hash=case when files.size=excluded.size and files.modified is excluded.modified then files.hash else null end,
                  size=excluded.size, modified=excluded.modified, kind=excluded.kind, scan=excluded.scan
                """;
            var p = Enumerable.Range(1, 8).Select(i => c.Parameters.Add("$" + i, SqliteType.Text)).ToArray();
            foreach (var f in files)
            {
                var name = f.Path[(f.Path.LastIndexOf('/') + 1)..];
                var ext = System.IO.Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                p[0].Value = driveId; p[1].Value = f.Path; p[2].Value = name; p[3].Value = ext;
                p[4].Value = MediaKinds.FromExtension(ext).Key(); p[5].Value = f.Size;
                p[6].Value = (object?)Iso.Format(f.Modified) ?? DBNull.Value; p[7].Value = scan;
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// Ends a full scan: drops files that were not seen and updates the drive's counters.
    public void FinishScan(string driveId, long scan, DateTimeOffset? now = null)
    {
        lock (gate)
        {
            using var tx = db.BeginTransaction();
            foreach (var (sql, args) in new (string, object?[])[]
            {
                ("delete from files where drive_id=$1 and scan<>$2", [driveId, scan]),
                ("update drives set file_count=(select count(*) from files where drive_id=$1), last_indexed=$2 where id=$1",
                    [driveId, Iso.Format(now ?? DateTimeOffset.Now)]),
            })
            {
                using var c = Command(sql, args);
                c.Transaction = tx;
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public void SetHash(string driveId, string path, string hash) =>
        Exec("update files set hash=$1 where drive_id=$2 and path=$3", hash, driveId, path);

    internal static FileRecord FileFrom(SqliteDataReader r) => new(Int(r, "id"), Text(r, "drive_id") ?? "", Text(r, "path") ?? "",
        Text(r, "name") ?? "", MediaKinds.Parse(Text(r, "kind")), Int(r, "size"), Iso.Parse(Text(r, "modified")), Text(r, "hash"));

    /// Name search across every drive, connected or not. `*` and `?` work as wildcards.
    public List<FileRecord> Search(string text, int limit = 500)
    {
        var q = text.Trim();
        if (q.Length == 0) return [];
        var esc = q.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("*", "%").Replace("?", "_");
        var pattern = q.Contains('*') || q.Contains('?') ? esc : $"%{esc}%";
        return Query("select * from files where name like $1 escape '\\' order by name collate nocase, size desc limit $2",
                     FileFrom, pattern, limit);
    }

    public sealed record DuplicateGroup(string Name, long Size, int Copies, string[] DriveIds)
    {
        public long Wasted => Size * Math.Max(0, DriveIds.Length - 1);
    }

    /// Total bytes that exist on more than one drive (name + size match, files over 1 MB).
    public long DuplicateBytes() => Query("""
        select coalesce(sum(size*(n-1)),0) b from (
          select size, count(distinct drive_id) n from files where size>1048576 group by name collate nocase, size having n>1)
        """, r => r.GetInt64(0)).FirstOrDefault();

    /// Media files (over 1 MB) that exist on more than one drive, biggest waste first.
    public List<DuplicateGroup> DuplicateGroups(int limit = 2000) => Query("""
        select name, size, count(*) n, group_concat(distinct drive_id) ds, count(distinct drive_id) dn
        from files where size>1048576 group by name collate nocase, size having dn>1
        order by size*(dn-1) desc limit $1
        """, r => new DuplicateGroup(Text(r, "name") ?? "", Int(r, "size"), (int)Int(r, "n"),
                                     (Text(r, "ds") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)), limit);

    /// Every copy of one duplicate group.
    public List<FileRecord> Files(string name, long size) =>
        Query("select * from files where name=$1 collate nocase and size=$2 order by drive_id, path", FileFrom, name, size);

    /// Folder tree of a drive, from the catalog (works with the drive unplugged).
    public FolderNode FolderTree(string driveId)
    {
        var root = new FolderNode("", "");
        foreach (var (path, size, modified) in Query("select path, size, modified from files where drive_id=$1",
                                           r => (Text(r, "path") ?? "", Int(r, "size"), Text(r, "modified")), driveId))
        {
            var parts = path.Split('/');
            root.Add(parts.AsSpan(0, parts.Length - 1), size, modified);
        }
        root.Sort();
        return root;
    }

    /// Folder trees of every drive in one pass over the catalog, keyed by drive id.
    public Dictionary<string, FolderNode> AllFolderTrees()
    {
        var roots = new Dictionary<string, FolderNode>();
        foreach (var (id, path, size, modified) in Query("select drive_id, path, size, modified from files",
                     r => (Text(r, "drive_id") ?? "", Text(r, "path") ?? "", Int(r, "size"), Text(r, "modified"))))
        {
            if (!roots.TryGetValue(id, out var root)) roots[id] = root = new FolderNode("", "");
            var parts = path.Split('/');
            root.Add(parts.AsSpan(0, parts.Length - 1), size, modified);
        }
        foreach (var r in roots.Values) r.Sort();
        return roots;
    }

    /// Files directly inside one folder of a drive ("" = the top level), by name.
    public List<FileRecord> Files(string driveId, string inFolder)
    {
        var rows = inFolder.Length == 0
            ? Query("select * from files where drive_id=$1 and instr(path, '/')=0", FileFrom, driveId)
            // "folder/" <= path < "folder0" ('0' follows '/'), served by the (drive_id, path) index.
            : Query("select * from files where drive_id=$1 and path>=$2 and path<$3", FileFrom, driveId, inFolder + "/", inFolder + "0");
        var prefix = inFolder.Length == 0 ? 0 : inFolder.Length + 1;
        rows.RemoveAll(f => f.Path.IndexOf('/', prefix) >= 0);
        rows.Sort((a, b) => FolderNode.NaturalCompare(a.Name, b.Name));
        return rows;
    }

    public static long NextScanNumber() => DateTimeOffset.Now.ToUnixTimeMilliseconds();
}

/// A folder with the total size and file count of everything under it.
public sealed class FolderNode(string name, string path)
{
    public string Name { get; } = name;
    public string Path { get; } = path;
    public long Bytes { get; private set; }
    public int Files { get; private set; }
    public List<FolderNode> Children { get; } = [];
    string? oldest;
    readonly Dictionary<string, FolderNode> kids = new(StringComparer.Ordinal);

    /// Earliest modification date of a file inside.
    public DateTimeOffset? Oldest => Iso.Parse(oldest);

    /// Year in the name ("2026-10-03-Japan", "Trip_2025"), else of the oldest file inside.
    public int? Year => YearInName(Name) ?? Oldest?.Year;

    /// A standalone 19xx/20xx (1980–2099) in the name, not part of a longer number.
    public static int? YearInName(string name)
    {
        for (int i = 0; i + 4 <= name.Length; i++)
        {
            bool digits = char.IsAsciiDigit(name[i]) && char.IsAsciiDigit(name[i + 1]) && char.IsAsciiDigit(name[i + 2]) && char.IsAsciiDigit(name[i + 3]);
            if (!digits) continue;
            if (i > 0 && char.IsAsciiDigit(name[i - 1])) continue;
            if (i + 4 < name.Length && char.IsAsciiDigit(name[i + 4])) continue;
            int y = int.Parse(name.AsSpan(i, 4));
            if (y is >= 1980 and <= 2099) return y;
        }
        return null;
    }

    /// True when the name starts with a date, like camera-day and project folders do.
    public bool IsDated => Name.Length >= 4 && YearInName(Name[..4]) != null && (Name.Length == 4 || !char.IsAsciiDigit(Name[4]));

    /// The folders a person thinks of as "projects": the top-level folders, except that a folder
    /// holding dated folders (a backup or archive container) is replaced by what is inside it.
    public List<FolderNode> ProjectFolders()
    {
        var output = new List<FolderNode>();
        void Visit(FolderNode n, bool top)
        {
            if (!n.IsDated && n.Children.Any(c => c.IsDated)) { foreach (var c in n.Children) Visit(c, false); }
            else if (top || n.IsDated || n.Children.Count > 0 || n.Files > 0) output.Add(n);
        }
        foreach (var c in Children) Visit(c, true);
        return output;
    }

    internal void Add(ReadOnlySpan<string> components, long size, string? modified = null)
    {
        Bytes += size; Files++;
        if (modified != null && (oldest == null || string.CompareOrdinal(modified, oldest) < 0)) oldest = modified;
        if (components.IsEmpty) return;
        var first = components[0];
        if (!kids.TryGetValue(first, out var child))
        {
            child = new FolderNode(first, Path.Length == 0 ? first : Path + "/" + first);
            kids[first] = child;
            Children.Add(child);
        }
        child.Add(components[1..], size, modified);
    }

    internal void Sort()
    {
        Children.Sort((a, b) => NaturalCompare(a.Name, b.Name));
        foreach (var c in Children) c.Sort();
    }

    public static int NaturalCompare(string a, string b) =>
        string.Compare(a, b, System.Globalization.CultureInfo.CurrentCulture,
                       System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);
}
