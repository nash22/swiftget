using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace SwiftGet.Core.Integration;

/// <summary>
/// The bridge the browser extension talks to. The browser starts SwiftGet.exe in this mode for each message
/// (stdin/stdout in <see cref="NativeMessaging"/> format); it passes the message on to the running app over
/// <see cref="AppPipe"/>. When SwiftGet is not running it answers {"ok":false} and the extension lets the
/// browser download the file itself, except for "Download with SwiftGet" clicks, which start SwiftGet first.
/// </summary>
public sealed partial class NativeHost
{
    private readonly Func<JsonObject, TimeSpan, Task<JsonObject?>> _send;
    private readonly Func<CaptureRules> _rulesWhenStopped;
    private readonly Func<bool> _startApp;
    private readonly TimeSpan _startWait;

    /// <param name="send">Sends a message to the running app (null = not running).</param>
    /// <param name="rulesWhenStopped">The capture rules from settings.json, for when the app is not running.</param>
    /// <param name="startApp">Starts SwiftGet minimized; false if it could not be started.</param>
    public NativeHost(Func<JsonObject, TimeSpan, Task<JsonObject?>> send, Func<CaptureRules> rulesWhenStopped,
        Func<bool> startApp, TimeSpan? startWait = null)
    {
        _send = send;
        _rulesWhenStopped = rulesWhenStopped;
        _startApp = startApp;
        _startWait = startWait ?? TimeSpan.FromSeconds(10);
    }

    public async Task RunAsync(Stream input, Stream output, CancellationToken ct = default)
    {
        while (await NativeMessaging.ReadAsync(input, ct).ConfigureAwait(false) is { } msg)
            await NativeMessaging.WriteAsync(output, await HandleAsync(msg).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task<JsonObject> HandleAsync(JsonObject msg)
    {
        var type = AppPipe.Str(msg, "type");
        try
        {
            switch (type)
            {
                case "ping":
                {
                    var r = await _send(new JsonObject { ["type"] = "ping" }, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    return new JsonObject { ["ok"] = true, ["running"] = AppPipe.IsOk(r) };
                }
                case "rules":
                {
                    var r = await _send(new JsonObject { ["type"] = "rules" }, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (AppPipe.IsOk(r) && r!["rules"] is JsonObject rules)
                        return new JsonObject { ["ok"] = true, ["rules"] = rules.DeepClone() };
                    return new JsonObject { ["ok"] = true, ["rules"] = _rulesWhenStopped().ToJson(), ["running"] = false };
                }
                case "download":
                case "video":
                case "links":
                {
                    var ping = await _send(new JsonObject { ["type"] = "ping" }, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (!AppPipe.IsOk(ping))
                    {
                        // Caught browser downloads stay in the browser; an explicit click may start SwiftGet.
                        if (!AppPipe.Bool(msg, "launch") || !_startApp()) return AppPipe.Error("SwiftGet is not running");
                        ping = await WaitForAppAsync().ConfigureAwait(false);
                        if (ping is null) return AppPipe.Error("SwiftGet did not start");
                    }
                    // The browser is in front; let SwiftGet bring its dialog in front of it.
                    AllowForeground((int)AppPipe.Long(ping, "pid"));
                    var answer = await _send((JsonObject)msg.DeepClone(), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    return answer ?? AppPipe.Error("SwiftGet did not answer");
                }
                default:
                    return AppPipe.Error($"unknown message type '{type}'");
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return AppPipe.Error(e.Message);
        }
    }

    private async Task<JsonObject?> WaitForAppAsync()
    {
        var until = DateTime.UtcNow + _startWait;
        while (DateTime.UtcNow < until)
        {
            var r = await _send(new JsonObject { ["type"] = "ping" }, TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            if (AppPipe.IsOk(r)) return r;
            await Task.Delay(250).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>Lets process <paramref name="pid"/> bring a window to the front (Windows only; no-op elsewhere).</summary>
    public static void AllowForeground(int pid)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { AllowSetForegroundWindow(pid > 0 ? pid : -1); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int dwProcessId);
}
