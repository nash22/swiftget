using Microsoft.UI.Xaml;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Storage;

namespace SwiftGet.App;

public partial class App : Application
{
    private static MainWindow? _window;

    private readonly Store _store;
    private readonly Core.Models.AppSettings _settings;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) CrashLog.Write(ex); };
        TaskScheduler.UnobservedTaskException += (_, e) => { CrashLog.Write(e.Exception); e.SetObserved(); };
        try
        {
            _store = new Store(WindowTest?.DataDir ?? AppPaths.DataDirectory());
            CrashLog.Folder = WindowTest?.Folder ?? _store.DataDir;
            _settings = _store.LoadSettings();
            InitializeComponent();
        }
        catch (Exception e)
        {
            CrashLog.Fatal(e, "loading the app's resources");
            throw;
        }
        // The theme can only be chosen here, before the first window; "System" is read from Windows once, so
        // everything (XAML and the colours drawn in code) stays in one theme until SwiftGet starts again.
        try
        {
            bool dark = WindowsShell.UseDark(_settings.Theme, () => WindowsShell.AppsUseDarkMode(new WindowsUserRegistry()));
            RequestedTheme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
            Controls.UiBrushes.Dark = dark;
        }
        catch (Exception e)
        {
            // Not fatal: SwiftGet starts in the light theme.
            CrashLog.Write(e);
            Controls.UiBrushes.Dark = false;
        }
        // Closing a dialog while the main window is in the tray must not end SwiftGet.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            if (_window is null)
            {
                // Before the window exists nothing works; say why instead of running on invisibly.
                CrashLog.Fatal(e.Exception, "starting");
                return;
            }
            // Keep running after an error in an event handler; the log has the details.
            e.Handled = true;
        };
    }

    public static DownloadManager Manager { get; private set; } = null!;

    /// <summary>The command line of this launch (set by Program.Main).</summary>
    public static LaunchCommand StartupCommand { get; set; } = LaunchCommand.Parse([]);

    /// <summary>Set when this SwiftGet only tests its windows (see Program.Main).</summary>
    public static Presentation.WindowTestRequest? WindowTest { get; set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Launch();
        }
        catch (Microsoft.UI.Xaml.Markup.XamlParseException e)
        {
            // The troubleshooters ask for a check of the window's parts. It can crash inside WinUI, so the error itself
            // is logged first, and the check logs each part before trying it.
            if (Environment.GetEnvironmentVariable("SWIFTGET_DIAGNOSE") != "1")
            {
                CrashLog.Fatal(e, "opening the main window");
                return;
            }
            CrashLog.Write(e);
            List<string> failed;
            try { failed = XamlDiagnostics.Run(CrashLog.WriteText); }
            catch (Exception d) { failed = ["the check itself failed: " + d.Message]; CrashLog.Write(d); }
            var summary = failed.Count == 0
                ? "Every part checked loads on its own."
                : "These parts fail:\n- " + string.Join("\n- ", failed.Take(6));
            CrashLog.Fatal(e, "opening the main window", summary);
        }
        catch (Exception e)
        {
            CrashLog.Fatal(e, "opening the main window");
        }
    }

    private void Launch()
    {
        if (WindowTest is { } test)
        {
            // Made-up downloads that never run: the manager is not started.
            Manager = new DownloadManager(_store, _settings, new Presentation.SampleSite()) { TorrentEngine = new Presentation.SampleTorrents() };
            Manager.Load();
            Presentation.SampleData.MakeBusy(Manager);
            _window = new MainWindow(Manager, StartupCommand, test: true);
            _window.Activate();
            _ = new Services.WindowTest(_window, Manager, _window.Dialogs, test).RunAsync();
            return;
        }
        var store = _store;
        var settings = _settings;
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

internal static partial class CrashLog
{
    public static string? Folder { get; set; }
    public static event Action<Exception>? Written;

    /// <summary>
    /// SwiftGet cannot start: writes errors.log, tells the user why in a message box, and ends the process, so no
    /// invisible SwiftGet stays behind to swallow the next launches.
    /// </summary>
    public static void Fatal(Exception e, string stage, string? extra = null)
    {
        Write(e);
        if (App.WindowTest is { } test)
        {
            // Nobody is there to close a message box.
            test.Log("FATAL", 0, "while " + stage, "", $"{e.GetType().Name}: {e.Message} {extra}");
            Environment.Exit(1);
        }
        var log = Path.Combine(Folder ?? AppContext.BaseDirectory, "errors.log");
        var inner = e;
        while (inner.InnerException is not null && inner is System.Reflection.TargetInvocationException or TypeInitializationException)
            inner = inner.InnerException;
        try
        {
            _ = MessageBoxW(IntPtr.Zero,
                $"SwiftGet could not start (while {stage}).\n\n{inner.GetType().Name}: {inner.Message}\n\n"
                + (extra is null ? "" : extra + "\n\n") + $"Details are in:\n{log}",
                "SwiftGet", 0x10 /* MB_ICONERROR */);
        }
        catch (Exception) { }
        Environment.Exit(1);
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    public static void WriteText(string text)
    {
        try
        {
            File.AppendAllText(Path.Combine(Folder ?? AppContext.BaseDirectory, "errors.log"), $"[{DateTimeOffset.Now:u}] {text}\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static void Write(Exception e)
    {
        Written?.Invoke(e);
        try
        {
            var dir = Folder ?? AppContext.BaseDirectory;
            File.AppendAllText(Path.Combine(dir, "errors.log"), $"[{DateTimeOffset.Now:u}] {e}\n\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
