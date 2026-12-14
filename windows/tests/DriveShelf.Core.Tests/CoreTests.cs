using System.Text;
using DriveShelf.Core;
using Xunit;

namespace DriveShelf.Core.Tests;

static class Tmp
{
    public static string Dir()
    {
        var d = Path.Combine(Path.GetTempPath(), "driveshelf-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    public static string Write(string root, string rel, byte[] data, DateTime? created = null)
    {
        var p = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, data);
        if (created is { } c) { File.SetCreationTime(p, c); File.SetLastWriteTime(p, c); }
        return p;
    }
}

public class HashTests
{
    [Fact]
    public void MatchesXxhsum()
    {
        var d = Tmp.Dir();
        Assert.Equal("ef46db3751d8e999", CopyEngine.HashFile(Tmp.Write(d, "empty", [])));
        Assert.Equal("44bc2cf5ad770999", CopyEngine.HashFile(Tmp.Write(d, "abc", Encoding.ASCII.GetBytes("abc"))));
    }

    [Fact]
    public void LargeFileHashesInChunks()
    {
        var d = Tmp.Dir();
        var data = new byte[3 * 1024 * 1024 + 17];
        new Random(1).NextBytes(data);
        var p = Tmp.Write(d, "big.bin", data);
        Assert.Equal(CopyEngine.HashFile(p, 1 << 20), CopyEngine.HashFile(p, 8 << 20));
    }
}

public class CatalogTests
{
    static VolumeInfo Vol(string id, string name) => new() { Id = id, Name = name, Root = "X:\\", Capacity = 1000, Free = 400 };

    [Fact]
    public void DrivesFilesSearchDuplicatesAndTree()
    {
        using var cat = new Catalog(Path.Combine(Tmp.Dir(), "c.sqlite"));
        cat.DriveSeen(Vol("A", "Alpha"));
        cat.DriveSeen(Vol("B", "Beta"));
        cat.Update("A", "Trips", "blue", "note");
        cat.DriveSeen(Vol("A", "Alpha renamed"));
        var a = cat.Drive("A")!;
        Assert.Equal("Alpha renamed", a.Name);
        Assert.Equal("Trips", a.Group);
        Assert.Equal(0.6, a.Fill, 3);

        long big = 5_000_000;
        cat.UpsertFiles("A", 1, [new("2026-01-01/C0001.MP4", big, null), new("2026-01-01/sub/x.txt", 10, null)]);
        cat.FinishScan("A", 1);
        cat.UpsertFiles("B", 1, [new("backup/C0001.MP4", big, null)]);
        cat.FinishScan("B", 1);

        Assert.Equal(2, cat.Drive("A")!.FileCount);
        Assert.Single(cat.Search("c0001.mp4", 10), f => f.DriveId == "A");
        Assert.Equal(2, cat.Search("C00*.MP4").Count);
        Assert.Equal(big, cat.DuplicateBytes());
        var g = Assert.Single(cat.DuplicateGroups());
        Assert.Equal(big, g.Wasted);
        Assert.Equal(2, cat.Files("C0001.MP4", big).Count);

        var tree = cat.FolderTree("A");
        var day = Assert.Single(tree.Children);
        Assert.Equal("2026-01-01", day.Name);
        Assert.Equal(2, day.Files);
        Assert.Equal("2026-01-01/sub", Assert.Single(day.Children).Path);

        // A rescan drops files that are gone.
        cat.UpsertFiles("A", 2, [new("2026-01-01/C0001.MP4", big, null)]);
        cat.FinishScan("A", 2);
        Assert.Equal(1, cat.Drive("A")!.FileCount);

        cat.Forget("B");
        Assert.Null(cat.Drive("B"));
        Assert.Empty(cat.Search("backup"));
    }

    [Fact]
    public void ProjectsGroupFoldersAcrossDrives()
    {
        using var cat = new Catalog(Path.Combine(Tmp.Dir(), "c.sqlite"));
        cat.DriveSeen(Vol("A", "Disk A"));
        cat.DriveSeen(Vol("B", "Disk B"));
        cat.UpsertFiles("A", 1, [new("Japan/day1/A.mov", 10, null), new("Japan/day2/B.mov", 10, null), new("Japan0/x.mov", 10, null)]);
        cat.FinishScan("A", 1);
        cat.UpsertFiles("B", 1, [new("Edit/japan.drp", 30, null)]);
        cat.FinishScan("B", 1);

        var id = cat.CreateProject("  Japan 2026 ");
        Assert.Equal(["Japan 2026"], cat.Projects().Select(p => p.Name));
        Assert.True(cat.AddToProject(id, "A", "Japan/day1/A.mov", false));
        Assert.True(cat.AddToProject(id, "A", "Japan", true));        // replaces the file inside it
        Assert.False(cat.AddToProject(id, "A", "Japan/day2", true));  // already inside Japan
        Assert.True(cat.AddToProject(id, "B", "Edit/japan.drp", false));
        Assert.True(cat.AddToProject(id, "B", "Gone", true));

        var items = cat.ProjectItems(id);
        Assert.Equal(["Japan", "Edit/japan.drp", "Gone"], items.Select(i => i.Path));
        Assert.Equal((2, 20L), (items[0].Files, items[0].Bytes));   // Japan0 is not inside Japan
        Assert.True(items[1].Found && items[1].Bytes == 30);
        Assert.False(items[2].Found);
        Assert.Equal(3, cat.Projects()[0].ItemCount);
        Assert.Equal([id], cat.ProjectsContaining("A", "Japan/day2/B.mov"));
        Assert.Empty(cat.ProjectsContaining("A", "Japan0/x.mov"));

        var tree = cat.FolderTree("A", "Japan");
        Assert.Equal(2, tree.Files);
        Assert.Equal(["Japan/day1", "Japan/day2"], tree.Children.Select(c => c.Path));

        cat.RemoveFromProject(items[2].Id);
        cat.RenameProject(id, "Japan");
        Assert.Equal(("Japan", 2), (cat.Projects()[0].Name, cat.Projects()[0].ItemCount));
        cat.DeleteProject(id);
        Assert.Empty(cat.Projects());
        Assert.Equal(3, cat.Drive("A")!.FileCount);                    // deleting a project leaves the files alone
    }

    [Fact]
    public void ProjectBackupsCostAndFinal()
    {
        using var cat = new Catalog(Path.Combine(Tmp.Dir(), "c.sqlite"));
        foreach (var d in new[] { "A", "B", "C" }) cat.DriveSeen(Vol(d, "Disk " + d));
        cat.UpsertFiles("A", 1, [new("Japan/A.mov", 10, null), new("Old/Japan/A.mov", 10, null)]); cat.FinishScan("A", 1);
        cat.UpsertFiles("B", 1, [new("backup/Japan/A.mov", 10, null)]); cat.FinishScan("B", 1);
        cat.UpsertFiles("C", 1, [new("Japan/A.mov", 4, null), new("Export/Japan final.mp4", 50, null)]); cat.FinishScan("C", 1);

        var p = cat.CreateProject("Japan");
        cat.AddToProject(p, "A", "Japan", true);
        cat.AddToProject(p, "B", "backup/Japan", true);   // same name on another drive → backup
        cat.AddToProject(p, "C", "Japan", true);
        cat.AddToProject(p, "A", "Old/Japan", true);      // same drive → not linked
        var items = cat.ProjectItems(p);
        ProjectItem Item(string d, string path) => items.First(i => i.DriveId == d && i.Path == path);
        var orig = Item("A", "Japan");
        Assert.Null(orig.BackupOf);
        Assert.Equal(orig.Id, Item("B", "backup/Japan").BackupOf);
        Assert.Equal(orig.Id, Item("C", "Japan").BackupOf);
        Assert.Null(Item("A", "Old/Japan").BackupOf);
        Assert.Equal(BackupState.Ok, Item("B", "backup/Japan").BackupStateFor(orig));
        Assert.Equal(BackupState.Differs, Item("C", "Japan").BackupStateFor(orig));

        cat.SetBackup(Item("A", "Old/Japan").Id, Item("C", "Japan").Id);     // attaches to the group's original
        items = cat.ProjectItems(p);
        Assert.Equal(orig.Id, Item("A", "Old/Japan").BackupOf);
        Assert.Equal(BackupState.SameDrive, Item("A", "Old/Japan").BackupStateFor(orig));

        cat.MakeOriginal(Item("B", "backup/Japan").Id);
        items = cat.ProjectItems(p);
        var newOrig = Item("B", "backup/Japan");
        Assert.Null(newOrig.BackupOf);
        Assert.All(items.Where(i => i.Id != newOrig.Id), i => Assert.Equal(newOrig.Id, i.BackupOf));

        cat.SetBackup(newOrig.Id, Item("A", "Japan").Id);                    // swap back
        items = cat.ProjectItems(p);
        Assert.Null(Item("A", "Japan").BackupOf);
        Assert.Equal(Item("A", "Japan").Id, Item("B", "backup/Japan").BackupOf);

        cat.RemoveFromProject(Item("A", "Japan").Id);                         // backups become originals
        Assert.All(cat.ProjectItems(p), i => Assert.Null(i.BackupOf));

        cat.SetCost(p, " 1 500 € ");
        cat.SetFinal(p, "C", "Export/Japan final.mp4");
        var pr = cat.Projects()[0];
        Assert.Equal(("1 500 €", "C", "Export/Japan final.mp4"), (pr.Cost, pr.FinalDriveId, pr.FinalPath));
        Assert.Equal(50, cat.FileInfo("C", "Export/Japan final.mp4")!.Size);
        cat.SetCost(p, ""); cat.SetFinal(p, null, null);
        Assert.True(cat.Projects()[0] is { Cost: null, FinalPath: null });
    }

    [Fact]
    public void FolderFilesProjectFoldersAndYears()
    {
        using var cat = new Catalog(Path.Combine(Tmp.Dir(), "c.sqlite"));
        cat.DriveSeen(Vol("A", "Alpha"));
        var old = new DateTimeOffset(2019, 6, 1, 0, 0, 0, TimeSpan.Zero);
        cat.UpsertFiles("A", 1, [
            new("P/one.mov", 10, null), new("P/two.mov", 10, null), new("P/sub/three.mov", 10, null), new("P0/x.mov", 10, null),
            new("top.txt", 10, null),
            new("_from-4TB1/2026-10-03-Japan/a.mp4", 10, null), new("_from-4TB1/2026-10-04-Japan/b.mp4", 10, null),
            new("2025-05-18-Wine/A7S3/c.mp4", 10, null), new("Stuff/d.mov", 10, old),
        ]);
        cat.FinishScan("A", 1);
        Assert.Equal(["one.mov", "two.mov"], cat.Files("A", "P").Select(f => f.Name));
        Assert.Equal(["top.txt"], cat.Files("A", "").Select(f => f.Name));

        var tree = Assert.Single(cat.AllFolderTrees()).Value;
        Assert.Equal(9, tree.Files);
        Assert.Equal(["2026-10-03-Japan", "2026-10-04-Japan", "2025-05-18-Wine", "P", "P0", "Stuff"],
                     tree.ProjectFolders().Select(n => n.Name));
        Assert.Equal(2019, tree.Children.Single(n => n.Name == "Stuff").Year);
        Assert.Equal(2026, FolderNode.YearInName("2026-10-03-Japan"));
        Assert.Equal(2025, FolderNode.YearInName("Trip_2025"));
        Assert.Null(FolderNode.YearInName("C0001"));
        Assert.Null(FolderNode.YearInName("20261003"));
    }
}

public class CopyEngineTests
{
    [Fact]
    public async Task CopiesToTwoDestinationsAndVerifies()
    {
        var src = Tmp.Dir();
        var data = new byte[1_500_000];
        new Random(2).NextBytes(data);
        Tmp.Write(src, "DCIM/100/A.JPG", data);
        Tmp.Write(src, "DCIM/100/B.JPG", Encoding.UTF8.GetBytes("hello"));
        Tmp.Write(src, ".hidden", [1, 2, 3]);
        var d1 = Tmp.Dir(); var d2 = Tmp.Dir();

        var engine = new CopyEngine { ChunkSize = 1 << 20 };
        var r = await engine.RunAsync(src, [d1, d2]);
        Assert.True(r.Ok, string.Join("; ", r.Failures.Select(f => f.Reason)));
        Assert.Equal(2, r.Files.Count);
        foreach (var d in new[] { d1, d2 })
        {
            Assert.Equal(data, File.ReadAllBytes(Path.Combine(d, "DCIM", "100", "A.JPG")));
            Assert.False(File.Exists(Path.Combine(d, ".hidden")));
            var manifest = File.ReadAllLines(Path.Combine(d, ".shelf", Path.GetFileName(r.ManifestName)));
            Assert.Contains($"{CopyEngine.HashFile(Path.Combine(src, "DCIM", "100", "B.JPG"))}  DCIM/100/B.JPG", manifest);
            Assert.Empty(Directory.EnumerateFiles(d, "*.shelfpart", SearchOption.AllDirectories));
        }

        // Second run: everything already there.
        var again = await engine.RunAsync(src, [d1, d2]);
        Assert.All(again.Files, f => Assert.True(f.SkippedExisting));
    }

    [Fact]
    public async Task ItemsLandInTheirFoldersWithAManifestEach()
    {
        var src = Tmp.Dir();
        var a = Tmp.Write(src, "x/C0001.MP4", [1, 2, 3]);
        var b = Tmp.Write(src, "y/IMG_1.JPG", [4, 5]);
        var dst = Tmp.Dir();
        var items = new List<CopyItem>
        {
            new(a, "C0001.MP4", 3, null, null) { Folder = "2026-12-09" },
            new(b, "IMG_1.JPG", 2, null, null) { Folder = "2026-12-09/photo" },
        };
        var r = await new CopyEngine().RunAsync(items, [dst]);
        Assert.True(r.Ok);
        Assert.True(File.Exists(Path.Combine(dst, "2026-12-09", "C0001.MP4")));
        Assert.True(File.Exists(Path.Combine(dst, "2026-12-09", "photo", "IMG_1.JPG")));
        Assert.Equal(["2026-12-09", "2026-12-09/photo"], r.Folders);
        var m = File.ReadAllText(Path.Combine(dst, "2026-12-09", "photo", ".shelf", Path.GetFileName(r.ManifestName)));
        Assert.EndsWith("  IMG_1.JPG\n", m);
    }

    [Fact]
    public void TemplateRendersAndCleansNames()
    {
        var d = new DateTime(2026, 12, 9, 14, 5, 0);
        Assert.Equal("2026/2026-12-09_CARD", FolderTemplate.Render("{year}/{date}_{source}", "CARD", d));
        Assert.Equal("a-b-c", FolderTemplate.Render("a:b?c", "", d));
    }
}

public class ShootDatesTests
{
    static readonly DateTime Oct9 = new(2026, 10, 9, 15, 0, 0);
    static readonly DateTime Oct10 = new(2026, 10, 10, 9, 30, 0);

    static string SonyCard()
    {
        var c = Tmp.Dir();
        Tmp.Write(c, "PRIVATE/M4ROOT/CLIP/C0001.MP4", new byte[100], Oct9);
        Tmp.Write(c, "PRIVATE/M4ROOT/CLIP/C0001M01.XML", new byte[10], Oct9);
        Tmp.Write(c, "PRIVATE/M4ROOT/THMBNL/C0001T01.JPG", new byte[5], Oct9);
        Tmp.Write(c, "PRIVATE/M4ROOT/CLIP/C0002.MP4", new byte[200], Oct10);
        Tmp.Write(c, "DCIM/100MSDCF/DSC00001.ARW", new byte[50], Oct10);
        Tmp.Write(c, "PRIVATE/M4ROOT/MEDIAPRO.XML", new byte[7], Oct10);
        return c;
    }

    [Fact]
    public void GroupsByDayWithRoles()
    {
        var days = ShootDates.Scan(SonyCard());
        Assert.Equal(["2026-10-10", "2026-10-09"], days.Select(d => d.Key));
        var oct9 = days[1];
        Assert.Equal(1, oct9.Videos);
        Assert.Contains(oct9.Files, f => f.Item.Rel.EndsWith("C0001M01.XML") && f.Role == CardRole.Sidecar);
        Assert.Contains(oct9.Files, f => f.Item.Rel.EndsWith("C0001T01.JPG") && f.Role == CardRole.Sidecar);
        var oct10 = days[0];
        Assert.Equal(1, oct10.Photos);
        Assert.Contains(oct10.Files, f => f.Item.Rel.EndsWith("MEDIAPRO.XML") && f.Role == CardRole.Index);
    }

    [Fact]
    public void FlatPlanSplitsPhotosAndKeepsSidecarsNextToClips()
    {
        var days = ShootDates.Scan(SonyCard());
        var plan = ShootDates.Plan(days, project: "Trip");
        var dests = plan.Select(p => p.Dest).ToList();
        Assert.Contains("2026-10-09-Trip/C0001.MP4", dests);
        Assert.Contains("2026-10-09-Trip/C0001M01.XML", dests);
        Assert.DoesNotContain(dests, d => d.Contains("T01.JPG"));        // thumbnails stay on the card
        Assert.DoesNotContain(dests, d => d.Contains("MEDIAPRO"));       // card index stays
        Assert.Contains("2026-10-10-Trip/C0002.MP4", dests);
        Assert.Contains("2026-10-10-Trip/photo/DSC00001.ARW", dests);    // mixed day: photos in photo/

        var withVideo = ShootDates.Plan(days, videoSubfolder: true).Select(p => p.Dest).ToList();
        Assert.Contains("2026-10-10/video/C0002.MP4", withVideo);
        Assert.Contains("2026-10-09/C0001.MP4", withVideo);              // video-only day: no split

        var photos = ShootDates.Plan(days, ShotFilter.Photo).Select(p => p.Dest).ToList();
        Assert.Equal(["2026-10-10/DSC00001.ARW"], photos);
    }

    [Fact]
    public void KeepingFoldersCopiesTheCardStructure()
    {
        var days = ShootDates.Scan(SonyCard());
        var dests = ShootDates.Plan(days, flat: false).Select(p => p.Dest).ToList();
        Assert.Contains("2026-10-09/PRIVATE/M4ROOT/THMBNL/C0001T01.JPG", dests);
        Assert.Contains("2026-10-10/PRIVATE/M4ROOT/MEDIAPRO.XML", dests);
    }

    [Fact]
    public void SameNamesInOneFolderGetNumbers()
    {
        var c = Tmp.Dir();
        Tmp.Write(c, "DCIM/100/IMG_0001.JPG", [1], Oct9);
        Tmp.Write(c, "DCIM/101/IMG_0001.JPG", [2], Oct9);
        var dests = ShootDates.Plan(ShootDates.Scan(c)).Select(p => p.Dest).Order().ToList();
        Assert.Equal(["2026-10-09/IMG_0001-2.JPG", "2026-10-09/IMG_0001.JPG"], dests);
    }

    [Fact]
    public void LeftoverThumbnailsDoNotMakeDates()
    {
        var c = Tmp.Dir();
        Tmp.Write(c, "PRIVATE/M4ROOT/THMBNL/20261009_C2651T01.JPG", new byte[100], Oct9);
        Tmp.Write(c, "PRIVATE/M4ROOT/CLIP/C2700.MP4", new byte[100], Oct10);
        var days = ShootDates.Scan(c);
        var d = Assert.Single(days);
        Assert.DoesNotContain(d.Files, f => f.Item.Rel.Contains("C2651"));
    }

    [Fact]
    public void PlainFolderWithoutMediaStillCopies()
    {
        var c = Tmp.Dir();
        Tmp.Write(c, "docs/notes.txt", [1], Oct9);
        var days = ShootDates.Scan(c);
        Assert.Single(days);
        Assert.Single(ShootDates.Plan(days));
    }

    [Fact]
    public void FolderNames()
    {
        var d = new DateTime(2026, 12, 9);
        Assert.Equal("2026-12-09", ShootDates.FolderName("{date}", "", "x", d));
        Assert.Equal("2026-12-09-Spain", ShootDates.FolderName("{date}", " Spain ", "x", d));
        Assert.Equal("2026/2026-12-09-Spain", ShootDates.FolderName("{year}/{date}", "Spain", "x", d));
    }
}

public class RulesTests
{
    const long GB = 1_000_000_000;

    [Fact]
    public void WhatCountsAsACard()
    {
        Assert.True(CardRules.LooksLikeCard(["FOLDER01", "FOLDER02"], "SD", true, 64 * GB));     // Zoom H6 in an SD slot
        Assert.True(CardRules.LooksLikeCard([], "USB", true, 256 * GB));                          // card reader
        Assert.True(CardRules.LooksLikeCard(["DCIM"], "USB", false, 256 * GB));
        Assert.False(CardRules.LooksLikeCard(["2026-05-01-Project"], "USB", false, 480 * GB));    // external SSD
        Assert.False(CardRules.LooksLikeCard(["DCIM"], "USB", false, 4000 * GB));
    }

    [Fact]
    public async Task SameEnclosureRunsOneAtATime()
    {
        var locks = new ResourceLock();
        var a = new VolumeInfo { Id = "1", Name = "A", Root = "E:\\", EnclosureId = "usb:box" };
        var b = new VolumeInfo { Id = "2", Name = "B", Root = "F:\\", EnclosureId = "usb:box" };
        var c = new VolumeInfo { Id = "3", Name = "C", Root = "G:\\", DiskNumber = 5 };
        Assert.Equal(["usb:box"], ResourceLock.Keys([a, b]));

        var held = await locks.AcquireAsync(ResourceLock.Keys([a]));
        var second = locks.AcquireAsync(ResourceLock.Keys([b]));
        var other = await locks.AcquireAsync(ResourceLock.Keys([c]));   // separate drive is not blocked
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        held.Dispose();
        (await second).Dispose();
        other.Dispose();
    }

    [Fact]
    public void Formatting()
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        Assert.Equal("1.5 GB", Fmt.Bytes(1_500_000_000));
        Assert.Equal("800 GB", Fmt.Bytes(800_140_000_000));
        Assert.Equal("3 days ago", Fmt.Ago(DateTimeOffset.Now.AddDays(-3).AddMinutes(-1)));
    }
}

public class SpeedMeterTests
{
    [Fact]
    public void SlidingWindowAndTimeLeft()
    {
        var m = new SpeedMeter(5);
        m.Add(0, 0);
        Assert.Equal(0, m.BytesPerSecond);
        for (var t = 1; t <= 10; t++) m.Add(100, t);
        Assert.Equal(100, m.BytesPerSecond, 2);
        for (var t = 11; t <= 20; t++) m.Add(400, t);
        Assert.Equal(400, m.BytesPerSecond, 2);
        var p = new CopyProgress(CopyPhase.Copying, 1000, 5000, 0, 1, "", 400);
        Assert.Equal(10, p.SecondsLeft);
        Assert.Equal("400 bytes/s · <1 min left", Fmt.Speed(400, 10));
        Assert.Equal("2 h 5 min", Fmt.Duration(7500));
    }
}

public class ThisComputerTests
{
    [Fact]
    public void IndexesOnlyListedFolders()
    {
        var home = Tmp.Dir();
        foreach (var p in new[] { "Videos/2026-12-14/a.mp4", "Videos/2026-12-14/photo/b.jpg", "Videos/other/c.mov", "Documents/secret.txt" })
        {
            var full = Path.Combine(home, p);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, new byte[10]);
        }
        using var cat = new Catalog(Path.Combine(home, "cat.sqlite"));
        var pc = Volumes.ThisComputer(home)!;
        Assert.True(pc.IsThisComputer);
        cat.AddLocalFolders(pc.Id, ["Videos/2026-12-14/photo", "Videos\\2026-12-14", "Videos/2026-12-14/photo"]);
        Assert.Equal(["Videos/2026-12-14"], cat.LocalFolders(pc.Id));
        new Indexer(cat).Index(pc);
        Assert.Equal(["Videos/2026-12-14/a.mp4", "Videos/2026-12-14/photo/b.jpg"], cat.Search("*").Select(f => f.Path).Order().ToList());
        Directory.Delete(Path.Combine(home, "Videos", "2026-12-14"), true);
        new Indexer(cat).Index(pc);
        Assert.Empty(cat.LocalFolders(pc.Id));
        Assert.Empty(cat.Search("*"));
    }

    [Fact]
    public void TopFoldersOfACopy()
    {
        CopyItem Item(string folder, string rel) => new("/x/" + rel, rel, 1, null, null) { Folder = folder };
        Assert.Equal(["Videos/2026-12-10", "Videos/2026-12-11-Athens"],
            CopyPlan.TopFolders([Item("2026-12-10", "a.mp4"), Item("2026-12-10/photo", "b.jpg"), Item("2026-12-11-Athens", "c.mp4")], "Videos"));
        Assert.Equal(["Project"], CopyPlan.TopFolders([Item("", "Project/x.mov")], ""));
        Assert.Equal(["Videos/In"], CopyPlan.TopFolders([Item("", "loose.mov")], "Videos\\In"));
    }
}
