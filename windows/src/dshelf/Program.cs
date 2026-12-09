using DriveShelf.Core;

const string usage = """
usage:
  dshelf volumes               list connected external volumes (Windows)
  dshelf index <E:\>           add a mounted volume to the catalog (Windows)
  dshelf search <text>         search the catalog (works with drives unplugged)
  dshelf dates <card>          shooting dates found on a card or folder
  dshelf copy <src> <dest>...  copy a folder to one or more folders and verify (XXH64)
""";

try
{
    switch (args.FirstOrDefault())
    {
        case "volumes" when OperatingSystem.IsWindows():
            foreach (var v in Volumes.Mounted())
                Console.WriteLine(string.Join(" | ", v.Name, v.Root, v.IsCard ? "card" : v.Medium.ToString().ToLowerInvariant(),
                    Fmt.Bytes(v.Capacity), Fmt.Bytes(v.Free) + " free", v.Bus ?? "-", v.Filesystem ?? "-",
                    v.EnclosureId is { } e ? $"{e} {v.EnclosureName}" : "-", v.Serial ?? "-", v.Id));
            break;
        case "index" when args.Length == 2 && OperatingSystem.IsWindows():
        {
            var root = Path.GetPathRoot(Path.GetFullPath(args[1]));
            var v = Volumes.Mounted().FirstOrDefault(x => string.Equals(x.Root, root, StringComparison.OrdinalIgnoreCase));
            if (v == null) { Console.WriteLine($"Not an external volume: {args[1]}"); return 1; }
            using var cat = new Catalog();
            var r = new Indexer(cat).Index(v, new Progress<Indexer.Progress>(p => Console.Error.Write($"\r{p.Files} files, {Fmt.Bytes(p.Bytes)}")));
            Console.WriteLine($"\n{v.Name}: {r.Files} files, {Fmt.Bytes(r.Bytes)}");
            break;
        }
        case "search" when args.Length >= 2:
        {
            using var cat = new Catalog();
            var names = cat.Drives().ToDictionary(d => d.Id, d => d.Name);
            foreach (var f in cat.Search(string.Join(' ', args.Skip(1)), 100))
                Console.WriteLine($"{names.GetValueOrDefault(f.DriveId, "?")}\t{Fmt.Bytes(f.Size)}\t{f.Path}");
            break;
        }
        case "dates" when args.Length == 2:
            foreach (var d in ShootDates.Scan(args[1]))
                Console.WriteLine($"{d.Key}\t{d.Files.Count} files\t{Fmt.Bytes(d.Bytes(ShotFilter.All, true))}\tvideo {d.Videos}\tphoto {d.Photos}\taudio {d.Audio}");
            break;
        case "copy" when args.Length >= 3:
        {
            var progress = new Progress<CopyProgress>(p =>
                Console.Error.Write($"\r{p.Phase.ToString().ToLowerInvariant()} {(int)(p.Fraction * 100)}% {p.FilesDone}/{p.FilesTotal}   "));
            var r = await new CopyEngine().RunAsync(args[1], args.Skip(2).ToList(), progress);
            Console.WriteLine($"\n{r.Files.Count} files, {Fmt.Bytes(r.Bytes)} in {(int)r.Seconds} s, manifest {r.ManifestName}");
            foreach (var f in r.Failures) Console.WriteLine($"FAILED {f.RelativePath} → {f.Destination}: {f.Reason}");
            return r.Ok ? 0 : 2;
        }
        default:
            Console.WriteLine(usage);
            break;
    }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 1;
}
