using DriveShelf.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DriveShelf.App;

/// The copy screen, shown in the main window instead of the shelf.
/// From a card or folder: pick shooting dates. From a shelf drive: pick top-level folders, structure kept.
sealed class CopyView
{
    readonly AppModel model;
    readonly MainWindow window;
    readonly Settings s;
    public Grid Root { get; } = new();
    readonly StackPanel sections = new() { Spacing = 12, Padding = new Thickness(20), MaxWidth = 720 };
    readonly TextBlock footerText = Ui.Text("", 13, secondary: true);
    readonly Button start;

    string? sourcePath;
    VolumeInfo? sourceVolume;
    List<ShootDay>? days;                       // null while scanning
    readonly HashSet<string> picked = [];       // day keys; nothing is selected until the user picks
    readonly HashSet<string> chosen = [];       // destination volume ids
    List<TopEntry>? entries;                    // drive mode, null while listing
    readonly HashSet<string> pickedEntries = [];
    bool preparing;
    readonly TextBox dateBox, projectBox, intoBox;
    readonly StackPanel resultPanel = new() { Spacing = 2 };
    readonly Dictionary<string, TextBlock> fitLabels = new();

    sealed class TopEntry(string name, bool isDir)
    {
        public string Name { get; } = name;
        public bool IsDir { get; } = isDir;
        public long? Bytes { get; set; }
        public int? Files { get; set; }
    }

    static readonly HashSet<string> SkipAtRoot = new(StringComparer.OrdinalIgnoreCase)
        { "System Volume Information", "$RECYCLE.BIN", "RECYCLER", "lost+found" };

    public CopyView(AppModel model, MainWindow window)
    {
        this.model = model;
        this.window = window;
        s = model.Settings;

        dateBox = new TextBox { Header = "Date", Text = s.DateTemplate, PlaceholderText = "{date}" };
        projectBox = new TextBox { Header = "Project", PlaceholderText = "optional" };
        intoBox = new TextBox { Header = "Into folder", PlaceholderText = "top of the drive" };
        dateBox.TextChanged += (_, _) => { s.DateTemplate = dateBox.Text; s.Save(); UpdateLight(); };
        projectBox.TextChanged += (_, _) => UpdateLight();
        intoBox.TextChanged += (_, _) => UpdateLight();

        start = Ui.Button("Start Copy", Start, accent: true);
        var cancel = Ui.Button("Cancel", model.CloseCopy);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(cancel); buttons.Children.Add(start);
        var footer = Ui.Row(footerText, buttons);
        footer.Padding = new Thickness(20, 12, 20, 14);
        var footerBorder = new Border { Child = footer, BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = Ui.Stroke };

        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.Children.Add(new ScrollViewer { Content = sections });
        Grid.SetRow(footerBorder, 1);
        Root.Children.Add(footerBorder);

        if (model.CopySource is { } v) Pick(v.Root, v);
        else Rebuild();
    }

    bool DriveMode => sourceVolume is { IsCard: false } v && !model.IsCard(v.Id);
    string SourceName => sourceVolume?.Name ?? (sourcePath != null ? Path.GetFileName(sourcePath.TrimEnd('\\', '/')) : "Source");

    List<ShootDay> VisibleDays => (days ?? []).Where(d => d.Shots(s.Filter).Any()).ToList();
    List<ShootDay> PickedDays => VisibleDays.Where(d => picked.Contains(d.Key)).ToList();
    List<TopEntry> PickedEntries => (entries ?? []).Where(e => pickedEntries.Contains(e.Name)).ToList();
    long PickedBytes => DriveMode ? PickedEntries.Sum(e => e.Bytes ?? 0) : PickedDays.Sum(d => d.Bytes(s.Filter, s.Flat));
    int PickedFiles => DriveMode ? PickedEntries.Sum(e => e.Files ?? 0) : PickedDays.Sum(d => d.Selection(s.Filter, s.Flat).Count);

    string CleanInto => string.Join("/", intoBox.Text.Split('/', '\\').Select(p => p.Trim()).Where(p => p.Length > 0 && p != ".." && p != "."));

    /// Connected drives, then This PC with its root pointing at the chosen folder (Videos by default).
    List<VolumeInfo> Destinations => model.Connected.Values
        .Select(v => v.IsThisComputer ? v with { Root = Path.Combine(v.Root, s.ThisComputerFolder.Replace('/', Path.DirectorySeparatorChar)) } : v)
        .Where(v => v.Root != sourceVolume?.Root && !Inside(sourcePath, v.Root) && !Inside(v.Root, sourcePath))
        .OrderBy(v => v.IsThisComputer ? 1 : 0).ThenBy(v => v.Name, Comparer<string>.Create(AppModel.NaturalCompare)).ToList();

    /// True when `path` is `folder` or inside it.
    static bool Inside(string? path, string? folder)
    {
        if (path == null || folder == null) return false;
        var f = folder.TrimEnd('\\', '/');
        return path.Equals(f, StringComparison.OrdinalIgnoreCase) || path.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase);
    }

    bool autoPickedThisComputer;

    List<CopyItem> Plan => ShootDates.Plan(PickedDays, s.Filter, s.Flat, s.PerDay, s.VideoSubfolder, dateBox.Text, projectBox.Text, SourceName);

    string? Blocker
    {
        get
        {
            if (sourcePath == null) return "Choose a card or folder";
            if (DriveMode)
            {
                if (preparing) return "Preparing the file list…";
                if (pickedEntries.Count == 0) return "Tick the folders to copy";
            }
            else if (picked.Count == 0) return "Tick the dates to copy";
            if (chosen.Count == 0) return "Choose at least one drive";
            if (Destinations.Where(d => chosen.Contains(d.Id)).Any(d => d.Free <= PickedBytes)) return "Not enough space";
            return null;
        }
    }

    /// Called when drives come and go while the screen is open.
    public void DrivesChanged()
    {
        chosen.IntersectWith(Destinations.Select(d => d.Id));
        Rebuild();
    }

    void Pick(string path, VolumeInfo? volume)
    {
        if (path == sourcePath) return;
        sourcePath = path; sourceVolume = volume;
        days = null; picked.Clear(); entries = null; pickedEntries.Clear();
        Rebuild();
        if (DriveMode) { ListTop(path, volume?.Id); return; }
        _ = Task.Run(() => ShootDates.Scan(path)).ContinueWith(t =>
            window.DispatcherQueue.TryEnqueue(() =>
            {
                if (sourcePath != path) return;
                days = t.IsCompletedSuccessfully ? t.Result : [];
                if (t.IsFaulted) model.ShowError("Could not read the source: " + t.Exception?.GetBaseException().Message);
                Rebuild();
            }));
    }

    /// Top-level folders with sizes: from the catalog when the drive is indexed, otherwise counted live.
    void ListTop(string root, string? driveId)
    {
        _ = Task.Run(() =>
        {
            var names = Directory.EnumerateFileSystemEntries(root).Select(p => Path.GetFileName(p)!)
                .Where(n => !n.StartsWith('.') && !SkipAtRoot.Contains(n))
                .Order(Comparer<string>.Create(AppModel.NaturalCompare)).ToList();
            var known = new Dictionary<string, (long, int)>();
            if (driveId != null)
                try { foreach (var c in model.Catalog.FolderTree(driveId).Children) known[c.Name] = (c.Bytes, c.Files); } catch { }
            var list = names.Select(n =>
            {
                var full = Path.Combine(root, n);
                if (File.Exists(full)) return new TopEntry(n, false) { Bytes = new FileInfo(full).Length, Files = 1 };
                var e = new TopEntry(n, true);
                if (known.TryGetValue(n, out var k)) { e.Bytes = k.Item1; e.Files = k.Item2; }
                return e;
            }).ToList();
            window.DispatcherQueue.TryEnqueue(() => { if (sourcePath == root) { entries = list; Rebuild(); } });
            foreach (var e in list.Where(e => e.Bytes == null))
            {
                var items = CopyEngine.SourceFiles(Path.Combine(root, e.Name));
                var (b, f) = (items.Sum(i => i.Size), items.Count);
                window.DispatcherQueue.TryEnqueue(() => { if (sourcePath == root) { e.Bytes = b; e.Files = f; Rebuild(); } });
            }
        });
    }

    async void ChooseThisComputerFolder()
    {
        if (model.ThisComputer is not { } pc) return;
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary;
        WinRT.Interop.InitializeWithWindow.Initialize(picker, window.Hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;
        var rel = Path.GetRelativePath(pc.Root, folder.Path);
        if (rel.StartsWith("..") || Path.IsPathRooted(rel)) { model.ShowError("Choose a folder inside your user folder."); return; }
        s.ThisComputerFolder = rel == "." ? "" : rel.Replace('\\', '/');
        s.Save();
        Rebuild();
    }

    async void ChooseFolder()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, window.Hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) Pick(folder.Path, null);
    }

    // MARK: building

    void Rebuild()
    {
        foreach (var e in new FrameworkElement[] { dateBox, projectBox, intoBox, resultPanel })
            if (e.Parent is Panel p) p.Children.Remove(e);
        sections.Children.Clear();
        fitLabels.Clear();
        sections.Children.Add(SourceSection());
        if (sourcePath != null) sections.Children.Add(DriveMode ? FoldersSection() : DatesSection());
        sections.Children.Add(DestinationSection());
        sections.Children.Add(DriveMode ? IntoSection() : FolderSection());
        sections.Children.Add(OptionsSection());
        UpdateLight();
    }

    UIElement SourceSection()
    {
        var p = new StackPanel { Spacing = 6 };
        if (model.Cards.Count == 0 && sourcePath == null)
            p.Children.Add(Ui.Text("Insert a camera card, or choose a folder.", 13, secondary: true));
        foreach (var c in model.Cards)
            p.Children.Add(Choice(c.Name, Ui.CardGlyph, sourceVolume?.Id == c.Id, () => Pick(c.Root, c)));
        if (DriveMode) p.Children.Add(Choice(sourceVolume!.Name, Ui.DriveGlyph, true, () => { }));
        if (sourcePath != null && sourceVolume == null) p.Children.Add(Choice(SourceName, Ui.FolderGlyph, true, () => { }));
        p.Children.Add(Ui.Link("Choose Folder…", ChooseFolder));
        return Ui.Section("Source", p);
    }

    static UIElement Choice(string name, string glyph, bool selected, Action pick)
    {
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        left.Children.Add(Ui.Icon(glyph, 15));
        left.Children.Add(Ui.Text(name, 14));
        var row = Ui.Row(left, selected ? Ui.Icon("", 14, Ui.Accent) : null);
        var b = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(4, 4, 4, 4),
        };
        b.Click += (_, _) => pick();
        return b;
    }

    static CheckBox Tick(UIElement content, bool on, Action<bool> changed)
    {
        var c = new CheckBox { Content = content, IsChecked = on, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        c.Checked += (_, _) => changed(true);
        c.Unchecked += (_, _) => changed(false);
        return c;
    }

    UIElement DatesSection()
    {
        var p = new StackPanel { Spacing = 6 };
        var filter = new RadioButtons { MaxColumns = 3 };
        foreach (var (f, label) in new[] { (ShotFilter.All, "All"), (ShotFilter.Video, "Video"), (ShotFilter.Photo, "Photos") })
            filter.Items.Add(new RadioButton { Content = label, Tag = f });
        filter.SelectedIndex = (int)s.Filter;
        filter.SelectionChanged += (_, _) => { s.Filter = (ShotFilter)filter.SelectedIndex; s.Save(); Rebuild(); };
        p.Children.Add(filter);

        if (days == null)
        {
            var w = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            w.Children.Add(new ProgressRing { Width = 16, Height = 16, IsActive = true });
            w.Children.Add(Ui.Text("Reading shooting dates…", 13, secondary: true));
            p.Children.Add(w);
        }
        else
        {
            var visible = VisibleDays;
            if (visible.Count == 0) p.Children.Add(Ui.Text(days.Count == 0 ? "No files found." : "Nothing of this kind on the card.", 13, secondary: true));
            else
            {
                var links = new StackPanel { Orientation = Orientation.Horizontal };
                links.Children.Add(Ui.Link("All", () => { foreach (var d in visible) picked.Add(d.Key); Rebuild(); }));
                links.Children.Add(Ui.Link("None", () => { picked.Clear(); Rebuild(); }));
                p.Children.Add(links);
            }
            foreach (var d in visible)
            {
                var text = new StackPanel { Spacing = 2 };
                text.Children.Add(Ui.Text(d.Date.ToString("ddd, d MMM yyyy"), 14));
                text.Children.Add(Ui.Text(Summary(d), 12, secondary: true));
                var row = Ui.Row(text, Ui.Text(Fmt.Bytes(d.Bytes(s.Filter, s.Flat)), 13, secondary: true));
                p.Children.Add(Tick(row, picked.Contains(d.Key), on => { if (on) picked.Add(d.Key); else picked.Remove(d.Key); UpdateLight(); }));
            }
        }
        p.Children.Add(Ui.Text("Nothing is copied until you tick a date.", 12, secondary: true));
        return Ui.Section("Shooting dates", p);
    }

    string Summary(ShootDay d)
    {
        var parts = new List<string>();
        if (s.Filter != ShotFilter.Photo && d.Videos > 0) parts.Add($"{d.Videos} video{(d.Videos == 1 ? "" : "s")}");
        if (s.Filter != ShotFilter.Video && d.Photos > 0) parts.Add($"{d.Photos} photo{(d.Photos == 1 ? "" : "s")}");
        if (s.Filter != ShotFilter.Photo && d.Audio > 0) parts.Add($"{d.Audio} audio");
        if (d.Span(s.Filter) is { } span)
            parts.Add(span.From == span.To ? span.From.ToString("t") : $"{span.From:t}–{span.To:t}");
        return string.Join(" · ", parts);
    }

    UIElement FoldersSection()
    {
        var p = new StackPanel { Spacing = 6 };
        if (entries == null)
        {
            var w = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            w.Children.Add(new ProgressRing { Width = 16, Height = 16, IsActive = true });
            w.Children.Add(Ui.Text("Reading folders…", 13, secondary: true));
            p.Children.Add(w);
        }
        else
        {
            if (entries.Count == 0) p.Children.Add(Ui.Text("The drive is empty.", 13, secondary: true));
            else
            {
                var links = new StackPanel { Orientation = Orientation.Horizontal };
                links.Children.Add(Ui.Link("All", () => { foreach (var e in entries) pickedEntries.Add(e.Name); Rebuild(); }));
                links.Children.Add(Ui.Link("None", () => { pickedEntries.Clear(); Rebuild(); }));
                p.Children.Add(links);
            }
            foreach (var e in entries)
            {
                var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                left.Children.Add(Ui.Icon(e.IsDir ? Ui.FolderGlyph : Ui.FileGlyph, 14));
                left.Children.Add(Ui.Text(e.Name, 14));
                UIElement right = e.Bytes is { } b
                    ? Ui.Text(e.IsDir ? $"{e.Files ?? 0:N0} files · {Fmt.Bytes(b)}" : Fmt.Bytes(b), 13, secondary: true)
                    : new ProgressRing { Width = 14, Height = 14, IsActive = true };
                p.Children.Add(Tick(Ui.Row(left, right), pickedEntries.Contains(e.Name),
                    on => { if (on) pickedEntries.Add(e.Name); else pickedEntries.Remove(e.Name); UpdateLight(); }));
            }
        }
        p.Children.Add(Ui.Text("Folders are copied with everything inside, as they are. The originals stay; delete them yourself once the copies are verified.", 12, secondary: true, wrap: true));
        return Ui.Section("Folders", p);
    }

    UIElement DestinationSection()
    {
        var p = new StackPanel { Spacing = 6 };
        var dests = Destinations;
        if (dests.Count == 0) p.Children.Add(Ui.Text("Connect a drive to copy to.", 13, secondary: true));
        // With no other drive connected, the computer is the obvious destination (once, so it can be unticked).
        if (!autoPickedThisComputer && chosen.Count == 0 && dests.Count == 1 && dests[0].IsThisComputer)
        {
            chosen.Add(dests[0].Id); autoPickedThisComputer = true;
        }
        foreach (var v in dests)
        {
            var fit = Ui.Text("", 13);
            fitLabels[v.Id] = fit;
            UIElement name = Ui.Text(v.Name, 14);
            if (v.IsThisComputer)
            {
                var label = new StackPanel { Spacing = 1 };
                label.Children.Add(Ui.Text(v.Name, 14));
                label.Children.Add(Ui.Text(v.Root, 12, secondary: true));
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                row.Children.Add(label);
                row.Children.Add(Ui.Link("Change…", ChooseThisComputerFolder));
                name = row;
            }
            p.Children.Add(Tick(Ui.Row(name, fit), chosen.Contains(v.Id),
                on => { if (on) chosen.Add(v.Id); else chosen.Remove(v.Id); UpdateLight(); }));
        }
        return Ui.Section("Destinations", p);
    }

    UIElement FolderSection()
    {
        var perDay = new ToggleSwitch { Header = "A folder for each shooting date", IsOn = s.PerDay };
        perDay.Toggled += (_, _) => { s.PerDay = perDay.IsOn; s.Save(); Rebuild(); };
        var keep = new CheckBox { Content = "Keep the card's folders", IsChecked = !s.Flat };
        keep.Checked += (_, _) => { s.Flat = false; s.Save(); Rebuild(); };
        keep.Unchecked += (_, _) => { s.Flat = true; s.Save(); Rebuild(); };
        var p = new StackPanel { Spacing = 8 };
        p.Children.Add(perDay);
        p.Children.Add(dateBox);
        p.Children.Add(projectBox);
        p.Children.Add(keep);
        if (s.Flat)
        {
            var video = new CheckBox { Content = "Video in a video folder", IsChecked = s.VideoSubfolder };
            ToolTipService.SetToolTip(video, "When a day has both photos and video, photos always go into photo\\. Video stays at the top unless this is on.");
            video.Checked += (_, _) => { s.VideoSubfolder = true; s.Save(); UpdateLight(); };
            video.Unchecked += (_, _) => { s.VideoSubfolder = false; s.Save(); UpdateLight(); };
            p.Children.Add(video);
        }
        p.Children.Add(Ui.Row(Ui.Text("Result", 13, secondary: true), resultPanel));
        p.Children.Add(Ui.Text((s.PerDay ? "{date} is the shooting date" : "{date} is today")
            + ". Also {year}, {month}, {day}, {source}; / makes subfolders. "
            + (s.Flat ? "Files go straight into the folder; a day with photos and video puts photos in photo\\. Thumbnails and card indexes stay on the card."
                      : "The card's own folders, sidecars and indexes are copied as they are."), 12, secondary: true, wrap: true));
        return Ui.Section("Folder", p);
    }

    UIElement IntoSection()
    {
        var p = new StackPanel { Spacing = 8 };
        p.Children.Add(intoBox);
        p.Children.Add(Ui.Row(Ui.Text("Result", 13, secondary: true), resultPanel));
        p.Children.Add(Ui.Text("Leave empty to put the folders at the top of each drive. / makes subfolders.", 12, secondary: true, wrap: true));
        return Ui.Section("Folder", p);
    }

    UIElement OptionsSection()
    {
        var p = new StackPanel { Spacing = 4 };
        CheckBox Opt(string text, bool value, Action<bool> set)
        {
            var c = new CheckBox { Content = text, IsChecked = value };
            c.Checked += (_, _) => { set(true); s.Save(); };
            c.Unchecked += (_, _) => { set(false); s.Save(); };
            return c;
        }
        p.Children.Add(Opt("Verify every copy (XXH64, read back from disk)", s.Verify, v => s.Verify = v));
        p.Children.Add(Opt("Update the catalog after copying", s.IndexAfter, v => s.IndexAfter = v));
        if (!DriveMode)
        {
            var eject = Opt("Eject the card when copies are verified", s.EjectSource, v => s.EjectSource = v);
            eject.IsEnabled = sourceVolume != null;
            p.Children.Add(eject);
        }
        return Ui.Section("Options", p);
    }

    /// Updates what depends on ticks and typing without rebuilding the controls.
    void UpdateLight()
    {
        long bytes = PickedBytes;
        bool any = DriveMode ? pickedEntries.Count > 0 : picked.Count > 0;
        foreach (var v in Destinations)
        {
            if (!fitLabels.TryGetValue(v.Id, out var t)) continue;
            if (!any) { t.Text = $"{Fmt.Bytes(v.Free)} free"; t.Foreground = Ui.Secondary; }
            else if (v.Free > bytes) { t.Text = $"fits · {Fmt.Bytes(v.Free)} free"; t.Foreground = Ui.Green; }
            else { t.Text = $"needs {Fmt.Bytes(bytes - v.Free)} more"; t.Foreground = Ui.Red; }
        }

        resultPanel.Children.Clear();
        List<string> folders;
        if (DriveMode)
        {
            var into = CleanInto;
            folders = PickedEntries.Select(e => into.Length == 0 ? e.Name : into + "/" + e.Name).ToList();
            if (folders.Count == 0) folders = [into.Length == 0 ? "/" : into + "/"];
        }
        else
        {
            folders = Plan.Select(i => i.Folder).Distinct().Order(StringComparer.Ordinal).ToList();
            if (folders.Count == 0) folders = [ShootDates.FolderName(dateBox.Text, projectBox.Text, SourceName, DateTime.Now)];
        }
        foreach (var f in folders.Take(4)) resultPanel.Children.Add(Ui.Text(f, 13));
        if (folders.Count > 4) resultPanel.Children.Add(Ui.Text($"and {folders.Count - 4} more", 13, secondary: true));

        var blocker = Blocker;
        footerText.Text = blocker ?? $"{PickedFiles:N0} files · {Fmt.Bytes(bytes)} to {chosen.Count} drive{(chosen.Count == 1 ? "" : "s")}";
        start.IsEnabled = blocker == null;
    }

    void Start()
    {
        if (sourcePath is not { } src || Blocker != null) return;
        var dests = Destinations.Where(d => chosen.Contains(d.Id)).ToList();
        if (DriveMode) { StartDriveCopy(src, dests); return; }
        var pickedDays = PickedDays;
        var label = pickedDays.Count == 1 ? pickedDays[0].Key : $"{pickedDays.Count} dates";
        model.StartCopy(new CopyRequest(src, $"{SourceName} ({label})", sourceVolume, dests, Plan,
                                        s.Verify, s.IndexAfter, s.EjectSource && sourceVolume != null));
        model.CloseCopy();
    }

    void StartDriveCopy(string src, List<VolumeInfo> dests)
    {
        var picks = PickedEntries;
        var into = CleanInto;
        var label = picks.Count == 1 ? picks[0].Name : $"{picks.Count} folders";
        var name = SourceName;
        var vol = sourceVolume;
        preparing = true;
        UpdateLight();
        _ = Task.Run(() =>
        {
            var items = new List<CopyItem>();
            foreach (var e in picks)
            {
                var full = Path.Combine(src, e.Name);
                if (e.IsDir)
                    items.AddRange(CopyEngine.SourceFiles(full).Select(i => i with { Rel = e.Name + "/" + i.Rel, Folder = into }));
                else
                {
                    var fi = new FileInfo(full);
                    items.Add(new CopyItem(full, e.Name, fi.Length, fi.LastWriteTime, fi.CreationTime) { Folder = into });
                }
            }
            window.DispatcherQueue.TryEnqueue(() =>
            {
                preparing = false;
                model.StartCopy(new CopyRequest(src, $"{name} ({label})", vol, dests, items, s.Verify, s.IndexAfter, false));
                model.CloseCopy();
            });
        });
    }
}
