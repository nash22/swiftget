using Microsoft.UI.Xaml;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Storage;

namespace SwiftGet.App;

public partial class App : Application
{
    private static MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            // Keep running after an error in an event handler; the log has the details.
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) CrashLog.Write(ex); };
        TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog.Write(e.Exception); e.SetObserved(); };
    }

    public static DownloadManager Manager { get; private set; } = null!;

    /// <summary>The command line of this launch (set by Program.Main).</summary>
    public static LaunchCommand StartupCommand { get; set; } = LaunchCommand.Parse([]);

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var store = new Store(AppPaths.DataDirectory());
        CrashLog.Folder = store.DataDir;
        var settings = store.LoadSettings();
        Manager = new DownloadManager(store, settings);
        try
        {
            Manager.TorrentEngine = new Torrents.MonoTorrentEngine(store.DataDir, settings.GlobalLimitBytes,
                Math.Max(0, settings.TorrentUploadLimitKBps) * 1024);
        }
        catch (Exception e)
        {
            // Without torrents the rest of SwiftGet still works; the Torrent button stays off.
            CrashLog.Write(e);
        }
        Manager.Load();
        Manager.Start();

        _window = new MainWindow(Manager, StartupCommand);
        // "--minimized" (started by the browser extension, or at sign-in): only the tray icon.
        if (!StartupCommand.Minimized) _window.Activate();
    }

    /// <summary>A second launch of SwiftGet asked this one to show itself.</summary>
    public static void BringToFront()
    {
        var w = _window;
        w?.DispatcherQueue.TryEnqueue(() => w.ShowAndActivate());
    }
}

internal static class CrashLog
{
    public static string? Folder { get; set; }

    public static void Write(Exception e)
    {
        try
        {
            var dir = Folder ?? AppContext.BaseDirectory;
            File.AppendAllText(Path.Combine(dir, "errors.log"), $"[{DateTimeOffset.Now:u}] {e}\n\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
