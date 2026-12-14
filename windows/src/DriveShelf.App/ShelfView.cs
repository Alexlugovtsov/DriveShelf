using DriveShelf.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace DriveShelf.App;

/// The drive table: name with status dot, fill, free, capacity, files and optional columns.
static class ShelfView
{
    sealed record Column(string Id, string Title, double Width, DriveSort? Sort, bool Optional);

    static readonly Column[] Columns =
    [
        new("name", "Name", 0, DriveSort.Name, false),
        new("used", "Used", 150, DriveSort.Fill, true),
        new("free", "Free", 95, DriveSort.Free, true),
        new("capacity", "Capacity", 95, DriveSort.Capacity, true),
        new("files", "Files", 80, DriveSort.Files, true),
        new("indexed", "Indexed", 120, DriveSort.Indexed, true),
        new("lastSeen", "Last Seen", 120, DriveSort.LastSeen, true),
        new("connection", "Connection", 190, null, true),
    ];

    public static UIElement Build(AppModel model, Action render, Action renderInspector)
    {
        var s = model.Settings;
        var cols = Columns.Where(c => !s.HiddenColumns.Contains(c.Id)).ToList();
        var drives = model.VisibleDrives();

        Grid Layout(double height)
        {
            var g = new Grid { ColumnSpacing = 10, MinHeight = height, Padding = new Thickness(12, 0, 12, 0) };
            foreach (var c in cols)
                g.ColumnDefinitions.Add(c.Width == 0
                    ? new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 }
                    : new ColumnDefinition { Width = new GridLength(c.Width) });
            return g;
        }
        void Put(Grid g, UIElement e, int col) { Grid.SetColumn((FrameworkElement)e, col); g.Children.Add(e); }

        // Top bar: count and the Columns menu.
        var columnsMenu = new MenuFlyout();
        foreach (var c in Columns.Where(c => c.Optional))
        {
            var t = new ToggleMenuFlyoutItem { Text = c.Title, IsChecked = !s.HiddenColumns.Contains(c.Id) };
            t.Click += (_, _) =>
            {
                if (t.IsChecked) s.HiddenColumns.Remove(c.Id); else s.HiddenColumns.Add(c.Id);
                s.Save();
                render();
            };
            columnsMenu.Items.Add(t);
        }
        var top = Ui.Row(Ui.Text($"{drives.Count} drive{(drives.Count == 1 ? "" : "s")}", 13, secondary: true),
                         new DropDownButton { Content = "Columns", Flyout = columnsMenu });
        top.Padding = new Thickness(16, 10, 16, 6);

        // Header with click-to-sort.
        var header = Layout(32);
        for (int i = 0; i < cols.Count; i++)
        {
            var c = cols[i];
            var label = c.Title + (c.Sort == s.Sort ? (s.SortDescending ? "  ▾" : "  ▴") : "");
            var b = new Button
            {
                Content = Ui.Text(label, 12, secondary: c.Sort != s.Sort, bold: c.Sort == s.Sort),
                Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                IsEnabled = c.Sort != null,
            };
            b.Click += (_, _) =>
            {
                if (s.Sort == c.Sort) s.SortDescending = !s.SortDescending;
                else { s.Sort = c.Sort!.Value; s.SortDescending = c.Sort is DriveSort.Free or DriveSort.Fill or DriveSort.Capacity or DriveSort.Files; }
                s.Save();
                render();
            };
            Put(header, b, i);
        }

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, Padding = new Thickness(4, 0, 4, 8) };
        foreach (var d in drives)
        {
            bool card = model.IsCard(d.Id);
            bool on = model.IsConnected(d);
            var row = Layout(34);
            row.Opacity = on ? 1 : 0.6;
            row.Tag = d.Id;
            for (int i = 0; i < cols.Count; i++)
            {
                UIElement cell = cols[i].Id switch
                {
                    "name" => NameCell(model, d, card),
                    "used" => UsedCell(d),
                    "free" => Ui.Text(Fmt.Bytes(d.Free), 13),
                    "capacity" => Ui.Text(Fmt.Bytes(d.Capacity), 13),
                    "files" => Ui.Text(Ui.FilesText(d, card), 13, secondary: card),
                    "indexed" => Ui.Text(card ? "" : Fmt.Ago(d.LastIndexed), 13, secondary: true),
                    "lastSeen" => Ui.Text(on ? "Connected" : Fmt.Ago(d.LastSeen), 13, secondary: true),
                    _ => Ui.Text(ConnectionText(d), 13, secondary: true),
                };
                Put(row, cell, i);
            }
            var menu = new MenuFlyout();
            menu.Opening += (_, _) => { menu.Items.Clear(); foreach (var it in DriveMenu(model, d, render)) menu.Items.Add(it); };
            row.ContextFlyout = menu;
            row.DoubleTapped += (_, _) =>
            {
                if (card && model.Volume(d.Id) is { } v) model.NewCopy(v);
                else if (on) model.Reveal(d);
            };
            list.Items.Add(row);
            if (d.Id == model.Selection) list.SelectedItem = row;
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is FrameworkElement { Tag: string id } && id != model.Selection)
            {
                model.Selection = id;
                renderInspector();
            }
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        header.Margin = new Thickness(4, 0, 4, 0);
        Grid.SetRow(header, 1); Grid.SetRow(list, 2);
        root.Children.Add(top); root.Children.Add(header); root.Children.Add(list);
        if (drives.Count == 0)
        {
            var empty = Ui.Text("Connect an external drive. DriveShelf remembers it, and you can browse its catalog after you unplug it.", 14, secondary: true, wrap: true);
            empty.Margin = new Thickness(16);
            Grid.SetRow(empty, 2);
            root.Children.Add(empty);
        }
        return root;
    }

    static string ConnectionText(Drive d)
    {
        var parts = new[] { d.Bus, d.EnclosureName ?? d.Model }.Where(x => !string.IsNullOrEmpty(x));
        var s = string.Join(" · ", parts);
        return s.Length == 0 ? "–" : s;
    }

    static UIElement NameCell(AppModel model, Drive d, bool card)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var dot = Ui.Dot(StatusColor(model, d, card));
        ToolTipService.SetToolTip(dot, StatusText(model, d, card));
        p.Children.Add(dot);
        p.Children.Add(Ui.Icon(card ? Ui.CardGlyph : Ui.DriveGlyph, 15, d.Color == null ? Ui.Secondary : Ui.Label(d.Color)));
        p.Children.Add(Ui.Text(d.Name, 14, bold: true));
        return p;
    }

    static UIElement UsedCell(Drive d)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        p.Children.Add(Ui.FillBar(d.Fill, 80));
        p.Children.Add(Ui.Text(d.Fill.ToString("P0"), 12, secondary: true));
        return p;
    }

    public static Microsoft.UI.Xaml.Media.Brush StatusColor(AppModel model, Drive d, bool card)
    {
        if (card) return Ui.Green;
        if (d.Health == DriveHealth.Failing) return Ui.Red;
        if (d.Health == DriveHealth.Warning || model.IsStale(d)) return Ui.Orange;
        return model.IsConnected(d) ? Ui.Green : Ui.Gray;
    }

    public static string StatusText(AppModel model, Drive d, bool card)
    {
        if (card) return "Card inserted · double-click to copy";
        if (d.Health == DriveHealth.Failing) return "I/O errors";
        if (model.IsConnected(d)) return d.LastIndexed == null ? "Connected, not indexed yet" : "Connected";
        if (model.UnmountedOf(d.Id) != null) return "Attached but not mounted";
        return $"Offline, seen {Fmt.Ago(d.LastSeen)}";
    }

    /// The menu for a drive or card: the same actions as the inspector.
    public static IEnumerable<MenuFlyoutItemBase> DriveMenu(AppModel model, Drive d, Action render)
    {
        bool on = model.IsConnected(d);
        var v = model.Volume(d.Id);
        if (model.IsCard(d.Id))
        {
            yield return Ui.Item("Copy…", () => model.NewCopy(v));
            yield return Ui.Item("Show in Explorer", () => model.Reveal(d));
            yield return Ui.Item("Eject", () => model.Eject(d));
            yield return Ui.Item("Unmount", () => model.Unmount(d));
            yield break;
        }
        yield return Ui.Item("Copy…", () => model.NewCopy(v), on);
        yield return Ui.Item("Update Index", () => model.Index(d), on);
        yield return Ui.Item("Show in Explorer", () => model.Reveal(d), on);
        if (!Volumes.IsThisComputer(d.Id))
        {
            yield return Ui.Item("Eject", () => model.Eject(d), on);
            yield return Ui.Item("Unmount", () => model.Unmount(d), on);
        }
        if (model.UnmountedOf(d.Id) != null) yield return Ui.Item("Mount", () => model.Mount(d));
        yield return FolderTree.AddToProjectMenu(model, [new ProjectTarget(d.Id, "", true)]);
        yield return new MenuFlyoutSeparator();
        var colors = new MenuFlyoutSubItem { Text = "Label Color" };
        colors.Items.Add(Ui.Item("None", () => model.Update(d, d.Group, null, d.Notes)));
        foreach (var c in Ui.LabelColors)
            colors.Items.Add(Ui.Item(char.ToUpperInvariant(c[0]) + c[1..], () => model.Update(d, d.Group, c, d.Notes)));
        yield return colors;
        yield return new MenuFlyoutSeparator();
        yield return Ui.Item("Forget Drive", () => model.Forget(d), !on);
    }
}
