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
                n => { foreach (var i in list) n.Children.Add(ItemNode(i, drive)); }, expanded: true));
        }
    }

    FrameworkElement Header(List<ProjectItem> items)
    {
        var drives = items.Select(i => i.DriveId).Distinct().ToList();
        int online = drives.Count(model.Connected.ContainsKey);
        int missing = items.Count(i => !i.Found);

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
        stats.Children.Add(Ui.Text($"{Fmt.Bytes(items.Sum(i => i.Bytes))} · {items.Sum(i => i.Files):N0} files", 13));
        stats.Children.Add(Ui.Text($"{drives.Count} {(drives.Count == 1 ? "drive" : "drives")}, {online} connected", 13, secondary: true));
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

        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(16, 12, 16, 10) };
        panel.Children.Add(Ui.Row(title, more));
        panel.Children.Add(stats);
        panel.Children.Add(notes);
        return panel;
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

    TreeViewNode ItemNode(ProjectItem it, Drive? d)
    {
        if (it.IsFolder && it.Found && d != null)
        {
            bool open = (Environment.GetEnvironmentVariable("DRIVESHELF_OPEN_FOLDER") ?? "").Split(';').Contains(d.Name + "/" + it.Path);
            return tree.Lazy(() => ItemLabel(it), n =>
            {
                try { tree.FillFolder(n, d, it.Path, model.Catalog.FolderTree(d.Id, it.Path).Children); }
                catch (Exception e) { model.ShowError(e.Message); }
            }, open);
        }
        return FolderTree.Leaf(() => ItemLabel(it));
    }

    FrameworkElement ItemLabel(ProjectItem it)
    {
        var glyph = it.IsFolder ? (it.Path.Length == 0 ? Ui.DriveGlyph : Ui.FolderGlyph) : Ui.FileGlyph;
        var extra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (it.Parent.Length > 0) extra.Children.Add(Ui.Text(it.Parent + "/", 12, secondary: true));
        if (!it.Found) { var t = Ui.Text("not found", 12); t.Foreground = Ui.Orange; extra.Children.Add(t); }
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
        menu.Items.Add(Ui.Item("Remove from Project", () => model.RemoveFromProject(it)));
        label.ContextFlyout = menu;
        return label;
    }
}
