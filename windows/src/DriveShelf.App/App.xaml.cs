using Microsoft.UI.Xaml;

namespace DriveShelf.App;

public partial class App : Application
{
    MainWindow? window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Crash.Report(e.Exception, window == null ? "launch" : "ui");
            if (window == null) return; // nothing to show it in: let the app close
            e.Handled = true;
            window.ShowError(e.Exception.Message);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            window = new MainWindow();
            window.Activate();
        }
        catch (Exception e)
        {
            Crash.Report(e, "window");
            Exit();
        }
    }
}
