using System.Globalization;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DriveShelf.Core;

/// One file to copy: `Rel` is its path inside the source ('/' separated), `Folder` the folder it goes to in each destination.
public sealed record CopyItem(string FullPath, string Rel, long Size, DateTime? Modified, DateTime? Created)
{
    public string Folder { get; init; } = "";
    public string Dest => Folder.Length == 0 ? Rel : Folder + "/" + Rel;
}

public static class CopyPlan
{
    /// The top folders a copy creates under `baseFolder` (relative to the drive root), e.g. "Videos/2026-12-14".
    public static List<string> TopFolders(IEnumerable<CopyItem> items, string baseFolder)
    {
        var b = string.Join('/', baseFolder.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));
        var list = items.ToList();
        // A file straight in the base folder: index the base folder itself.
        if (b.Length > 0 && list.Any(i => !i.Dest.Contains('/'))) return [b];
        return list.Select(i => i.Dest.Split('/')).Where(p => p.Length > 1).Select(p => p[0]).Distinct()
                   .Select(t => b.Length == 0 ? t : b + "/" + t).Order(StringComparer.Ordinal).ToList();
    }
}

public enum CopyPhase { Preparing, Copying, Verifying, Done }

public sealed record CopyProgress(CopyPhase Phase, long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string CurrentFile,
                                  double BytesPerSecond = 0)
{
    public double Fraction => BytesTotal > 0 ? Math.Min(1, (double)BytesDone / BytesTotal) : 0;
    /// Time left at the current speed; null until the speed is known.
    public double? SecondsLeft => BytesPerSecond > 0 && Phase != CopyPhase.Done ? Math.Max(0, BytesTotal - BytesDone) / BytesPerSecond : null;
}

/// Speed over a sliding window. Feed it the bytes that really went through the disks
/// (not files skipped as already copied), with the time they were counted.
public sealed class SpeedMeter(double window = 5)
{
    readonly Queue<(double T, long Bytes)> samples = new();
    (double T, long Bytes) last;
    long total;

    public void Add(long bytes, double t)
    {
        total += bytes;
        last = (t, total);
        samples.Enqueue(last);
        while (samples.Count > 2 && t - samples.Peek().T > window) samples.Dequeue();
    }

    /// Bytes per second; 0 until at least half a second has been measured.
    public double BytesPerSecond
    {
        get
        {
            if (samples.Count == 0) return 0;
            var first = samples.Peek();
            return last.T - first.T >= 0.5 ? (last.Bytes - first.Bytes) / (last.T - first.T) : 0;
        }
    }
}

public sealed record CopiedFile(string RelativePath, string Folder, long Size, string Hash, bool SkippedExisting);
public sealed record CopyFailure(string RelativePath, string Destination, string Reason);

public sealed record CopyReport(List<CopiedFile> Files, List<CopyFailure> Failures, IReadOnlyList<string> Destinations,
                                long Bytes, double Seconds, string ManifestName, List<string> Folders)
{
    public bool Ok => Failures.Count == 0;
}

/// Copies files to several destinations with one read of the source.
/// Each file is hashed (XXH64) while it is read, then every copy is read back from disk, bypassing the cache, and compared.
/// An xxhsum-compatible manifest (`.shelf/<stamp>.xxh64`) is written into each destination folder; the format matches the macOS app.
public sealed class CopyEngine
{
    public int ChunkSize { get; init; } = 8 << 20;
    public bool Verify { get; init; } = true;
    public bool SkipHidden { get; init; } = true;

    /// Reads bypass the OS cache, so verification reads what is on the disk (FILE_FLAG_NO_BUFFERING; F_NOCACHE on macOS).
    const FileOptions NoBuffering = (FileOptions)0x20000000;

    public static List<CopyItem> SourceFiles(string root, bool skipHidden = true)
    {
        var rootFull = System.IO.Path.GetFullPath(root);
        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = skipHidden ? FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint : FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };
        var list = new List<CopyItem>();
        foreach (var f in new DirectoryInfo(rootFull).EnumerateFiles("*", opts))
        {
            var rel = System.IO.Path.GetRelativePath(rootFull, f.FullName).Replace('\\', '/');
            if (skipHidden && rel.Split('/').Any(p => p.StartsWith('.'))) continue;
            list.Add(new CopyItem(f.FullName, rel, f.Length, f.LastWriteTime, f.CreationTime));
        }
        list.Sort((a, b) => string.CompareOrdinal(a.Rel, b.Rel));
        return list;
    }

    static string Native(string root, string rel) => System.IO.Path.Combine(root, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));

    /// Aligned buffer for unbuffered I/O.
    sealed unsafe class AlignedBuffer : IDisposable
    {
        public readonly byte* Ptr;
        public readonly int Length;
        public AlignedBuffer(int length) { Length = length; Ptr = (byte*)NativeMemory.AlignedAlloc((nuint)length, 4096); }
        public Span<byte> Span => new(Ptr, Length);
        public void Dispose() => NativeMemory.AlignedFree(Ptr);
    }

    static SafeFileHandle OpenRead(string path, bool uncached)
    {
        try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, uncached ? NoBuffering | FileOptions.SequentialScan : FileOptions.SequentialScan); }
        catch (ArgumentException) { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan); }
    }

    /// Reads a file with the cache bypassed and returns its XXH64 as 16 hex digits.
    public static string HashFile(string path, int chunk = 8 << 20, Action<int>? onBytes = null)
    {
        using var buf = new AlignedBuffer(chunk);
        using var h = OpenRead(path, uncached: true);
        var x = new XxHash64();
        long off = 0;
        while (true)
        {
            int n = RandomAccess.Read(h, buf.Span, off);
            if (n <= 0) break;
            x.Append(buf.Span[..n]);
            off += n;
            onBytes?.Invoke(n);
        }
        return Hex(x);
    }

    static string Hex(XxHash64 x) => x.GetCurrentHashAsUInt64().ToString("x16", CultureInfo.InvariantCulture);

    /// Copies a whole folder to the given destination folders.
    public Task<CopyReport> RunAsync(string source, IReadOnlyList<string> destinations, IProgress<CopyProgress>? progress = null, CancellationToken ct = default)
        => RunAsync(SourceFiles(source, SkipHidden), destinations, progress, ct);

    /// Copies the given items to every root; each item lands at `root/item.Folder/item.Rel`.
    public Task<CopyReport> RunAsync(IReadOnlyList<CopyItem> files, IReadOnlyList<string> roots, IProgress<CopyProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => Run(files, roots, progress, ct), ct);

    CopyReport Run(IReadOnlyList<CopyItem> files, IReadOnlyList<string> roots, IProgress<CopyProgress>? progress, CancellationToken ct)
    {
        var start = DateTime.Now;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long total = files.Sum(f => f.Size);
        long passes = Verify ? 1 + roots.Count : 1;
        long bytesDone = 0; int filesDone = 0;
        var phase = CopyPhase.Copying; var current = "";
        var lastReport = TimeSpan.Zero;
        var meter = new SpeedMeter();
        meter.Add(0, 0);
        void Moved(long n) { bytesDone += n; meter.Add(n, clock.Elapsed.TotalSeconds); }
        void Report(bool force = false)
        {
            if (progress == null) return;
            if (!force && clock.Elapsed - lastReport < TimeSpan.FromMilliseconds(200)) return;
            lastReport = clock.Elapsed;
            progress.Report(new CopyProgress(phase, bytesDone, total * passes, filesDone, files.Count, current, meter.BytesPerSecond));
        }

        foreach (var d in roots) Directory.CreateDirectory(d);

        var copied = new List<CopiedFile>();
        var failures = new List<CopyFailure>();
        var failed = new HashSet<(string rel, string dest)>();
        void Fail(string rel, string dest, string reason)
        {
            if (failed.Add((rel, dest))) failures.Add(new CopyFailure(rel, dest, reason));
        }

        using var buf = new AlignedBuffer(ChunkSize);

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            current = f.Dest; Report();
            var targets = roots.Select(r => Native(r, f.Dest)).ToList();

            // Skip when every destination already holds an identical file.
            if (targets.All(t => File.Exists(t) && new FileInfo(t).Length == f.Size))
            {
                try
                {
                    var src = HashFile(f.FullPath, ChunkSize);
                    if (targets.All(t => { try { return HashFile(t, ChunkSize) == src; } catch { return false; } }))
                    {
                        copied.Add(new CopiedFile(f.Dest, f.Folder, f.Size, src, true));
                        bytesDone += f.Size * passes; filesDone++; Report();
                        continue;
                    }
                }
                catch (IOException) { }
            }

            SafeFileHandle input;
            try { input = OpenRead(f.FullPath, uncached: true); }
            catch (Exception e) { Fail(f.Dest, f.FullPath, "open: " + e.Message); continue; }

            var outs = new List<(SafeFileHandle h, string tmp, string final)>();
            foreach (var t in targets)
            {
                var dir = System.IO.Path.GetDirectoryName(t)!;
                var tmp = System.IO.Path.Combine(dir, "." + System.IO.Path.GetFileName(t) + ".shelfpart");
                try
                {
                    Directory.CreateDirectory(dir);
                    var h = File.OpenHandle(tmp, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None, f.Size);
                    outs.Add((h, tmp, t));
                }
                catch (Exception e) { Fail(f.Dest, t, "create: " + e.Message); }
            }

            var x = new XxHash64();
            string? readError = null;
            long off = 0;
            using (input)
            {
                while (true)
                {
                    int n;
                    try { n = RandomAccess.Read(input, buf.Span, off); }
                    catch (Exception e) { readError = e.Message; break; }
                    if (n <= 0) break;
                    var chunk = buf.Span[..n];
                    x.Append(chunk);
                    // Write the same chunk to every destination in parallel.
                    var errors = new string?[outs.Count];
                    unsafe
                    {
                        byte* p = buf.Ptr;
                        long at = off;
                        int len = n;
                        Parallel.For(0, outs.Count, i =>
                        {
                            if (failed.Contains((f.Dest, outs[i].final))) return;
                            try { RandomAccess.Write(outs[i].h, new ReadOnlySpan<byte>(p, len), at); }
                            catch (Exception e) { errors[i] = e.Message; }
                        });
                    }
                    for (int i = 0; i < outs.Count; i++)
                        if (errors[i] != null) Fail(f.Dest, outs[i].final, "write: " + errors[i]);
                    off += n;
                    Moved(n); Report();
                    if (ct.IsCancellationRequested) break;
                }
            }
            var hash = Hex(x);

            foreach (var o in outs)
            {
                bool bad = failed.Contains((f.Dest, o.final));
                try { if (!bad) RandomAccess.FlushToDisk(o.h); }
                catch (Exception e) { Fail(f.Dest, o.final, "flush: " + e.Message); bad = true; }
                o.h.Dispose();
                if (readError != null || ct.IsCancellationRequested || bad)
                {
                    TryDelete(o.tmp);
                    continue;
                }
                try
                {
                    File.Move(o.tmp, o.final, overwrite: true);
                    if (f.Modified is { } m) File.SetLastWriteTime(o.final, m);
                    if (f.Created is { } c) File.SetCreationTime(o.final, c);
                }
                catch (Exception e) { Fail(f.Dest, o.final, "rename: " + e.Message); }
            }
            ct.ThrowIfCancellationRequested();
            if (readError != null) { Fail(f.Dest, f.FullPath, "read: " + readError); continue; }
            copied.Add(new CopiedFile(f.Dest, f.Folder, f.Size, hash, false));
            filesDone++;
        }

        if (Verify)
        {
            phase = CopyPhase.Verifying; Report(true);
            foreach (var c in copied.Where(c => !c.SkippedExisting))
            {
                foreach (var r in roots)
                {
                    ct.ThrowIfCancellationRequested();
                    var t = Native(r, c.RelativePath);
                    if (failed.Contains((c.RelativePath, t))) continue;
                    current = c.RelativePath; Report();
                    try
                    {
                        var got = HashFile(t, ChunkSize, n => { Moved(n); Report(); });
                        if (got != c.Hash) Fail(c.RelativePath, t, $"checksum mismatch: {got} ≠ {c.Hash}");
                    }
                    catch (Exception e) { Fail(c.RelativePath, t, "verify: " + e.Message); }
                }
            }
        }

        // xxhsum-compatible manifest in every destination folder: `xxhsum -c` checks it.
        var stamp = start.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
        var manifestName = $".shelf/{stamp}.xxh64";
        var byFolder = copied.GroupBy(c => c.Folder).ToList();
        foreach (var g in byFolder)
        {
            int cut = g.Key.Length == 0 ? 0 : g.Key.Length + 1;
            var body = string.Concat(g.Select(c => $"{c.Hash}  {c.RelativePath[cut..]}\n"));
            foreach (var r in roots)
            {
                var folder = g.Key.Length == 0 ? r : Native(r, g.Key);
                var dir = System.IO.Path.Combine(folder, ".shelf");
                try
                {
                    var di = Directory.CreateDirectory(dir);
                    if (OperatingSystem.IsWindows()) di.Attributes |= FileAttributes.Hidden;
                    File.WriteAllText(System.IO.Path.Combine(dir, stamp + ".xxh64"), body, new System.Text.UTF8Encoding(false));
                }
                catch { }
            }
        }

        phase = CopyPhase.Done; bytesDone = total * passes; Report(true);
        return new CopyReport(copied, failures, roots, total, clock.Elapsed.TotalSeconds, manifestName,
                              byFolder.Select(g => g.Key).OrderBy(k => k, StringComparer.Ordinal).ToList());
    }

    static void TryDelete(string path) { try { File.Delete(path); } catch { } }
}

/// Folder name template: {date} {time} {source} {year} {month} {day}. '/' makes subfolders.
public static class FolderTemplate
{
    public static string Render(string template, string source, DateTime date)
    {
        var inv = CultureInfo.InvariantCulture;
        var map = new Dictionary<string, string>
        {
            ["{date}"] = date.ToString("yyyy-MM-dd", inv), ["{time}"] = date.ToString("HHmm", inv),
            ["{year}"] = date.ToString("yyyy", inv), ["{month}"] = date.ToString("MM", inv),
            ["{day}"] = date.ToString("dd", inv), ["{source}"] = source,
        };
        var s = template;
        foreach (var (k, v) in map) s = s.Replace(k, v);
        // Characters Windows does not allow in names; '/' stays as the subfolder separator.
        var chars = s.Select(ch => ch is ':' or '\\' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(ch) ? '-' : ch);
        return new string(chars.ToArray()).Trim();
    }
}
