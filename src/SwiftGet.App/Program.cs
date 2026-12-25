using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Storage;

namespace SwiftGet.App;

/// <summary>
/// Entry point. SwiftGet.exe has these jobs:
/// <list type="number">
/// <item>Started by a browser: it is the native host for the extension (no window; see <see cref="NativeHost"/>).</item>
/// <item>Started while SwiftGet already runs: it hands its command line (links, IDM-style switches) to the running
/// SwiftGet and exits, so two copies never write the same download list.</item>
/// <item>"--window-test": it opens its own windows with made-up downloads and takes pictures, beside a running SwiftGet.</item>
/// <item>Otherwise: it starts the app.</item>
/// </list>
/// </summary>
public static partial class Program
{
    private const string InstanceKey = "SwiftGet.Main";
    private static Mutex? _running;

    [STAThread]
    private static int Main(string[] args)
    {
        if (Presentation.WindowTestRequest.Parse(args) is { } test)
        {
            Directory.CreateDirectory(test.Folder);
            Presentation.SampleData.Prepare(test.DataDir, test.Dark);
            CrashLog.Folder = test.Folder;
            App.WindowTest = test;
            WinRT.ComWrappersSupport.InitializeComWrappers();
            return StartApp();
        }

        var command = LaunchCommand.Parse(args);
        if (command.HostMode) return RunNativeHost();

        // Already running: pass the command line on. This process was started by the user, so it may let the
        // running SwiftGet come to the front.
        if (AppPipe.Exists())
        {
            NativeHost.AllowForeground(-1);
            var reply = AppPipe.SendAsync(command.ToMessage(), TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            if (AppPipe.IsOk(reply)) return 0;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (RedirectedToRunningInstance()) return 0;
        App.StartupCommand = command;
        // Held while the app runs, so the installer can tell that SwiftGet is open (same name as SwiftGet 2).
        _running = new Mutex(false, "SwiftGetRunning");
        return StartApp();
    }

    private static int StartApp()
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "SwiftGet.pri"))
            && !File.Exists(Path.Combine(AppContext.BaseDirectory, "resources.pri")))
        {
            CrashLog.Fatal(new FileNotFoundException("SwiftGet.pri (the compiled windows) is missing from "
                + AppContext.BaseDirectory + ". This build is incomplete; please build SwiftGet again."), "checking its files");
            return 1;
        }

        try
        {
            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                new App();
            });
        }
        catch (Exception e)
        {
            CrashLog.Fatal(e, "starting the Windows App SDK");
        }
        return 0;
    }

    /// <summary>The browser's native messaging host: reads messages on stdin, answers on stdout, then exits.</summary>
    private static int RunNativeHost()
    {
        try
        {
            var store = new Store(AppPaths.DataDirectory());
            CrashLog.Folder = store.DataDir;
            var host = new NativeHost(
                (message, timeout) => AppPipe.SendAsync(message, timeout),
                () =>
                {
                    var s = store.LoadSettings();
                    return CaptureRules.From(s) with { VideoButton = s.CaptureVideoButton && Core.Engine.VideoTools.Find().Available };
                },
                StartMinimized);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            host.RunAsync(input, output).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            return 1;
        }
    }

    /// <summary>Starts SwiftGet in the notification area. Through the shell, so it does not inherit the browser's pipes.</summary>
    private static bool StartMinimized()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe is null) return false;
            Process.Start(new ProcessStartInfo(exe, "--minimized") { UseShellExecute = true });
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool RedirectedToRunningInstance()
    {
        var mainInstance = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (mainInstance.IsCurrent)
        {
            mainInstance.Activated += (_, _) => App.BringToFront();
            return false;
        }

        var args = AppInstance.GetCurrent().GetActivatedEventArgs();
        // Wait for the redirect without blocking COM calls on this STA thread.
        var done = CreateEvent(IntPtr.Zero, true, false, null);
        Task.Run(() =>
        {
            try { mainInstance.RedirectActivationToAsync(args).AsTask().Wait(); }
            finally { SetEvent(done); }
        });
        _ = CoWaitForMultipleObjects(0, 0xFFFFFFFF, 1, [done], out _);
        try
        {
            var other = Process.GetProcessById((int)mainInstance.ProcessId);
            SetForegroundWindow(other.MainWindowHandle);
        }
        catch (ArgumentException) { }
        return true;
    }

    [LibraryImport("ole32.dll")]
    private static partial uint CoWaitForMultipleObjects(uint dwFlags, uint dwMilliseconds, ulong nHandles, IntPtr[] pHandles, out uint dwIndex);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateEventW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateEvent(IntPtr lpEventAttributes, [MarshalAs(UnmanagedType.Bool)] bool bManualReset,
        [MarshalAs(UnmanagedType.Bool)] bool bInitialState, string? lpName);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetEvent(IntPtr hEvent);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}
