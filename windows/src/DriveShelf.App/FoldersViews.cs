using DriveShelf.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Markup;
using Windows.ApplicationModel.DataTransfer;

namespace DriveShelf.App;

/// Shared pieces for the folder views: a TreeView whose folders load their subfolders and files
/// from the catalog only when opened, so even drives with 100,000 files stay quick.
sealed class FolderTree
{
    /// What a node holds: a recipe for its row. The row is built each time the node is shown,
    /// because TreeView recycles its containers and an element can only have one parent.
    sealed class Row(Func<FrameworkElement> make) { public FrameworkElement Make() => make(); }

    sealed class RowConverter : IValueConverter
    {
        public object? Convert(object value, Type targetType, object parameter, string language) => value is Row r ? r.Make() : value;
        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
    }

    static DataTemplate? template;
    static DataTemplate Template()
    {
        if (template != null) return template;
        Application.Current.Resources["DriveShelfRowConverter"] = new RowConverter();
        template = (DataTemplate)XamlReader.Load("""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <TreeViewItem HorizontalContentAlignment="Stretch"
                            Content="{Binding Content, Converter={StaticResource DriveShelfRowConverter}}" />
            </DataTemplate>
            """);
        return template;
    }

    public TreeView View { get; } = new() { SelectionMode = TreeViewSelectionMode.None, CanDragItems = false, CanReorderItems = false };
    readonly AppModel model;
    readonly Dictionary<TreeViewNode, Action<TreeViewNode>> fillers = [];

    public FolderTree(AppModel model)
    {
        this.model = model;
        View.ItemTemplate = Template();
        View.Expanding += (_, e) =>
        {
            if (!e.Node.HasUnrealizedChildren || !fillers.Remove(e.Node, out var fill)) return;
            e.Node.HasUnrealizedChildren = false;
            fill(e.Node);
        };
    }

    public void Clear() { View.RootNodes.Clear(); fillers.Clear(); }

    /// A node whose children are created by `fill` on first expand.
    public TreeViewNode Lazy(Func<FrameworkElement> row, Action<TreeViewNode> fill, bool expanded = false)
    {
        var n = new TreeViewNode { Content = new Row(row), HasUnrealizedChildren = true };
        fillers[n] = fill;
        if (expanded) { n.HasUnrealizedChildren = false; fillers.Remove(n); fill(n); n.IsExpanded = true; }
        return n;
    }

    // For screenshots and testing: DRIVESHELF_OPEN_FOLDER="<drive>/<path>[;…]" opens those folders.
    static readonly string[] openAtStart = (Environment.GetEnvironmentVariable("DRIVESHELF_OPEN_FOLDER") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);

    /// A node without children.
    public static TreeViewNode Leaf(Func<FrameworkElement> row) => new() { Content = new Row(row) };

    public TreeViewNode Folder(Drive d, FolderNode f, Func<FrameworkElement>? label = null) =>
        Lazy(label ?? (() => FolderLabel(d, f)), n => FillFolder(n, d, f.Path, f.Children), openAtStart.Contains(d.Name + "/" + f.Path));

    /// Subfolders, then the files directly inside.
    public void FillFolder(TreeViewNode parent, Drive d, string path, List<FolderNode> subfolders)
    {
        foreach (var c in subfolders) parent.Children.Add(Folder(d, c));
        List<FileRecord> files;
        try { files = model.Catalog.Files(d.Id, path); } catch (Exception e) { model.ShowError(e.Message); return; }
        foreach (var f in files) parent.Children.Add(Leaf(() => FileLabel(d, f)));
    }

    public FrameworkElement FolderLabel(Drive d, FolderNode f, string? title = null)
    {
        var row = Line(Ui.Icon(Ui.FolderGlyph, 14, Ui.Secondary), Ui.Text(title ?? f.Name, 13), $"{f.Files:N0} files", Fmt.Bytes(f.Bytes));
        ToolTipService.SetToolTip(row, $"{d.Name}/{f.Path}\n{f.Files:N0} files");
        row.ContextFlyout = PathMenu(d, f.Path, true);
        return row;
    }

    FrameworkElement FileLabel(Drive d, FileRecord f)
    {
        var glyph = f.Kind switch { MediaKind.Video => "", MediaKind.Photo => "", MediaKind.Audio => "", _ => Ui.FileGlyph };
        var row = Line(Ui.Icon(glyph, 13, Ui.Secondary), Ui.Text(f.Name, 13), f.Modified?.LocalDateTime.ToString("d") ?? "", Fmt.Bytes(f.Size));
        ToolTipService.SetToolTip(row, f.Path);
        row.ContextFlyout = PathMenu(d, f.Path, false);
        return row;
    }

    /// icon · name · extra ……… chip · detail · size. The name keeps at least 180 px; on a narrow
    /// window the right-hand columns are cut off rather than the name.
    public static Grid Line(UIElement icon, UIElement name, string detail, string size, UIElement? extra = null, UIElement? chip = null)
    {
        var g = new Grid { ColumnSpacing = 8, MinHeight = 28 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 180 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 70 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        void Put(UIElement e, int c) { Grid.SetColumn((FrameworkElement)e, c); g.Children.Add(e); }
        Put(icon, 0);
        Put(name, 1);
        if (extra != null) Put(extra, 2);
        if (chip != null) Put(chip, 3);
        var dt = Ui.Text(detail, 12, secondary: true); dt.HorizontalAlignment = HorizontalAlignment.Right; Put(dt, 4);
        var st = Ui.Text(size, 12, secondary: true); st.HorizontalAlignment = HorizontalAlignment.Right; Put(st, 5);
        return g;
    }

    public MenuFlyout PathMenu(Drive d, string path, bool isFolder)
    {
        var m = new MenuFlyout();
        m.Items.Add(Ui.Item("Show in Explorer", () => model.Reveal(d, path), model.IsConnected(d)));
        m.Items.Add(Ui.Item("Copy Path", () =>
        {
            var p = new DataPackage();
            p.SetText($"{d.Name}/{path}");
            Clipboard.SetContent(p);
        }));
        m.Items.Add(new MenuFlyoutSeparator());
        m.Items.Add(AddToProjectMenu(model, [new ProjectTarget(d.Id, path, isFolder)]));
        if (!isFolder && model.Projects.Count > 0)
        {
            var fin = new MenuFlyoutSubItem { Text = "Set as Final File of" };
            foreach (var p in model.Projects) fin.Items.Add(Ui.Item(p.Name, () => model.SetFinal(p, d.Id, path)));
            m.Items.Add(fin);
        }
        return m;
    }

    /// "Add to Project" submenu: every project, then "New Project…".
    public static MenuFlyoutSubItem AddToProjectMenu(AppModel model, IReadOnlyList<ProjectTarget> targets)
    {
        var sub = new MenuFlyoutSubItem { Text = targets.Count > 1 ? $"Add {targets.Count} to Project" : "Add to Project" };
        Fill(sub.Items, model, () => targets);
        return sub;
    }

    /// Projects, then "New Project…"; `targets` is read when an item is clicked.
    public static void Fill(IList<MenuFlyoutItemBase> items, AppModel model, Func<IReadOnlyList<ProjectTarget>> targets)
    {
        foreach (var p in model.Projects) items.Add(Ui.Item(p.Name, () => model.AddToProject(p, targets())));
        if (model.Projects.Count > 0) items.Add(new MenuFlyoutSeparator());
        items.Add(Ui.Item("New Project…", () => model.NewProject(targets())));
    }
}

/// Every drive's folders and files in one tree, including drives that are not connected.
/// Typing in the filter lists matching folders from all drives instead.
sealed class BrowseView
{
    public Grid Root { get; } = new();
    readonly AppModel model;
    readonly FolderTree tree;
    readonly TextBox filter = new() { PlaceholderText = "Filter folders", Width = 240 };
    readonly TextBlock status = Ui.Text("", 13, secondary: true);
    Dictionary<string, FolderNode>? all;

    public BrowseView(AppModel model)
    {
        this.model = model;
        tree = new FolderTree(model);
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var top = Ui.Row(status, filter);
        top.Margin = new Thickness(16, 10, 16, 6);
        Root.Children.Add(top);
        Grid.SetRow(tree.View, 1);
        tree.View.Margin = new Thickness(4, 0, 8, 8);
        Root.Children.Add(tree.View);
        var delay = Root.DispatcherQueue.CreateTimer();
        delay.Interval = TimeSpan.FromMilliseconds(250);
        delay.IsRepeating = false;
        delay.Tick += (_, _) => Render();
        filter.TextChanged += (_, _) => { delay.Stop(); delay.Start(); };
        Render();
    }

    IEnumerable<Drive> Drives => model.Drives.Where(d => !model.IsCard(d.Id)).OrderBy(d => d.Name, Comparer<string>.Create(FolderNode.NaturalCompare));

    async void Render()
    {
        tree.Clear();
        var q = filter.Text.Trim();
        if (q.Length == 0)
        {
            status.Text = $"{Drives.Count()} drives";
            foreach (var d in Drives) tree.View.RootNodes.Add(DriveNode(d));
            return;
        }
        status.Text = "Searching…";
        all ??= await Task.Run(() => model.Catalog.AllFolderTrees());
        if (filter.Text.Trim() != q) return;
        var drives = model.Drives.ToDictionary(d => d.Id);
        var hits = new List<(Drive d, FolderNode f)>();
        foreach (var (id, root) in all)
        {
            if (!drives.TryGetValue(id, out var d)) continue;
            var stack = new Stack<FolderNode>(root.Children);
            while (stack.Count > 0 && hits.Count < 500)
            {
                var n = stack.Pop();
                if (n.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)) hits.Add((d, n));
                foreach (var c in n.Children) stack.Push(c);
            }
        }
        hits.Sort((a, b) => FolderNode.NaturalCompare(a.f.Path, b.f.Path));
        status.Text = hits.Count >= 500 ? "First 500 folders. Type more to narrow it down." : $"{hits.Count} folders";
        foreach (var (d, f) in hits) tree.View.RootNodes.Add(tree.Folder(d, f, () => tree.FolderLabel(d, f, $"{d.Name}  ›  {f.Path}")));
    }

    TreeViewNode DriveNode(Drive d)
    {
        bool open = Environment.GetEnvironmentVariable("DRIVESHELF_BROWSE_EXPAND") == d.Name;   // screenshots and testing
        return tree.Lazy(() => DriveLabel(d), n =>
        {
            if (d.LastIndexed == null)
            {
                n.Children.Add(FolderTree.Leaf(() => Ui.Text(Volumes.IsThisComputer(d.Id) ? "Folders you copy to this PC appear here." : $"Index {d.Name} once to see its folders, even after you unplug it.", 13, secondary: true)));
                return;
            }
            var root = model.Catalog.FolderTree(d.Id);
            tree.FillFolder(n, d, "", root.Children);
        }, open);
    }

    FrameworkElement DriveLabel(Drive d)
    {
        bool on = model.IsConnected(d);
        var name = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        name.Children.Add(Ui.Text(d.Name, 14, bold: true));
        if (!on) name.Children.Add(Ui.Text("offline", 12, secondary: true));
        var icon = new Grid();
        icon.Children.Add(Ui.Icon(Ui.DriveGlyph, 16, Ui.Secondary));
        var dot = Ui.Dot(on ? Ui.Green : Ui.Gray, 7);
        dot.HorizontalAlignment = HorizontalAlignment.Right; dot.VerticalAlignment = VerticalAlignment.Bottom;
        icon.Children.Add(dot);
        var label = FolderTree.Line(icon, name, d.LastIndexed == null ? "not indexed" : $"{d.FileCount:N0} files", Fmt.Bytes(d.Capacity - d.Free));
        return label;
    }
}

/// Every drive's project folders in one list, as if they were all on one drive: grouped by year,
/// sorted by name, so the same folder on two drives sits on two neighbouring rows.
sealed class AllFoldersView
{
    public Grid Root { get; } = new();
    readonly AppModel model;
    readonly FolderTree tree;
    readonly TextBox filter = new() { PlaceholderText = "Filter folders or drives", Width = 240 };
    readonly CheckBox duplicatesOnly = new() { Content = "Duplicates only", MinWidth = 0 };
    readonly ComboBox order = new() { Items = { "Newest first", "Oldest first" }, SelectedIndex = 0 };
    readonly TextBlock status = Ui.Text("Reading the catalog…", 14, bold: true);
    readonly TextBlock selectedText = Ui.Text("", 13, secondary: true);
    readonly DropDownButton addButton = new() { Content = "Add to Project" };
    readonly StackPanel selectionBar = new() { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
    readonly Dictionary<TreeViewNode, Entry> entryOf = [];
    List<Entry> entries = [];

    sealed class Entry(Drive drive, FolderNode node)
    {
        public Drive Drive { get; } = drive;
        public FolderNode Node { get; } = node;
        public int? Year { get; } = node.Year;
        public int Copies { get; set; } = 1;          // drives holding a folder with this name
        public bool Identical { get; set; } = true;   // all copies have the same size and file count
    }

    public AllFoldersView(AppModel model)
    {
        this.model = model;
        tree = new FolderTree(model);
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        controls.Children.Add(duplicatesOnly); controls.Children.Add(order); controls.Children.Add(filter);
        // Tick folders (or a whole year) to add several to a project at once.
        tree.View.SelectionMode = TreeViewSelectionMode.Multiple;
        tree.View.SelectionChanged += (_, _) => UpdateSelection();
        var addMenu = new MenuFlyout();
        addMenu.Opening += (_, _) => { addMenu.Items.Clear(); FolderTree.Fill(addMenu.Items, model, Targets); };
        addButton.Flyout = addMenu;
        selectionBar.Children.Add(selectedText);
        selectionBar.Children.Add(addButton);
        selectionBar.Children.Add(Ui.Link("Deselect", () => tree.View.SelectedNodes.Clear()));
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        left.Children.Add(status); left.Children.Add(selectionBar);
        var top = Ui.Row(left, controls);
        top.Margin = new Thickness(16, 10, 16, 6);
        Root.Children.Add(top);
        Grid.SetRow(tree.View, 1);
        tree.View.Margin = new Thickness(4, 0, 8, 8);
        Root.Children.Add(tree.View);

        var delay = Root.DispatcherQueue.CreateTimer();
        delay.Interval = TimeSpan.FromMilliseconds(250);
        delay.IsRepeating = false;
        delay.Tick += (_, _) => Render();
        filter.TextChanged += (_, _) => { delay.Stop(); delay.Start(); };
        duplicatesOnly.Click += (_, _) => Render();
        order.SelectionChanged += (_, _) => Render();
        if (Environment.GetEnvironmentVariable("DRIVESHELF_BROWSE_FILTER") is { } f) filter.Text = f;
        Load();
    }

    async void Load()
    {
        var drives = model.Drives.ToDictionary(d => d.Id);
        var catalog = model.Catalog;
        entries = await Task.Run(() =>
        {
            var output = new List<Entry>();
            foreach (var (id, root) in catalog.AllFolderTrees())
                if (drives.TryGetValue(id, out var d))
                    foreach (var n in root.ProjectFolders()) output.Add(new Entry(d, n));
            // Same name (ignoring case) on more than one drive = a duplicate.
            foreach (var g in output.GroupBy(e => e.Node.Name, StringComparer.OrdinalIgnoreCase))
            {
                int n = g.Select(e => e.Drive.Id).Distinct().Count();
                if (n < 2) continue;
                var first = g.First().Node;
                bool same = g.All(e => e.Node.Bytes == first.Bytes && e.Node.Files == first.Files);
                foreach (var e in g) { e.Copies = n; e.Identical = same; }
            }
            output.Sort((a, b) =>
            {
                int c = FolderNode.NaturalCompare(a.Node.Name, b.Node.Name);
                return c != 0 ? c : FolderNode.NaturalCompare(a.Drive.Name, b.Drive.Name);
            });
            return output;
        });
        Render();
    }

    List<Entry> Selected() => tree.View.SelectedNodes.Select(n => entryOf.GetValueOrDefault(n)).OfType<Entry>().Distinct().ToList();

    IReadOnlyList<ProjectTarget> Targets() => Selected().Select(e => new ProjectTarget(e.Drive.Id, e.Node.Path, true)).ToList();

    void UpdateSelection()
    {
        var sel = Selected();
        selectionBar.Visibility = sel.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        selectedText.Text = $"{sel.Count} selected · {Fmt.Bytes(sel.Sum(e => e.Node.Bytes))}";
    }

    void Render()
    {
        tree.Clear();
        entryOf.Clear();
        UpdateSelection();
        var q = filter.Text.Trim();
        var visible = entries.Where(e => (duplicatesOnly.IsChecked != true || e.Copies > 1) &&
            (q.Length == 0 || e.Node.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase) || e.Drive.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase))).ToList();
        status.Text = $"{visible.Count:N0} folders";
        bool newest = order.SelectedIndex == 0;
        var years = visible.GroupBy(e => e.Year)
            .OrderBy(g => g.Key == null ? 1 : 0).ThenBy(g => newest ? -(g.Key ?? 0) : g.Key ?? 0);
        foreach (var g in years)
        {
            var list = g.ToList();
            var year = g.Key?.ToString() ?? "No date";
            var summary = $"{list.Count} folders · {Fmt.Bytes(list.Sum(e => e.Node.Bytes))}";
            FrameworkElement Header()
            {
                var h = Ui.Row(Ui.Text(year, 18, bold: true), Ui.Text(summary, 12, secondary: true));
                h.Margin = new Thickness(0, 6, 0, 2);
                return h;
            }
            tree.View.RootNodes.Add(tree.Lazy(Header, n => { foreach (var e in list) n.Children.Add(EntryNode(e)); }, expanded: true));
        }
        if (visible.Count == 0 && entries.Count > 0)
            tree.View.RootNodes.Add(FolderTree.Leaf(() => Ui.Text("No folders match.", 13, secondary: true)));
    }

    TreeViewNode EntryNode(Entry e)
    {
        var n = tree.Folder(e.Drive, e.Node, () => EntryLabel(e));
        entryOf[n] = e;
        return n;
    }

    FrameworkElement EntryLabel(Entry e)
    {
        bool on = model.IsConnected(e.Drive);
        var parent = string.Join('/', e.Node.Path.Split('/').SkipLast(1));
        var extra = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (parent.Length > 0) extra.Children.Add(Ui.Text(parent + "/", 12, secondary: true));
        if (e.Copies > 1)
        {
            var t = Ui.Text(e.Identical ? $"{e.Copies} copies" : $"{e.Copies} copies, differ", 12, secondary: e.Identical);
            if (!e.Identical) t.Foreground = Ui.Orange;
            ToolTipService.SetToolTip(t, e.Identical ? "Same size and file count on every drive" : "Different size or file count: one copy may be incomplete");
            extra.Children.Add(t);
        }
        var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        chipContent.Children.Add(Ui.Dot(on ? Ui.Green : Ui.Gray, 6));
        chipContent.Children.Add(Ui.Text(e.Drive.Name, 12, bold: true));
        var chip = new Border { Child = chipContent, Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(10), Background = Ui.Res("SubtleFillColorSecondaryBrush") };
        var label = FolderTree.Line(Ui.Icon(Ui.FolderGlyph, 14, Ui.Secondary), Ui.Text(e.Node.Name, 13), $"{e.Node.Files:N0} files", Fmt.Bytes(e.Node.Bytes), extra, chip);
        ToolTipService.SetToolTip(label, $"{e.Drive.Name}/{e.Node.Path}");
        label.ContextFlyout = tree.PathMenu(e.Drive, e.Node.Path, true);
        return label;
    }
}
