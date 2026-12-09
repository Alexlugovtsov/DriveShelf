using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace DriveShelf.App;

/// Own entry point (DISABLE_XAML_GENERATED_MAIN) so that a failure while starting XAML,
/// before any window exists, is written to crash.log and shown instead of vanishing.
public static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash.Report(e.ExceptionObject as Exception, "unhandled");
        try
        {
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Microsoft.UI.Xaml.Application.Start(p =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new App();
            });
            return 0;
        }
        catch (Exception e)
        {
            Crash.Report(e, "startup");
            return 1;
        }
    }
}

public static class Crash
{
    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DriveShelf", "crash.log");

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static void Report(Exception? e, string stage)
    {
        var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {stage}: {e}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, text + Environment.NewLine + Environment.NewLine);
        }
        catch { }
        if (Environment.GetEnvironmentVariable("DRIVESHELF_NO_DIALOG") == "1") return;
        try
        {
            MessageBoxW(IntPtr.Zero,
                $"DriveShelf could not start.\n\n{e?.GetType().Name}: {e?.Message}\n\nDetails: {LogPath}",
                "DriveShelf", 0x10);
        }
        catch { }
    }
}
