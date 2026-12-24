using System.Diagnostics;
using System.Text;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Storage;

// swiftget-cli: control SwiftGet from a console, a script, or an AI assistant (swiftget-cli mcp).
Console.OutputEncoding = new UTF8Encoding(false);
var dataDir = AppPaths.DataDirectory();
var api = new ApiClient(dataDir);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // let "get" stop cleanly and keep its partial file for next time
    cts.Cancel();
};

if (args.Length > 0 && args[0] == "mcp")
{
    // stdout carries only protocol messages; anything else goes to stderr.
    var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
    var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
    await new McpServer(api, StartAppAsync).RunAsync(stdin, stdout, cts.Token);
    return 0;
}

return await ConsoleTool.RunAsync(args, Console.Out, Console.Error, api, StartAppAsync, cts.Token);

// Starts SwiftGet in the tray and waits until its API answers (up to 20 seconds).
async Task<bool> StartAppAsync()
{
    var exe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "SwiftGet.exe" : "SwiftGet");
    if (!File.Exists(exe)) return false;
    try { Process.Start(new ProcessStartInfo(exe, "--minimized") { UseShellExecute = false }); }
    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    for (int i = 0; i < 80; i++)
    {
        await Task.Delay(250);
        if (await api.IsRunningAsync()) return true;
    }
    return false;
}
