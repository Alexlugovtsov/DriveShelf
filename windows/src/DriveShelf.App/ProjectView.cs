using DriveShelf.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace DriveShelf.App;

/// One project: its folders and files from any drives, with totals and where everything is.
sealed class ProjectView
{
    public Grid Root { get; } = new();
    readonly AppModel model;
    readonly Project project;
    readonly FolderTree tree;

    public ProjectView(AppModel model, Project project)
    {
        this.model = model;
        this.project = project;
        tree = new FolderTree(model);
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(tree.View, 1);
        tree.View.Margin = new Thickness(4, 0, 8, 8);
        Root.Children.Add(tree.View);
        Load();
    }

    async void Load()
    {
        var catalog = model.Catalog;
        var id = project.Id;
        List<ProjectItem> items;
        try { items = await Task.Run(() => catalog.ProjectItems(id)); }
        catch (Exception e) { model.ShowError(e.Message); return; }
        Root.Children.Add(Header(items));

        if (items.Count == 0)
        {
            tree.View.RootNodes.Add(FolderTree.Leaf(() => Ui.Text(
                "Nothing here yet. Right-click a folder or file in All Folders or Browse by Drive and choose Add to Project. Folders and files can be on different drives.",
                13, secondary: true, wrap: true)));
            return;
        }
        // Connected drives first, then by name.
        var groups = items.GroupBy(i => i.DriveId)
            .OrderBy(g => model.Connected.ContainsKey(g.Key) ? 0 : 1)
            .ThenBy(g => model.DriveName(g.Key), Comparer<string>.Create(FolderNode.NaturalCompare));
        foreach (var g in groups)
        {
            var list = g.OrderBy(i => i.Path, Comparer<string>.Create(FolderNode.NaturalCompare)).ToList();
            var drive = model.Drives.FirstOrDefault(d => d.Id == g.Key);
            tree.View.RootNodes.Add(tree.Lazy(() => DriveHeader(g.Key, drive, list),
                n => { foreach (var i in list) n.Children.Add(ItemNode(i, drive, items)); }, expanded: true));
        }
    }

    FrameworkElement Header(List<ProjectItem> items)
    {
        var drives = items.Select(i => i.DriveId).Distinct().ToList();
        int online = drives.Count(model.Connected.ContainsKey);
        int missing = items.Count(i => !i.Found);
        var byId = items.ToDictionary(i => i.Id);
        var states = items.Where(i => i.BackupOf is { } o && byId.ContainsKey(o)).Select(i => i.BackupStateFor(byId[i.BackupOf!.Value])).ToList();
        int bad = states.Count(st => st != BackupState.Ok);
        var originals = items.Where(i => i.BackupOf == null).ToList();
        int unprotected = originals.Count(o => !items.Any(b => b.BackupOf == o.Id && b.BackupStateFor(o) == BackupState.Ok));
        long backupBytes = items.Where(i => i.BackupOf != null).Sum(i => i.Bytes);

        var title = Ui.Text(project.Name, 22, bold: true);
        var more = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 } };
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.Item("Rename…", () => model.RenameProject(project)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Ui.Item("Delete Project…", () => model.DeleteProject(project)));
        more.Flyout = menu;
        ToolTipService.SetToolTip(more, "Deleting a project leaves its folders and files on the drives");

        var stats = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        stats.Children.Add(Ui.Text($"{items.Count} {(items.Count == 1 ? "item" : "items")}", 13));
        // Totals count originals only; backups are copies of them.
        stats.Children.Add(Ui.Text($"{Fmt.Bytes(originals.Sum(i => i.Bytes))} · {originals.Sum(i => i.Files):N0} files", 13));
        if (backupBytes > 0) stats.Children.Add(Ui.Text($"+ {Fmt.Bytes(backupBytes)} in backups", 13, secondary: true));
        stats.Children.Add(Ui.Text($"{drives.Count} {(drives.Count == 1 ? "drive" : "drives")}, {online} connected", 13, secondary: true));
        if (states.Count > 0)
        {
            var b = Ui.Text(bad == 0 ? $"✓ {states.Count} backups OK" : $"⚠ {bad} of {states.Count} backups need a look", 13);
            b.Foreground = bad == 0 ? Ui.Green : Ui.Orange;
            ToolTipService.SetToolTip(b, "A good backup sits on another drive and has the same size and number of files as its original");
            stats.Children.Add(b);
            if (unprotected > 0) stats.Children.Add(Ui.Text($"{unprotected} without a good backup", 13, secondary: true));
        }
        if (missing > 0)
        {
            var m = Ui.Text($"⚠ {missing} not found", 13);
            m.Foreground = Ui.Orange;
            ToolTipService.SetToolTip(m, "Moved, renamed or deleted since it was added, or the drive was forgotten. Update the drive's index to check.");
            stats.Children.Add(m);
        }

        var notes = new TextBox { PlaceholderText = "Notes", Text = project.Notes ?? "", AcceptsReturn = false };
        notes.LostFocus += (_, _) => { if (notes.Text != (project.Notes ?? "")) model.SaveNotes(project, notes.Text); };
        notes.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) model.SaveNotes(project, notes.Text); };

        var cost = new TextBox { PlaceholderText = "Cost (optional)", Text = project.Cost ?? "", Width = 170 };
        cost.LostFocus += (_, _) => { if (cost.Text.Trim() != (project.Cost ?? "")) model.SetCost(project, cost.Text); };
        cost.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) model.SetCost(project, cost.Text); };
        var costRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        costRow.Children.Add(Ui.Text("Cost", 13, secondary: true));
        costRow.Children.Add(cost);

        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16, 12, 16, 10) };
        panel.Children.Add(Ui.Row(title, more));
        panel.Children.Add(stats);
        panel.Children.Add(Ui.Row(FinalRow(), costRow));
        panel.Children.Add(notes);
        return panel;
    }

    /// The project's final file: where it is, whether that drive is connected; or a button to choose one.
    FrameworkElement FinalRow()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Ui.Text("Final file", 13, secondary: true));
        if (project.FinalDriveId is not { } d || project.FinalPath is not { } path)
        {
            var b = Ui.Button("Set Final File…", () => model.ChooseFinal(project));
            ToolTipService.SetToolTip(b, "Optional: the finished film or export. Or right-click any file and choose Set as Final File of.");
            row.Children.Add(b);
            return row;
        }
        bool on = model.Connected.ContainsKey(d);
        row.Children.Add(Ui.Text(path[(path.LastIndexOf('/') + 1)..], 13, bold: true));
        var chip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        chip.Children.Add(Ui.Dot(on ? Ui.Green : Ui.Gray, 6));
        chip.Children.Add(Ui.Text(model.DriveName(d), 12, bold: true));
        row.Children.Add(new Border { Child = chip, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(10), Background = Ui.Res("SubtleFillColorSecondaryBrush") });
        var f = model.Catalog.FileInfo(d, path);
        if (f != null) row.Children.Add(Ui.Text(Fmt.Bytes(f.Size), 12, secondary: true));
        else { var t = Ui.Text("not in the catalog", 12); t.Foreground = Ui.Orange; row.Children.Add(t); }
        var more = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 12 }, Padding = new Thickness(6, 2, 6, 2) };
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.Item("Show in Explorer", () => model.Reveal(d, path), on && f != null));
        menu.Items.Add(Ui.Item("Copy Path", () => { var p = new DataPackage(); p.SetText($"{model.DriveName(d)}/{path}"); Clipboard.SetContent(p); }));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Ui.Item("Choose Another…", () => model.ChooseFinal(project)));
        menu.Items.Add(Ui.Item("Clear", () => model.SetFinal(project, null, null)));
        more.Flyout = menu;
        row.Children.Add(more);
        ToolTipService.SetToolTip(row, $"Final file: {model.DriveName(d)}/{path}");
        return row;
    }

    FrameworkElement DriveHeader(string id, Drive? d, List<ProjectItem> list)
    {
        bool on = model.Connected.ContainsKey(id);
        var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        name.Children.Add(Ui.Dot(on ? Ui.Green : Ui.Gray, 7));
        name.Children.Add(Ui.Text(d?.Name ?? "Forgotten drive", 15, bold: true));
        if (!on) name.Children.Add(Ui.Text(d == null ? "not in the catalog" : "offline", 12, secondary: true));
        var h = Ui.Row(name, Ui.Text($"{list.Count} · {Fmt.Bytes(list.Sum(i => i.Bytes))}", 12, secondary: true));
        h.Margin = new Thickness(0, 6, 0, 2);
        return h;
    }

    TreeViewNode ItemNode(ProjectItem it, Drive? d, List<ProjectItem> all)
    {
        if (it.IsFolder && it.Found && d != null)
        {
            bool open = (Environment.GetEnvironmentVariable("DRIVESHELF_OPEN_FOLDER") ?? "").Split(';').Contains(d.Name + "/" + it.Path);
            return tree.Lazy(() => ItemLabel(it, all), n =>
            {
                try { tree.FillFolder(n, d, it.Path, model.Catalog.FolderTree(d.Id, it.Path).Children); }
                catch (Exception e) { model.ShowError(e.Message); }
            }, open);
        }
        return FolderTree.Leaf(() => ItemLabel(it, all));
    }

    /// "Backup · OK" on a backup; "2 backups" on an original that has some.
    FrameworkElement? BackupBadge(ProjectItem it, List<ProjectItem> all)
    {
        if (it.BackupOf is { } oid && all.FirstOrDefault(o => o.Id == oid) is { } o)
        {
            var st = it.BackupStateFor(o);
            var (text, color, why) = st switch
            {
                BackupState.Ok => ("✓ Backup · OK", Ui.Green, $"Same size and file count as {o.Path} on {model.DriveName(o.DriveId)}"),
                BackupState.Differs => ("⚠ Backup · differs", Ui.Orange, $"Size or file count differ from {o.Path} on {model.DriveName(o.DriveId)}: the backup may be incomplete or out of date"),
                BackupState.SameDrive => ("⚠ Backup on the same drive", Ui.Red, $"Lies on {model.DriveName(o.DriveId)} like its original: it does not protect against losing that drive"),
                _ => ("⚠ Backup · not found", Ui.Orange, "The backup or its original is not in the catalog"),
            };
            var t = Ui.Text(text, 12);
            t.Foreground = color;
            ToolTipService.SetToolTip(t, $"Backup of {model.DriveName(o.DriveId)}/{o.Path}\n{why}");
            return t;
        }
        var backups = all.Where(b => b.BackupOf == it.Id).ToList();
        if (backups.Count == 0) return null;
        int good = backups.Count(b => b.BackupStateFor(it) == BackupState.Ok);
        var badge = Ui.Text(good == backups.Count ? $"{backups.Count} backup{(backups.Count == 1 ? "" : "s")}" : $"{good} of {backups.Count} backups OK", 12, secondary: good > 0);
        if (good == 0) badge.Foreground = Ui.Orange;
        ToolTipService.SetToolTip(badge, string.Join("\n", backups.Select(b => $"{model.DriveName(b.DriveId)}/{b.Path}")));
        return badge;
    }

    FrameworkElement ItemLabel(ProjectItem it, List<ProjectItem> all)
    {
        var glyph = it.IsFolder ? (it.Path.Length == 0 ? Ui.DriveGlyph : Ui.FolderGlyph) : Ui.FileGlyph;
        var extra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (it.Parent.Length > 0) extra.Children.Add(Ui.Text(it.Parent + "/", 12, secondary: true));
        if (!it.Found) { var t = Ui.Text("not found", 12); t.Foreground = Ui.Orange; extra.Children.Add(t); }
        if (BackupBadge(it, all) is { } badge) extra.Children.Add(badge);
        var label = FolderTree.Line(Ui.Icon(glyph, 14, it.Found ? Ui.Secondary : Ui.Orange), Ui.Text(it.Path.Length == 0 ? "Whole drive" : it.Name, 13),
            it.IsFolder && it.Found ? $"{it.Files:N0} files" : "", it.Found ? Fmt.Bytes(it.Bytes) : "", extra);
        ToolTipService.SetToolTip(label, $"{model.DriveName(it.DriveId)}/{it.Path}");
        var menu = new MenuFlyout();
        menu.Items.Add(Ui.Item("Show in Explorer", () => model.Reveal(it.DriveId, it.Path), model.Connected.ContainsKey(it.DriveId) && it.Found));
        menu.Items.Add(Ui.Item("Copy Path", () =>
        {
            var p = new DataPackage();
            p.SetText($"{model.DriveName(it.DriveId)}/{it.Path}");
            Clipboard.SetContent(p);
        }));
        menu.Items.Add(new MenuFlyoutSeparator());
        var candidates = all.Where(o => o.Id != it.Id && o.BackupOf == null && o.IsFolder == it.IsFolder).ToList();
        if (candidates.Count > 0)
        {
            var sub = new MenuFlyoutSubItem { Text = "Backup Of" };
            foreach (var o in candidates)
                sub.Items.Add(Ui.Item($"{(o.Path.Length == 0 ? "Whole drive" : o.Name)} — {model.DriveName(o.DriveId)}{(o.DriveId == it.DriveId ? " (same drive)" : "")}",
                                      () => model.SetBackup(it, o)));
            menu.Items.Add(sub);
        }
        if (it.BackupOf != null)
        {
            menu.Items.Add(Ui.Item("Make This the Original", () => model.MakeOriginal(it)));
            menu.Items.Add(Ui.Item("Not a Backup", () => model.SetBackup(it, null)));
        }
        if (!it.IsFolder) menu.Items.Add(Ui.Item("Set as Final File", () => model.SetFinal(project, it.DriveId, it.Path)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Ui.Item("Remove from Project", () => model.RemoveFromProject(it)));
        label.ContextFlyout = menu;
        return label;
    }
}
