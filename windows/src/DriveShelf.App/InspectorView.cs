using DriveShelf.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DriveShelf.App;

/// Right-hand panel: folder tree (from the catalog, works offline) and drive details with actions.
static class InspectorView
{
    sealed class FolderItem(FolderNode node)
    {
        public FolderNode Node { get; } = node;
        public override string ToString() => $"{Node.Name}    {Fmt.Bytes(Node.Bytes)}";
    }

    public static UIElement Build(AppModel model, Drive d, Action render)
    {
        if (model.IsCard(d.Id)) return CardPanel(model, d);

        var s = model.Settings;
        var root = new Grid { Padding = new Thickness(14) , RowSpacing = 10 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new SelectorBar();
        var folders = new SelectorBarItem { Text = "Folders" };
        var info = new SelectorBarItem { Text = "Info" };
        bar.Items.Add(folders); bar.Items.Add(info);
        bar.SelectedItem = s.InspectorTab == "info" ? info : folders;
        root.Children.Add(bar);

        var body = new Border();
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        void Show()
        {
            body.Child = bar.SelectedItem == info ? Info(model, d, render) : Folders(model, d);
        }
        bar.SelectionChanged += (_, _) =>
        {
            s.InspectorTab = bar.SelectedItem == info ? "info" : "folders";
            s.Save();
            Show();
        };
        Show();
        return root;
    }

    static UIElement Folders(AppModel model, Drive d)
    {
        if (d.LastIndexed == null)
        {
            var p = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            p.Children.Add(Ui.Icon("", 36, Ui.Secondary));
            p.Children.Add(Ui.Text("Not indexed yet", 16, bold: true));
            p.Children.Add(Ui.Text(Volumes.IsThisComputer(d.Id) ? "Folders you copy to this PC appear here. Only those folders are indexed, not the whole disk." : $"Index {d.Name} once to see its folders, even after you unplug it.", 13, secondary: true, wrap: true));
            var b = Ui.Button("Update Index", () => model.Index(d));
            b.IsEnabled = model.IsConnected(d);
            p.Children.Add(b);
            return p;
        }
        var tree = model.Catalog.FolderTree(d.Id);
        var grid = new Grid { RowSpacing = 6 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(Ui.Row(Ui.Text(d.Name, 15, bold: true), Ui.Text($"{tree.Files:N0} files · {Fmt.Bytes(tree.Bytes)}", 12, secondary: true)));

        var view = new TreeView { SelectionMode = TreeViewSelectionMode.Single };
        TreeViewNode NodeFor(FolderNode f) => new() { Content = new FolderItem(f), HasUnrealizedChildren = f.Children.Count > 0 };
        foreach (var c in tree.Children) view.RootNodes.Add(NodeFor(c));
        view.Expanding += (_, e) =>
        {
            if (!e.Node.HasUnrealizedChildren || e.Node.Content is not FolderItem fi) return;
            foreach (var c in fi.Node.Children) e.Node.Children.Add(NodeFor(c));
            e.Node.HasUnrealizedChildren = false;
        };
        view.DoubleTapped += (_, _) =>
        {
            if (view.SelectedNode?.Content is FolderItem fi && model.IsConnected(d)) model.Reveal(d, fi.Node.Path);
        };
        Grid.SetRow(view, 1);
        grid.Children.Add(view);
        return grid;
    }

    static UIElement Info(AppModel model, Drive d, Action render)
    {
        bool on = model.IsConnected(d);
        var p = new StackPanel { Spacing = 12 };

        var head = new StackPanel { Spacing = 6 };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(Ui.Icon(Ui.DriveGlyph, 20, d.Color == null ? Ui.Secondary : Ui.Label(d.Color)));
        title.Children.Add(Ui.Text(d.Name, 20, bold: true));
        head.Children.Add(title);
        head.Children.Add(Ui.FillBar(d.Fill, 300, 8));
        head.Children.Add(Ui.Text($"{Fmt.Bytes(d.Used)} used · {Fmt.Bytes(d.Free)} free of {Fmt.Bytes(d.Capacity)}", 12, secondary: true));
        head.Children.Add(Ui.Text(ShelfView.StatusText(model, d, false), 12, secondary: true));
        p.Children.Add(head);

        var actions = new StackPanel { Spacing = 8 };
        var copy = Ui.Button("Copy…", () => model.NewCopy(model.Volume(d.Id)), accent: true);
        copy.IsEnabled = on;
        actions.Children.Add(copy);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var index = Ui.Button("Update Index", () => model.Index(d)); index.IsEnabled = on;
        var open = Ui.Button("Open", () => model.Reveal(d)); open.IsEnabled = on;
        var eject = new SplitButton { Content = "Eject", IsEnabled = on };
        var ejectMenu = new MenuFlyout();
        ejectMenu.Items.Add(Ui.Item("Eject Disk", () => model.Eject(d)));
        ejectMenu.Items.Add(Ui.Item("Unmount Volume Only", () => model.Unmount(d)));
        eject.Flyout = ejectMenu;
        eject.Click += (_, _) => model.Eject(d);
        row.Children.Add(index); row.Children.Add(open);
        if (!Volumes.IsThisComputer(d.Id)) row.Children.Add(eject);
        if (model.UnmountedOf(d.Id) != null) row.Children.Add(Ui.Button("Mount", () => model.Mount(d)));
        actions.Children.Add(row);
        p.Children.Add(actions);
        if (Volumes.IsThisComputer(d.Id)) p.Children.Add(ThisComputerFolders(model, d));

        var details = new StackPanel { Spacing = 6 };
        void Add(string k, string? v) { if (!string.IsNullOrEmpty(v)) details.Children.Add(Ui.Pair(k, v)); }
        Add("Files", d.LastIndexed == null ? "not indexed" : d.FileCount.ToString("N0"));
        Add("Indexed", Fmt.Ago(d.LastIndexed));
        Add("Last seen", on ? "connected now" : Fmt.Ago(d.LastSeen));
        Add("Type", d.Medium switch { DriveMedium.Ssd => "SSD", DriveMedium.Hdd => "HDD", _ => null });
        Add("Model", d.Model);
        Add("Serial", d.Serial);
        Add("Connection", d.Bus);
        Add("Enclosure", d.EnclosureName);
        Add("Format", d.Filesystem);
        Add("First seen", d.FirstSeen?.ToLocalTime().ToString("d"));
        p.Children.Add(Ui.Section("Details", details));

        var group = new TextBox { Header = "Group", Text = d.Group ?? "", PlaceholderText = "e.g. Archive, Trips" };
        var notes = new TextBox { Header = "Notes", Text = d.Notes ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var color = new ComboBox { Header = "Label color", HorizontalAlignment = HorizontalAlignment.Stretch };
        color.Items.Add("None");
        foreach (var c in Ui.LabelColors) color.Items.Add(char.ToUpperInvariant(c[0]) + c[1..]);
        color.SelectedIndex = d.Color == null ? 0 : Array.IndexOf(Ui.LabelColors, d.Color) + 1;
        void Save() => model.Update(d, group.Text, color.SelectedIndex <= 0 ? null : Ui.LabelColors[color.SelectedIndex - 1], notes.Text);
        group.LostFocus += (_, _) => { if (group.Text != (d.Group ?? "")) Save(); };
        notes.LostFocus += (_, _) => { if (notes.Text != (d.Notes ?? "")) Save(); };
        color.SelectionChanged += (_, _) => Save();
        p.Children.Add(Ui.Section(null, group, color, notes));

        var forget = Ui.Link("Forget Drive…", () => model.Forget(d));
        forget.IsEnabled = !on;
        p.Children.Add(forget);

        return new ScrollViewer { Content = p };
    }

    static UIElement CardPanel(AppModel model, Drive d)
    {
        var p = new StackPanel { Spacing = 12, Padding = new Thickness(14) };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        title.Children.Add(Ui.Icon(Ui.CardGlyph, 20, Ui.Secondary));
        title.Children.Add(Ui.Text(d.Name, 20, bold: true));
        p.Children.Add(title);
        p.Children.Add(Ui.FillBar(d.Fill, 300, 8));
        p.Children.Add(Ui.Text($"{Fmt.Bytes(d.Used)} on the card", 12, secondary: true));
        var details = new StackPanel { Spacing = 6 };
        if (d.Bus != null) details.Children.Add(Ui.Pair("Reader", d.Bus));
        if (d.Filesystem != null) details.Children.Add(Ui.Pair("Format", d.Filesystem));
        details.Children.Add(Ui.Pair("Capacity", Fmt.Bytes(d.Capacity)));
        p.Children.Add(Ui.Section("Card", details));
        p.Children.Add(Ui.Button("Copy…", () => model.NewCopy(model.Volume(d.Id)), accent: true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(Ui.Button("Open", () => model.Reveal(d)));
        row.Children.Add(Ui.Button("Eject", () => model.Eject(d)));
        row.Children.Add(Ui.Button("Unmount", () => model.Unmount(d)));
        p.Children.Add(row);
        return p;
    }

    /// This PC is not indexed whole: only the folders DriveShelf copied to, plus any added here.
    static UIElement ThisComputerFolders(AppModel model, Drive d)
    {
        var list = new StackPanel { Spacing = 4 };
        var folders = model.Catalog.LocalFolders(d.Id);
        if (folders.Count == 0) list.Children.Add(Ui.Text("None yet. Folders you copy to on this PC appear here.", 12, secondary: true, wrap: true));
        foreach (var f in folders)
            list.Children.Add(Ui.Row(Ui.Text(f, 13), Ui.Link("Remove", () => model.RemoveThisComputerFolder(f))));
        list.Children.Add(Ui.Link("Add Folder…", async () =>
        {
            if (model.PickFolder != null && await model.PickFolder() is { } path) model.AddThisComputerFolder(path);
        }));
        list.Children.Add(Ui.Text("The computer's own disk is not indexed whole, only these folders. Remove stops indexing; nothing is deleted.", 12, secondary: true, wrap: true));
        return Ui.Section("Indexed Folders", list);
    }
}

/// Jobs at the bottom of the window: indexing and copies with progress.
static class JobsView
{
    public static UIElement Build(AppModel model)
    {
        var p = new StackPanel { Spacing = 6, Padding = new Thickness(16, 10, 16, 12) };
        p.Children.Add(Ui.Row(Ui.Text("Jobs", 13, bold: true), Ui.Link("Clear Finished", model.ClearFinished)));
        foreach (var j in model.Jobs.Take(6))
        {
            var title = Ui.Text(j.Title, 13);
            var detail = Ui.Text(j.Detail, 12, secondary: true);
            var bar = new ProgressBar { Maximum = 1, Value = j.Fraction, Visibility = j.State == JobState.Running ? Visibility.Visible : Visibility.Collapsed };
            var status = new Border { Width = 24 };
            void Update()
            {
                detail.Text = j.Detail;
                bar.Value = j.Fraction;
                bar.IsIndeterminate = j.State == JobState.Running && j.Fraction == 0;
                bar.Visibility = j.State == JobState.Running ? Visibility.Visible : Visibility.Collapsed;
                status.Child = j.State switch
                {
                    JobState.Done => Ui.Icon("", 14, Ui.Green),
                    JobState.Failed => Ui.Icon("", 14, Ui.Red),
                    JobState.Cancelled => Ui.Icon("", 14, Ui.Secondary),
                    _ => CancelButton(model, j),
                };
            }
            j.PropertyChanged += (_, _) => Update();
            Update();
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(title); text.Children.Add(detail); text.Children.Add(bar);
            p.Children.Add(Ui.Row(text, status));
        }
        return new Border
        {
            Child = p, BorderThickness = new Thickness(0, 1, 0, 0), BorderBrush = Ui.Stroke,
            Background = Ui.Res("LayerFillColorDefaultBrush"),
        };
    }

    static UIElement CancelButton(AppModel model, Job j)
    {
        var b = new Button { Content = Ui.Icon("", 10), Padding = new Thickness(4), Background = null, BorderThickness = new Thickness(0) };
        ToolTipService.SetToolTip(b, "Cancel");
        b.Click += (_, _) => model.CancelJob(j);
        return b;
    }
}
