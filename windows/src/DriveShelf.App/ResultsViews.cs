using DriveShelf.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DriveShelf.App;

/// Offline search across every drive in the catalog.
static class ResultsViews
{
    public static UIElement Search(AppModel model)
    {
        var results = model.Catalog.Search(model.SearchText, 500);
        var names = model.Drives.ToDictionary(d => d.Id, d => d);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var head = Ui.Text(results.Count == 0 ? "Nothing found." : $"{results.Count}{(results.Count == 500 ? "+" : "")} files", 13, secondary: true);
        head.Margin = new Thickness(16, 10, 16, 6);
        root.Children.Add(head);

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        foreach (var f in results)
        {
            var d = names.GetValueOrDefault(f.DriveId);
            bool on = d != null && model.IsConnected(d);
            var g = new Grid { ColumnSpacing = 12, MinHeight = 44, Opacity = on ? 1 : 0.75 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(Ui.Text(f.Name, 14));
            left.Children.Add(Ui.Text(f.Path, 12, secondary: true));
            var drive = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            drive.Children.Add(Ui.Dot(on ? Ui.Green : Ui.Gray));
            drive.Children.Add(Ui.Text(d?.Name ?? "?", 13));
            var size = Ui.Text(Fmt.Bytes(f.Size), 13, secondary: true);
            Grid.SetColumn(drive, 1); Grid.SetColumn(size, 2);
            g.Children.Add(left); g.Children.Add(drive); g.Children.Add(size);
            ToolTipService.SetToolTip(g, on ? "Double-click to show in Explorer" : $"Connect {d?.Name} to open this file");
            g.DoubleTapped += (_, _) => { if (on && d != null) model.Reveal(d, f.Path); };
            list.Items.Add(g);
        }
        Grid.SetRow(list, 1);
        root.Children.Add(list);
        return root;
    }
}

/// Files that exist on more than one drive, sortable by column; the copies of the selected file below.
sealed class DuplicatesView
{
    public Grid Root { get; } = new();
    readonly AppModel model;
    readonly List<Catalog.DuplicateGroup> groups;
    readonly Border listHost = new();
    readonly Border copiesHost = new();
    static string sortKey = "wasted";
    static bool descending = true;

    public DuplicatesView(AppModel model)
    {
        this.model = model;
        groups = model.Catalog.DuplicateGroups();
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        var head = Ui.Text($"{groups.Count:N0} files on more than one drive · {Fmt.Bytes(model.DuplicateBytes)} of extra space", 13, secondary: true);
        head.Margin = new Thickness(16, 10, 16, 6);
        Root.Children.Add(head);
        Grid.SetRow(listHost, 1);
        Grid.SetRow(copiesHost, 2);
        copiesHost.BorderThickness = new Thickness(0, 1, 0, 0);
        copiesHost.BorderBrush = Ui.Stroke;
        Root.Children.Add(listHost);
        Root.Children.Add(copiesHost);
        RenderList();
    }

    static readonly (string key, string title, double width)[] Cols =
        [("name", "Name", 0), ("size", "Size", 100), ("copies", "Copies", 80), ("drives", "Drives", 80), ("wasted", "Extra space", 120)];

    Grid Layout()
    {
        var g = new Grid { ColumnSpacing = 10, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0) };
        foreach (var c in Cols) g.ColumnDefinitions.Add(new ColumnDefinition { Width = c.width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(c.width) });
        return g;
    }

    void RenderList()
    {
        IEnumerable<Catalog.DuplicateGroup> sorted = sortKey switch
        {
            "name" => groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase),
            "size" => groups.OrderBy(g => g.Size),
            "copies" => groups.OrderBy(g => g.Copies),
            "drives" => groups.OrderBy(g => g.DriveIds.Length),
            _ => groups.OrderBy(g => g.Wasted),
        };
        if (descending) sorted = sorted.Reverse();

        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = Layout();
        header.Margin = new Thickness(4, 0, 4, 0);
        for (int i = 0; i < Cols.Length; i++)
        {
            var c = Cols[i];
            var b = new Button
            {
                Content = Ui.Text(c.title + (c.key == sortKey ? (descending ? "  ▾" : "  ▴") : ""), 12, secondary: c.key != sortKey, bold: c.key == sortKey),
                Background = null, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            b.Click += (_, _) =>
            {
                if (sortKey == c.key) descending = !descending;
                else { sortKey = c.key; descending = c.key != "name"; }
                RenderList();
            };
            Grid.SetColumn(b, i);
            header.Children.Add(b);
        }
        panel.Children.Add(header);

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single };
        var rows = sorted.ToList();
        foreach (var g in rows)
        {
            var r = Layout();
            string[] values = [g.Name, Fmt.Bytes(g.Size), g.Copies.ToString(), g.DriveIds.Length.ToString(), Fmt.Bytes(g.Wasted)];
            for (int i = 0; i < values.Length; i++)
            {
                var t = Ui.Text(values[i], 13, secondary: i > 0 && i < 4);
                Grid.SetColumn(t, i);
                r.Children.Add(t);
            }
            list.Items.Add(r);
        }
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex >= 0) RenderCopies(rows[list.SelectedIndex]);
        };
        Grid.SetRow(list, 1);
        panel.Children.Add(list);
        listHost.Child = panel;
        copiesHost.Child = Ui.Text("Select a file to see where its copies are.", 13, secondary: true);
        ((FrameworkElement)copiesHost.Child).Margin = new Thickness(16);
    }

    void RenderCopies(Catalog.DuplicateGroup g)
    {
        var drives = model.Drives.ToDictionary(d => d.Id);
        var p = new StackPanel { Spacing = 6, Padding = new Thickness(16, 10, 16, 10) };
        p.Children.Add(Ui.Text($"{g.Name} · {Fmt.Bytes(g.Size)}", 14, bold: true));
        foreach (var f in model.Catalog.Files(g.Name, g.Size))
        {
            var d = drives.GetValueOrDefault(f.DriveId);
            bool on = d != null && model.IsConnected(d);
            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            left.Children.Add(Ui.Dot(on ? Ui.Green : Ui.Gray));
            left.Children.Add(Ui.Text(d?.Name ?? "?", 13, bold: true));
            left.Children.Add(Ui.Text(f.Path, 13, secondary: true));
            var row = Ui.Row(left, on && d != null ? Ui.Link("Show", () => model.Reveal(d, f.Path)) : null);
            p.Children.Add(row);
        }
        copiesHost.Child = new ScrollViewer { Content = p };
    }
}
