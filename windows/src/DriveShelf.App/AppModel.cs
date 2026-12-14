using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DriveShelf.Core;
using Microsoft.UI.Dispatching;

namespace DriveShelf.App;

public enum SidebarItem { All, Connected, Offline, Attention, Duplicates, Browse, AllFolders, Card, CopyFolder, Project }

public enum DriveSort { Name, Free, Fill, Capacity, Files, LastSeen, Indexed }

/// Settings in %LOCALAPPDATA%\DriveShelf\settings.json (unpackaged apps have no ApplicationData).
public sealed class Settings
{
    public DriveSort Sort { get; set; } = DriveSort.Name;
    public bool SortDescending { get; set; }
    public HashSet<string> HiddenColumns { get; set; } = ["indexed", "lastSeen", "connection"];
    public bool PerDay { get; set; } = true;
    public string DateTemplate { get; set; } = "{date}";
    public bool Flat { get; set; } = true;
    public bool VideoSubfolder { get; set; }
    public ShotFilter Filter { get; set; } = ShotFilter.All;
    public bool Verify { get; set; } = true;
    public bool IndexAfter { get; set; } = true;
    public bool EjectSource { get; set; } = true;
    /// Where copies to This PC go, relative to the profile folder ("Videos" by default).
    public string ThisComputerFolder { get; set; } = "Videos";
    public string InspectorTab { get; set; } = "folders";

    static string FilePath => Path.Combine(Path.GetDirectoryName(Catalog.DefaultPath)!, "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}

public enum JobState { Waiting, Running, Done, Failed, Cancelled }

public sealed class Job : INotifyPropertyChanged
{
    public required string Title { get; init; }
    string detail = "Queued";
    double fraction;
    JobState state = JobState.Waiting;
    public CancellationTokenSource Cancel { get; } = new();

    public string Detail { get => detail; set => Set(ref detail, value); }
    public double Fraction { get => fraction; set => Set(ref fraction, value); }
    public JobState State { get => state; set => Set(ref state, value); }
    public bool IsActive => State is JobState.Waiting or JobState.Running;

    public event PropertyChangedEventHandler? PropertyChanged;
    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// A folder or file to put in a project.
public sealed record ProjectTarget(string DriveId, string Path, bool IsFolder);

public sealed record CopyRequest(string Source, string SourceName, VolumeInfo? SourceVolume, IReadOnlyList<VolumeInfo> Destinations,
                                 IReadOnlyList<CopyItem> Items, bool Verify, bool IndexAfter, bool EjectSource);

/// App state: drives, connected volumes, cards, jobs. Lives on the UI thread; work runs on the thread pool.
public sealed class AppModel
{
    public Catalog Catalog { get; }
    public Settings Settings { get; } = Settings.Load();
    readonly ResourceLock locks = new();
    readonly DispatcherQueue ui;

    public List<Drive> Drives { get; private set; } = [];
    public Dictionary<string, VolumeInfo> Connected { get; private set; } = new();
    public List<VolumeInfo> Cards { get; private set; } = [];
    public List<UnmountedVolume> Unmounted { get; private set; } = [];
    public List<Job> Jobs { get; } = [];
    public long DuplicateBytes { get; private set; }

    public SidebarItem Sidebar { get; set; } = Environment.GetEnvironmentVariable("DRIVESHELF_SECTION") switch
    {
        // For screenshots and testing: open a section at launch.
        "browse" => SidebarItem.Browse, "allFolders" => SidebarItem.AllFolders, "project" => SidebarItem.Project, _ => SidebarItem.All,
    };
    public string? SidebarCard { get; set; }
    public long? SidebarProject { get; set; }
    public List<Project> Projects { get; private set; } = [];
    /// Bumped whenever project items change, so an open project view rebuilds.
    public int ProjectsChanged { get; private set; }
    public string? Selection { get; set; }
    public string SearchText { get; set; } = "";
    public bool Copying { get; set; }
    public VolumeInfo? CopySource { get; set; }
    SidebarItem previousSidebar = SidebarItem.All;
    public const int StaleDays = 30;

    /// Something the UI should redraw: drives, jobs, or an error to show.
    public event Action? Changed;
    public event Action? JobsChanged;
    public event Action<string>? Error;

    public AppModel(DispatcherQueue ui)
    {
        this.ui = ui;
        Catalog = new Catalog();
        Reload();
    }

    void OnUi(Action a) { if (ui.HasThreadAccess) a(); else ui.TryEnqueue(() => a()); }
    public void ShowError(string message) => OnUi(() => Error?.Invoke(message));

    // MARK: drives

    public async Task RefreshAsync()
    {
        var (vols, unmounted) = await Task.Run(() => (Volumes.Mounted(), Volumes.Unmounted()));
        var map = new Dictionary<string, VolumeInfo>();
        var cards = new List<VolumeInfo>();
        foreach (var v in vols)
        {
            if (v.IsCard) { cards.Add(v); continue; }
            map[v.Id] = v;
            try { Catalog.DriveSeen(v); } catch (Exception e) { ShowError(e.Message); }
        }
        // This PC is always there; its copied-to folders are re-indexed once per launch.
        if (Volumes.ThisComputer() is { } pc)
        {
            map[pc.Id] = pc;
            try { Catalog.DriveSeen(pc); } catch (Exception e) { ShowError(e.Message); }
            if (!thisComputerIndexed && Catalog.LocalFolders(pc.Id).Count > 0) { thisComputerIndexed = true; Index(pc); }
        }
        Connected = map;
        Cards = cards;
        Unmounted = unmounted;
        if (Copying && CopySource is { } src && !src.IsCard && !map.ContainsKey(src.Id)) CloseCopy();
        if (Copying && CopySource is { IsCard: true } card && !cards.Any(c => c.Id == card.Id)) CloseCopy();
        Reload();
    }

    public void Reload()
    {
        Drives = Catalog.Drives();
        DuplicateBytes = Catalog.DuplicateBytes();
        ReloadProjects();
        if (Selection != null && !AllRows().Any(d => d.Id == Selection)) Selection = null;
        Selection ??= VisibleDrives().FirstOrDefault()?.Id;
        Changed?.Invoke();
    }

    bool thisComputerIndexed;
    public VolumeInfo? ThisComputer => Connected.Values.FirstOrDefault(v => v.IsThisComputer);

    /// Adds a folder from the profile folder to This PC's index and indexes it.
    public void AddThisComputerFolder(string full)
    {
        if (ThisComputer is not { } pc) return;
        var rel = Path.GetRelativePath(pc.Root, full);
        if (rel.StartsWith("..") || Path.IsPathRooted(rel)) { ShowError("Only folders inside your user folder can be indexed on This PC."); return; }
        Catalog.AddLocalFolders(pc.Id, [rel]);
        Index(pc);
    }

    public void RemoveThisComputerFolder(string path)
    {
        if (ThisComputer is not { } pc) return;
        Catalog.RemoveLocalFolder(pc.Id, path);
        Index(pc);
    }

    public bool IsCard(string id) => Cards.Any(c => c.Id == id);
    public bool IsConnected(Drive d) => Connected.ContainsKey(d.Id) || IsCard(d.Id);
    public VolumeInfo? Volume(string id) => Connected.GetValueOrDefault(id) ?? Cards.FirstOrDefault(c => c.Id == id);
    public UnmountedVolume? UnmountedOf(string id) => Unmounted.FirstOrDefault(u => u.Id == id);

    public bool IsStale(Drive d) => !Volumes.IsThisComputer(d.Id) && (d.LastIndexed is not { } t || (DateTimeOffset.Now - t).TotalDays > StaleDays);
    public bool NeedsAttention(Drive d) => d.Health != DriveHealth.Ok || d.Fill > 0.95;

    /// Inserted cards shown on the shelf; they are sources and never stored in the catalog.
    public IEnumerable<Drive> CardDrives => Cards.Select(c => new Drive
    {
        Id = c.Id, Name = c.Name, Model = c.Model, Bus = c.Bus, Filesystem = c.Filesystem,
        Capacity = c.Capacity, Free = c.Free, LastSeen = DateTimeOffset.Now,
    });

    IEnumerable<Drive> AllRows() => Drives.Concat(CardDrives);

    public List<Drive> VisibleDrives()
    {
        IEnumerable<Drive> list = Sidebar switch
        {
            SidebarItem.Connected => Drives.Where(IsConnected).Concat(CardDrives),
            SidebarItem.Offline => Drives.Where(d => !IsConnected(d)),
            SidebarItem.Attention => Drives.Where(NeedsAttention),
            _ => AllRows(),
        };
        Func<Drive, IComparable> key = Settings.Sort switch
        {
            DriveSort.Free => d => d.Free,
            DriveSort.Fill => d => d.Fill,
            DriveSort.Capacity => d => d.Capacity,
            DriveSort.Files => d => d.FileCount,
            DriveSort.LastSeen => d => IsConnected(d) ? DateTimeOffset.MaxValue : d.LastSeen ?? DateTimeOffset.MinValue,
            DriveSort.Indexed => d => d.LastIndexed ?? DateTimeOffset.MinValue,
            _ => d => d.Name,
        };
        var cmp = Comparer<Drive>.Create((a, b) =>
        {
            int c = Settings.Sort == DriveSort.Name ? NaturalCompare(a.Name, b.Name) : key(a).CompareTo(key(b));
            if (Settings.SortDescending) c = -c;
            return c != 0 ? c : NaturalCompare(a.Name, b.Name);
        });
        return list.Order(cmp).ToList();
    }

    public static int NaturalCompare(string a, string b) =>
        string.Compare(a, b, System.Globalization.CultureInfo.CurrentCulture,
                       System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);

    public Drive? SelectedDrive => AllRows().FirstOrDefault(d => d.Id == Selection);

    public void Update(Drive d, string? group, string? color, string? notes)
    {
        Catalog.Update(d.Id, string.IsNullOrWhiteSpace(group) ? null : group.Trim(), color, string.IsNullOrWhiteSpace(notes) ? null : notes);
        Reload();
    }

    /// Asks the user to confirm something destructive; set by the window.
    public Func<string, string, string, Task<bool>>? Confirm { get; set; }

    public async void Forget(Drive d)
    {
        if (IsConnected(d)) return;
        if (Confirm != null && !await Confirm($"Forget {d.Name}?",
                "The drive and its file list are removed from the catalog. Nothing on the drive is touched; connect it again to add it back.",
                "Forget")) return;
        Catalog.Forget(d.Id);
        Reload();
    }

    // MARK: actions on volumes

    public void Reveal(Drive d, string? path = null)
    {
        var v = Volume(d.Id);
        if (v == null) return;
        var target = path == null ? v.Root : Path.Combine(v.Root, path.Replace('/', '\\'));
        try
        {
            if (File.Exists(target)) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{target}\"");
            else System.Diagnostics.Process.Start("explorer.exe", $"\"{target}\"");
        }
        catch (Exception e) { ShowError(e.Message); }
    }

    public async void Eject(Drive d) { if (Volume(d.Id) is { } v) await Eject(v); }

    public async Task Eject(VolumeInfo v)
    {
        if (v.IsThisComputer) return;
        if (Jobs.Any(j => j.IsActive && j.Title.Contains(v.Name))) { ShowError($"Wait for the jobs on {v.Name} to finish."); return; }
        var err = await Task.Run(() => Volumes.Eject(v));
        if (err != null) ShowError($"Could not eject {v.Name}: {err}");
        await RefreshAsync();
    }

    public async void Unmount(Drive d)
    {
        if (Volume(d.Id) is not { } v || v.IsThisComputer) return;
        var err = await Task.Run(() => Volumes.Unmount(v));
        if (err != null) ShowError($"Could not unmount {v.Name}: {err}");
        await RefreshAsync();
    }

    public async void Mount(Drive d)
    {
        if (UnmountedOf(d.Id) is not { } u) return;
        var err = await Task.Run(() => Volumes.Mount(u));
        if (err != null) ShowError($"Could not mount {d.Name}: {err}");
        await RefreshAsync();
    }

    public async void EjectAll(bool unmountOnly = false)
    {
        if (Jobs.Any(j => j.IsActive)) { ShowError("Wait for running jobs to finish before ejecting."); return; }
        foreach (var v in Connected.Values.Where(v => !v.IsThisComputer).Concat(Cards).ToList())
        {
            var err = await Task.Run(() => unmountOnly ? Volumes.Unmount(v) : Volumes.Eject(v));
            if (err != null) ShowError($"{v.Name}: {err}");
        }
        await RefreshAsync();
    }

    // MARK: projects

    /// Asks for a name: (title, initial text, button) → the name, or null when cancelled. Set by the window.
    public Func<string, string, string, Task<string?>>? Prompt { get; set; }

    void ReloadProjects()
    {
        Projects = Catalog.Projects();
        if (Sidebar == SidebarItem.Project && (SidebarProject == null || !Projects.Any(p => p.Id == SidebarProject)))
        {
            SidebarProject = Projects.FirstOrDefault()?.Id;
            if (SidebarProject == null) Sidebar = SidebarItem.AllFolders;
        }
    }

    public Project? CurrentProject => Sidebar == SidebarItem.Project ? Projects.FirstOrDefault(p => p.Id == SidebarProject) : null;

    public string DriveName(string id) => Drives.FirstOrDefault(d => d.Id == id)?.Name ?? "Forgotten drive";

    /// Asks for a name, then creates the project, adds `targets` to it and opens it.
    public async void NewProject(IReadOnlyList<ProjectTarget>? targets = null)
    {
        targets ??= [];
        var names = targets.Select(t => t.Path.Length == 0 ? DriveName(t.DriveId) : t.Path[(t.Path.LastIndexOf('/') + 1)..]).Distinct().ToList();
        var suggested = names.Count == 1 ? names[0] : "";
        var name = Prompt == null ? suggested : await Prompt("New Project", suggested, "Create");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            var id = Catalog.CreateProject(name);
            foreach (var t in targets) Catalog.AddToProject(id, t.DriveId, t.Path, t.IsFolder);
            ProjectsChanged++;
            ReloadProjects();
            Select(SidebarItem.Project, id.ToString());
        }
        catch (Exception e) { ShowError(e.Message); }
    }

    public async void RenameProject(Project p)
    {
        var name = Prompt == null ? null : await Prompt("Rename Project", p.Name, "Rename");
        if (string.IsNullOrWhiteSpace(name)) return;
        Catalog.RenameProject(p.Id, name);
        Reload();
    }

    public async void DeleteProject(Project p)
    {
        if (Confirm != null && !await Confirm($"Delete {p.Name}?",
                "Only the project is deleted. Its folders and files stay on the drives.", "Delete")) return;
        Catalog.DeleteProject(p.Id);
        Reload();
    }

    public void AddToProject(Project p, IReadOnlyList<ProjectTarget> targets)
    {
        var skipped = new List<string>();
        try
        {
            foreach (var t in targets)
                if (!Catalog.AddToProject(p.Id, t.DriveId, t.Path, t.IsFolder)) skipped.Add(t.Path.Length == 0 ? DriveName(t.DriveId) : t.Path);
        }
        catch (Exception e) { ShowError(e.Message); }
        if (skipped.Count == 1) ShowError($"{skipped[0]} is already in {p.Name}.");
        else if (skipped.Count > 1) ShowError($"{skipped.Count} of {targets.Count} were already in {p.Name}: {string.Join(", ", skipped.Take(3))}{(skipped.Count > 3 ? "…" : "")}.");
        ProjectsChanged++;
        Reload();
    }

    public void SetBackup(ProjectItem item, ProjectItem? original)
    {
        Catalog.SetBackup(item.Id, original?.Id);
        ProjectsChanged++;
        Reload();
    }

    public void MakeOriginal(ProjectItem item)
    {
        Catalog.MakeOriginal(item.Id);
        ProjectsChanged++;
        Reload();
    }

    /// Saves without redrawing, so typing is not interrupted.
    public void SetCost(Project p, string cost)
    {
        Catalog.SetCost(p.Id, cost);
        Projects = Catalog.Projects();
    }

    public void SetFinal(Project p, string? driveId, string? path)
    {
        Catalog.SetFinal(p.Id, driveId, path);
        ProjectsChanged++;
        Reload();
    }

    /// Opens a file picker; set by the window. Returns a full path or null.
    public Func<Task<string?>>? PickFile { get; set; }
    /// Opens a folder picker; set by the window. Returns a full path or null.
    public Func<Task<string?>>? PickFolder { get; set; }

    /// Picks the final file; it has to be on a drive DriveShelf knows.
    public async void ChooseFinal(Project p)
    {
        if (PickFile == null || await PickFile() is not { } file) return;
        var full = Path.GetFullPath(file);
        var v = Connected.Values.Where(v => full.StartsWith(v.Root, StringComparison.OrdinalIgnoreCase)).MaxBy(v => v.Root.Length);
        if (v == null) { ShowError($"{Path.GetFileName(full)} is not on an external drive in the catalog. Choose a file on one of your drives."); return; }
        SetFinal(p, v.Id, full[v.Root.Length..].Replace('\\', '/').TrimStart('/'));
    }

    public void RemoveFromProject(ProjectItem item)
    {
        Catalog.RemoveFromProject(item.Id);
        ProjectsChanged++;
        Reload();
    }

    /// Saves notes without redrawing, so typing is not interrupted.
    public void SaveNotes(Project p, string notes)
    {
        Catalog.UpdateProject(p.Id, notes.Length == 0 ? null : notes, p.Color);
        Projects = Catalog.Projects();
    }

    public void Reveal(string driveId, string path)
    {
        if (Drives.FirstOrDefault(d => d.Id == driveId) is { } d) Reveal(d, path.Length == 0 ? null : path);
    }

    // MARK: copy screen

    public void NewCopy(VolumeInfo? source)
    {
        if (!Copying) previousSidebar = Sidebar is SidebarItem.Card or SidebarItem.CopyFolder ? SidebarItem.All : Sidebar;
        CopySource = source;
        Copying = true;
        if (source == null) Sidebar = SidebarItem.CopyFolder;
        else if (source.IsCard) { Sidebar = SidebarItem.Card; SidebarCard = source.Id; }
        if (source != null) Selection = source.Id;
        Changed?.Invoke();
    }

    public void CloseCopy()
    {
        Copying = false;
        if (Sidebar is SidebarItem.Card or SidebarItem.CopyFolder) Sidebar = previousSidebar;
        Changed?.Invoke();
    }

    public void Select(SidebarItem item, string? cardId = null)
    {
        switch (item)
        {
            case SidebarItem.Project:
                Sidebar = item;
                SidebarProject = long.TryParse(cardId, out var pid) ? pid : Projects.FirstOrDefault()?.Id;
                Copying = false;
                Changed?.Invoke();
                break;
            case SidebarItem.Card when Cards.FirstOrDefault(c => c.Id == cardId) is { } c: NewCopy(c); break;
            case SidebarItem.CopyFolder: NewCopy(null); break;
            default:
                Sidebar = item;
                Copying = false;
                Changed?.Invoke();
                break;
        }
    }

    // MARK: jobs

    void Run(Job job, IReadOnlyList<string> keys, Func<Job, CancellationToken, Task<string>> work)
    {
        Jobs.Insert(0, job);
        JobsChanged?.Invoke();
        if (locks.IsBusy(keys)) job.Detail = "Waiting: drives in one enclosure run one at a time";
        _ = Task.Run(async () =>
        {
            IDisposable? held = null;
            try
            {
                held = await locks.AcquireAsync(keys, job.Cancel.Token);
                OnUi(() => job.State = JobState.Running);
                var result = await work(job, job.Cancel.Token);
                OnUi(() => { job.Detail = result; job.Fraction = 1; job.State = JobState.Done; });
            }
            catch (OperationCanceledException) { OnUi(() => { job.Detail = "Cancelled"; job.State = JobState.Cancelled; }); }
            catch (Exception e) { OnUi(() => { job.Detail = e.Message; job.State = JobState.Failed; }); }
            finally
            {
                held?.Dispose();
                OnUi(() => { JobsChanged?.Invoke(); Reload(); });
            }
        });
    }

    public void CancelJob(Job j) => j.Cancel.Cancel();

    public void ClearFinished()
    {
        Jobs.RemoveAll(j => !j.IsActive);
        JobsChanged?.Invoke();
    }

    public void Index(Drive d) { if (Connected.GetValueOrDefault(d.Id) is { } v) Index(v); }

    public void Index(VolumeInfo v)
    {
        var title = "Index · " + v.Name;
        if (Jobs.Any(j => j.IsActive && j.Title == title)) return;
        var job = new Job { Title = title };
        Run(job, ResourceLock.Keys([v]), (job, ct) => Task.Run(() =>
        {
            var r = new Indexer(Catalog).Index(v, new Progress<Indexer.Progress>(p =>
                OnUi(() => job.Detail = $"{p.Files:N0} files · {Fmt.Bytes(p.Bytes)}")), ct);
            return $"{r.Files:N0} files · {Fmt.Bytes(r.Bytes)}";
        }, ct));
    }

    public void StartCopy(CopyRequest r)
    {
        var roots = r.Destinations.Select(d => d.Root).ToList();
        var names = string.Join(" + ", r.Destinations.Select(d => d.Name));
        var job = new Job { Title = $"Copy · {r.SourceName} → {names}" };
        var vols = r.Destinations.ToList();
        if (r.SourceVolume != null) vols.Add(r.SourceVolume);
        var engine = new CopyEngine { Verify = r.Verify };
        Run(job, ResourceLock.Keys(vols), async (job, ct) =>
        {
            var progress = new Progress<CopyProgress>(p => OnUi(() =>
            {
                job.Fraction = p.Fraction;
                var phase = p.Phase == CopyPhase.Verifying ? "Verifying" : "Copying";
                if (job.State != JobState.Running) return;
                var speed = Fmt.Speed(p.BytesPerSecond, p.SecondsLeft) is string sp ? $" · {sp}" : "";
                job.Detail = $"{phase}{speed} · {p.FilesDone}/{p.FilesTotal} files · {p.CurrentFile}";
            }));
            var report = await engine.RunAsync(r.Items, roots, progress, ct);
            var speed = report.Seconds > 0 ? report.Bytes / report.Seconds : 0;
            if (!report.Ok)
            {
                var first = report.Failures.First();
                throw new Exception($"{report.Failures.Count} problem(s). {first.RelativePath}: {first.Reason}");
            }
            OnUi(async () =>
            {
                // Folders written on This PC join its index.
                if (ThisComputer is { } pc)
                    foreach (var v in r.Destinations.Where(v => v.IsThisComputer))
                        Catalog.AddLocalFolders(pc.Id, CopyPlan.TopFolders(r.Items, Path.GetRelativePath(pc.Root, v.Root) is var b && b != "." ? b : ""));
                if (r.IndexAfter) foreach (var v in r.Destinations) Index(Connected.GetValueOrDefault(v.Id) ?? v);
                if (r.EjectSource && r.SourceVolume != null) await Eject(r.SourceVolume);
            });
            var verified = r.Verify ? $"verified on {roots.Count} drive(s)" : "not verified";
            return $"{report.Files.Count} files · {Fmt.Bytes(report.Bytes)} · {Fmt.Bytes((long)speed)}/s · {verified}";
        });
    }
}
