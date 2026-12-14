using DriveShelf.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace DriveShelf.App;

public sealed partial class MainWindow : Window
{
    readonly AppModel model;
    readonly DispatcherQueueTimer poll;
    readonly DispatcherQueueTimer searchDelay;
    string driveSignature = "";
    bool building;

    public MainWindow()
    {
        InitializeComponent();
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        TitleIcon.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon-256.png")));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarArea);
        SystemBackdrop = new MicaBackdrop();
        // 1320×840, but never larger than the screen's work area.
        var work = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(Math.Min(1320, work.Width), Math.Min(840, work.Height)));
        if (work.Width <= 1320 || work.Height <= 840) AppWindow.Move(new Windows.Graphics.PointInt32(work.X, work.Y));

        model = new AppModel(DispatcherQueue);
        model.Changed += Render;
        model.JobsChanged += RenderJobs;
        model.Error += ShowError;
        model.Confirm = async (title, text, action) =>
        {
            var dialog = new ContentDialog
            {
                Title = title, Content = text, PrimaryButtonText = action, CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        };
        model.PickFile = async () =>
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        };
        model.PickFolder = async () =>
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.VideosLibrary;
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        };
        model.Prompt = async (title, initial, action) =>
        {
            var box = new TextBox { Text = initial, PlaceholderText = "Name" };
            box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
            var content = new StackPanel { Spacing = 8 };
            content.Children.Add(Ui.Text("A project groups folders and files, even when they are on different drives.", 13, secondary: true, wrap: true));
            content.Children.Add(box);
            var dialog = new ContentDialog
            {
                Title = title, Content = content, PrimaryButtonText = action, CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text.Trim() : null;
        };

        poll = DispatcherQueue.CreateTimer();
        poll.Interval = TimeSpan.FromSeconds(2);
        poll.Tick += async (_, _) =>
        {
            var sig = DriveSignature();
            if (sig == driveSignature) return;
            driveSignature = sig;
            await model.RefreshAsync();
        };
        poll.Start();

        searchDelay = DispatcherQueue.CreateTimer();
        searchDelay.Interval = TimeSpan.FromMilliseconds(250);
        searchDelay.IsRepeating = false;
        searchDelay.Tick += (_, _) => { model.SearchText = SearchBox.Text; Render(); };

        Render();
        RenderJobs();
        driveSignature = DriveSignature();
        _ = model.RefreshAsync();
    }

    /// Cheap check for plugged and unplugged drives: letters, readiness and labels.
    static string DriveSignature()
    {
        try
        {
            return string.Join("|", DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Removable or DriveType.Fixed)
                .Select(d => { try { return d.Name + (d.IsReady ? d.VolumeLabel : "-"); } catch { return d.Name; } }));
        }
        catch { return ""; }
    }

    public void ShowError(string message)
    {
        Alert.Message = message;
        Alert.IsOpen = true;
    }

    // MARK: sidebar

    void RenderSidebar()
    {
        building = true;
        Nav.MenuItems.Clear();
        NavigationViewItem? selected = null;
        NavigationViewItem Item(string text, string glyph, string? trailing, object tag)
        {
            var g = Ui.Row(Ui.Text(text), trailing == null ? null : Ui.Text(trailing, 12, secondary: true));
            var i = new NavigationViewItem { Content = g, Icon = new FontIcon { Glyph = glyph }, Tag = tag };
            Nav.MenuItems.Add(i);
            return i;
        }
        void Header(string text) => Nav.MenuItems.Add(new NavigationViewItemHeader { Content = text });

        Header("Library");
        var all = Item("All Drives", "", (model.Drives.Count + model.Cards.Count).ToString(), SidebarItem.All);
        var conn = Item("Connected", "", (model.Drives.Count(model.IsConnected) + model.Cards.Count).ToString(), SidebarItem.Connected);
        var off = Item("Offline", "", model.Drives.Count(d => !model.IsConnected(d)).ToString(), SidebarItem.Offline);
        var att = Item("Needs Attention", "", model.Drives.Count(model.NeedsAttention).ToString(), SidebarItem.Attention);

        Header("Cards");
        foreach (var c in model.Cards)
        {
            var ci = Item(c.Name, Ui.CardGlyph, Fmt.Bytes(c.Capacity - c.Free), "card:" + c.Id);
            ToolTipService.SetToolTip(ci, $"Copy {c.Name} ({Fmt.Bytes(c.Capacity - c.Free)}) to your drives");
            var menu = new MenuFlyout();
            menu.Items.Add(Ui.Item("Copy…", () => model.NewCopy(c)));
            menu.Items.Add(Ui.Item("Eject", () => _ = model.Eject(c)));
            ci.ContextFlyout = menu;
            if (model.Sidebar == SidebarItem.Card && model.SidebarCard == c.Id) selected = ci;
        }
        var copyFolder = Item(model.Cards.Count == 0 ? "Copy a Card or Folder…" : "Copy a Folder…", "", null, SidebarItem.CopyFolder);

        Header("Projects");
        foreach (var p in model.Projects)
        {
            var pi = Item(p.Name, "\uE7B8", p.ItemCount.ToString(), "project:" + p.Id);
            var menu = new MenuFlyout();
            menu.Items.Add(Ui.Item("Rename…", () => model.RenameProject(p)));
            menu.Items.Add(Ui.Item("Delete Project…", () => model.DeleteProject(p)));
            pi.ContextFlyout = menu;
            if (model.Sidebar == SidebarItem.Project && model.SidebarProject == p.Id) selected = pi;
        }
        var newProject = Item("New Project…", "\uE710", null, "newproject");
        ToolTipService.SetToolTip(newProject, "Group folders and files from any drives into a project");

        Header("Catalog");
        var allFolders = Item("All Folders", "\uE8B7", null, SidebarItem.AllFolders);
        ToolTipService.SetToolTip(allFolders, "Every drive's folders in one list by year, as if they were on one drive");
        var browse = Item("Browse by Drive", Ui.FolderGlyph, null, SidebarItem.Browse);
        ToolTipService.SetToolTip(browse, "Folders and files of every drive in one tree, including drives that are not connected");
        NavigationViewItem? dup = null;
        if (model.DuplicateBytes > 0) dup = Item("Duplicates", "", Fmt.Bytes(model.DuplicateBytes), SidebarItem.Duplicates);

        selected ??= model.Sidebar switch
        {
            SidebarItem.All => all, SidebarItem.Connected => conn, SidebarItem.Offline => off, SidebarItem.Attention => att,
            SidebarItem.Duplicates => dup, SidebarItem.Browse => browse, SidebarItem.AllFolders => allFolders,
            SidebarItem.CopyFolder => copyFolder, _ => null,
        };
        Nav.SelectedItem = selected;
        building = false;
    }

    void Nav_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (building || args.InvokedItemContainer?.Tag is not { } tag) return;
        if (tag is "newproject") { model.NewProject(); RenderSidebar(); return; }
        if (tag is string s && s.StartsWith("card:")) model.Select(SidebarItem.Card, s[5..]);
        else if (tag is string ps && ps.StartsWith("project:")) model.Select(SidebarItem.Project, ps[8..]);
        else if (tag is SidebarItem item) model.Select(item);
        if (SearchBox.Text.Length > 0) { SearchBox.Text = ""; model.SearchText = ""; Render(); }
    }

    void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        searchDelay.Stop();
        searchDelay.Start();
    }

    // MARK: content

    CopyView? copyView;
    UIElement? folderView;
    SidebarItem folderViewKind;
    string? projectViewKey;
    string? copyViewKey;

    void Render()
    {
        RenderSidebar();
        if (model.Copying)
        {
            projectViewKey = null;
            var key = model.CopySource?.Id ?? "folder";
            if (copyView == null || copyViewKey != key)
            {
                copyView = new CopyView(model, this);
                copyViewKey = key;
            }
            else copyView.DrivesChanged();
            Host.Child = copyView.Root;
        }
        else
        {
            copyView = null; copyViewKey = null;
            if (model.CurrentProject == null || model.SearchText.Trim().Length > 0) projectViewKey = null;
            // Folder views keep their state (open folders, filter) while drives come and go.
            if (model.SearchText.Trim().Length == 0 && model.Sidebar is SidebarItem.Browse or SidebarItem.AllFolders)
            {
                if (folderView == null || folderViewKind != model.Sidebar)
                {
                    folderView = model.Sidebar == SidebarItem.Browse ? new BrowseView(model).Root : new AllFoldersView(model).Root;
                    folderViewKind = model.Sidebar;
                }
                if (Host.Child != folderView) Host.Child = folderView;
            }
            else if (model.SearchText.Trim().Length == 0 && model.CurrentProject is { } project)
            {
                folderView = null;
                // Rebuilt only when the project, its items or the drives change, so open folders stay open.
                var key = $"{project.Id}|{project.Name}|{project.FinalPath}|{model.ProjectsChanged}|" + string.Join(",", model.Drives.Select(d => $"{d.Id}{d.LastIndexed}{model.IsConnected(d)}"));
                if (projectViewKey != key || Host.Child == null) { Host.Child = new ProjectView(model, project).Root; projectViewKey = key; }
            }
            else
            {
                folderView = null;
                projectViewKey = null;
                if (model.SearchText.Trim().Length > 0) Host.Child = ResultsViews.Search(model);
                else if (model.Sidebar == SidebarItem.Duplicates) Host.Child = new DuplicatesView(model).Root;
                else Host.Child = ShelfView.Build(model, Render, RenderInspector);
            }
        }
        RenderInspector();
    }

    void RenderInspector()
    {
        var d = model.SelectedDrive;
        InspectorHost.Child = d == null ? null : InspectorView.Build(model, d, Render);
    }

    void RenderJobs()
    {
        if (model.Jobs.Count == 0) { JobsHost.Child = null; return; }
        JobsHost.Child = JobsView.Build(model);
    }

    public nint Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);
}
