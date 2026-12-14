namespace DriveShelf.Core;

/// Walks a volume and records every file in the catalog.
public sealed class Indexer(Catalog catalog)
{
    /// Folders that hold caches, trash and system data rather than material.
    public static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "System Volume Information", "$RECYCLE.BIN", "RECYCLER", "CacheClip", "OptimizedMedia", ".shelf",
        ".Spotlight-V100", ".fseventsd", ".Trashes", ".TemporaryItems", ".DocumentRevisions-V100", "lost+found",
    };

    public readonly record struct Progress(int Files, long Bytes);

    public (int Files, long Bytes) Index(VolumeInfo v, IProgress<Progress>? progress = null, CancellationToken ct = default)
    {
        catalog.DriveSeen(v);
        long scan = Catalog.NextScanNumber();
        var batch = new List<Catalog.ScannedFile>(500);
        int files = 0; long bytes = 0;
        var root = v.Root;
        var stack = new Stack<string>();
        if (v.IsThisComputer)
        {
            // Only the folders DriveShelf copied to; folders that are gone are dropped from the list.
            foreach (var f in catalog.LocalFolders(v.Id))
            {
                var full = Path.Combine(root, f.Replace('/', Path.DirectorySeparatorChar));
                if (Directory.Exists(full)) stack.Push(full); else catalog.RemoveLocalFolder(v.Id, f);
            }
        }
        else stack.Push(root);
        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", opts).ToList(); }
            catch (Exception) { continue; }
            foreach (var e in entries)
            {
                if (e.Name.StartsWith('.') || SkippedFolders.Contains(e.Name)) continue;
                if ((e.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                if (e is DirectoryInfo) { stack.Push(e.FullName); continue; }
                var f = (FileInfo)e;
                var rel = Path.GetRelativePath(root, f.FullName).Replace('\\', '/');
                batch.Add(new Catalog.ScannedFile(rel, f.Length, f.LastWriteTimeUtc));
                files++; bytes += f.Length;
                if (batch.Count >= 500)
                {
                    catalog.UpsertFiles(v.Id, scan, batch);
                    batch.Clear();
                    progress?.Report(new Progress(files, bytes));
                }
            }
        }
        if (batch.Count > 0) catalog.UpsertFiles(v.Id, scan, batch);
        catalog.FinishScan(v.Id, scan);
        progress?.Report(new Progress(files, bytes));
        return (files, bytes);
    }
}

/// Lets jobs on drives behind the same USB bridge (or the same disk) run one at a time; separate drives run in parallel.
public sealed class ResourceLock
{
    readonly Dictionary<string, SemaphoreSlim> locks = new(StringComparer.Ordinal);

    public static IReadOnlyList<string> Keys(IEnumerable<VolumeInfo> volumes) =>
        volumes.Select(v => v.EnclosureId ?? (v.DiskNumber is { } n ? "disk:" + n : "vol:" + v.Id))
               .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    SemaphoreSlim For(string key)
    {
        lock (locks)
        {
            if (!locks.TryGetValue(key, out var s)) locks[key] = s = new SemaphoreSlim(1, 1);
            return s;
        }
    }

    /// Takes every key in a fixed order (no deadlocks between jobs that share some keys).
    public async Task<IDisposable> AcquireAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
    {
        var taken = new List<SemaphoreSlim>();
        try
        {
            foreach (var k in keys.Order(StringComparer.Ordinal))
            {
                var s = For(k);
                await s.WaitAsync(ct).ConfigureAwait(false);
                taken.Add(s);
            }
        }
        catch
        {
            foreach (var s in taken) s.Release();
            throw;
        }
        return new Releaser(taken);
    }

    public bool IsBusy(IReadOnlyList<string> keys) => keys.Any(k => For(k).CurrentCount == 0);

    sealed class Releaser(List<SemaphoreSlim> held) : IDisposable
    {
        int done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 1) return;
            foreach (var s in held) s.Release();
        }
    }
}
