using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwiftGet.Core.Integration;

/// <summary>
/// How other programs talk to the running SwiftGet: the browser's native host, a second launch of
/// SwiftGet.exe with a link on its command line, and later the command-line tool.
/// One JSON object per line in each direction, over a named pipe only the same Windows user can open.
/// <para>Messages (all answers have "ok"):</para>
/// <list type="bullet">
/// <item>{"type":"ping"} → {"ok":true,"running":true,"pid":1234,"version":"3.0.0"}</item>
/// <item>{"type":"rules"} → {"ok":true,"rules":{…}} — what the extension should catch</item>
/// <item>{"type":"download","url":…,"referrer":…,"cookies":…,"filename":…,"fileSize":…,"silent":false} → {"ok":true}</item>
/// <item>{"type":"command", …} — a command line forwarded by a second SwiftGet.exe (see <see cref="LaunchCommand"/>)</item>
/// <item>{"type":"show"} — bring the window to the front</item>
/// </list>
/// </summary>
public static class AppPipe
{
    private const int MaxLine = 4 * 1024 * 1024;

    /// <summary>The pipe of this Windows user's SwiftGet 3.</summary>
    public static string DefaultName
    {
        get
        {
            var user = new string(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
            return "SwiftGet3-" + (user.Length > 0 ? user : "user");
        }
    }

    /// <summary>
    /// Whether the app's pipe exists right now. Checked before connecting, because connecting to a pipe that does
    /// not exist waits for the whole timeout, which would slow down every start of SwiftGet.
    /// </summary>
    public static bool Exists(string? pipeName = null)
    {
        var name = pipeName ?? DefaultName;
        try
        {
            return OperatingSystem.IsWindows()
                ? File.Exists(@"\\.\pipe\" + name)
                : File.Exists(Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>Sends one message to the running app. Null when SwiftGet is not running or did not answer in time.</summary>
    public static async Task<JsonObject?> SendAsync(JsonObject message, TimeSpan timeout, string? pipeName = null, CancellationToken ct = default)
    {
        if (!Exists(pipeName)) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName ?? DefaultName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(cts.Token).ConfigureAwait(false);
            await WriteLineAsync(client, message, cts.Token).ConfigureAwait(false);
            return await ReadLineAsync(client, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task WriteLineAsync(Stream s, JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
        await s.WriteAsync(bytes, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<JsonObject?> ReadLineAsync(Stream s, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[4096];
        while (buffer.Length < MaxLine)
        {
            int n = await s.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) break;
            int nl = Array.IndexOf(one, (byte)'\n', 0, n);
            if (nl >= 0) { buffer.Write(one, 0, nl); break; }
            buffer.Write(one, 0, n);
        }
        if (buffer.Length == 0) return null;
        try { return JsonNode.Parse(buffer.ToArray()) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static bool IsOk(JsonObject? o) => o?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static string? Str(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool Bool(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static long Long(JsonObject? o, string key)
    {
        if (o?[key] is not JsonValue v) return 0;
        // Parsed JSON gives numbers of any type; objects built in code keep the CLR type they were made from.
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d)) return (long)d;
        if (v.TryGetValue<float>(out var f)) return (long)f;
        if (v.TryGetValue<decimal>(out var m)) return (long)m;
        return 0;
    }

    public static JsonObject Error(string text) => new() { ["ok"] = false, ["error"] = text };
}

/// <summary>The app's end of <see cref="AppPipe"/>. Each connection gets one answer from the handler.</summary>
public sealed class AppPipeServer : IAsyncDisposable
{
    private readonly string _name;
    private readonly Func<JsonObject, Task<JsonObject>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    public AppPipeServer(Func<JsonObject, Task<JsonObject>> handler, string? pipeName = null)
    {
        _handler = handler;
        _name = pipeName ?? AppPipe.DefaultName;
    }

    /// <summary>Opens the pipe (it exists when this returns) and starts answering.</summary>
    public void Start()
    {
        NamedPipeServerStream? first = null;
        try { first = Create(); } catch (IOException) { }
        _loop = Task.Run(() => LoopAsync(first));
    }

    private NamedPipeServerStream Create() => new(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task LoopAsync(NamedPipeServerStream? first)
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = first ?? Create();
                first = null;
            }
            catch (IOException)
            {
                // Another program holds the name (an older SwiftGet that is closing); try again shortly.
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                continue;
            }
            _ = Task.Run(() => ServeAsync(server, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        await using (server)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var msg = await AppPipe.ReadLineAsync(server, timeout.Token).ConfigureAwait(false);
                JsonObject answer;
                if (msg is null) answer = AppPipe.Error("bad request");
                else
                {
                    try { answer = await _handler(msg).ConfigureAwait(false); }
                    catch (Exception e) { answer = AppPipe.Error(e.Message); }
                }
                await AppPipe.WriteLineAsync(server, answer, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}
