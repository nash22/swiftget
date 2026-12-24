using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Core.Util;

namespace SwiftGet.Core.Integration;

/// <summary>
/// The console tool, <c>swiftget-cli</c> (swiftget-cli.exe next to SwiftGet.exe). Same commands as SwiftGet 2's CLI.
/// Exit codes: 0 done, 1 failed, 2 wrong usage, 3 SwiftGet is not running.
/// </summary>
public static class ConsoleTool
{
    public const string Usage = """
        swiftget-cli — control the SwiftGet download manager from the command line

          add URL... [--queue NAME] [--paused] [-o FOLDER] [-f NAME]
              [--kind file|video|torrent] [--quality best|1080|720|480|audio] [--checksum sha256:HEX]
                                       add downloads (starts SwiftGet if it is not running)
          list [--status STATUS] [--json]
          status [--json]              counts and total speed
          pause ID|all                 resume ID|all                redownload ID
          remove ID [--delete-file]
          wait ID [--timeout SECONDS]  until it is finished (exit 0) or failed (exit 1)
          queues                       start-queue NAME             stop-queue NAME
          limit off|on|SPEED           total speed limit: 500 (KB/s), 500K, 2M
          quit                         close SwiftGet
          get URL... [-o FOLDER] [-f NAME] [-c CONNECTIONS] [--limit SPEED] [--checksum ...] [-q]
                                       download here and now, without the app
          mcp                          MCP server for AI assistants (stdio)

        ID is the download's id, its first 4+ characters, or its exact file name.
        Example: swiftget-cli add https://example.com/file.zip --queue "Night queue"
        """;

    /// <param name="startApp">Starts SwiftGet when it is not running (for add); null = never.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter o, TextWriter e, IApiBackend api,
        Func<Task<bool>>? startApp = null, CancellationToken ct = default)
    {
        if (args.Count == 0 || args[0] is "help" or "-h" or "--help" or "/?")
        {
            await o.WriteLineAsync(Usage).ConfigureAwait(false);
            return args.Count == 0 ? 2 : 0;
        }
        if (args[0] is "--version" or "version")
        {
            await o.WriteLineAsync("swiftget-cli " + ApiService.Version).ConfigureAwait(false);
            return 0;
        }
        var cmd = args[0].ToLowerInvariant();
        Options opt;
        try { opt = Options.Parse(args.Skip(1).ToList()); }
        catch (ArgumentException ex)
        {
            await e.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 2;
        }

        if (cmd == "get") return await GetAsync(opt, o, e, ct).ConfigureAwait(false);

        try
        {
            try
            {
                return await RunApiCommandAsync(cmd, opt, o, e, api, ct).ConfigureAwait(false);
            }
            catch (ApiError ex) when (ex.Code == 503 && cmd == "add" && startApp is not null)
            {
                if (!await startApp().ConfigureAwait(false)) throw;
                return await RunApiCommandAsync(cmd, opt, o, e, api, ct).ConfigureAwait(false);
            }
        }
        catch (ApiError ex)
        {
            await e.WriteLineAsync(ex.Code == 503 ? "SwiftGet is not running." : ex.Message).ConfigureAwait(false);
            return ex.Code == 503 ? 3 : 1;
        }
        catch (ArgumentException ex)
        {
            await e.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return 2;
        }
    }

    private static async Task<int> RunApiCommandAsync(string cmd, Options opt, TextWriter o, TextWriter e, IApiBackend api, CancellationToken ct)
    {
        string Need(int i, string what) => opt.Positional.Count > i ? opt.Positional[i] : throw new ArgumentException($"{cmd} needs {what}");
        string Esc(string s) => Uri.EscapeDataString(s);
        var pretty = new JsonSerializerOptions { WriteIndented = true };

        switch (cmd)
        {
            case "add":
            {
                if (opt.Positional.Count == 0) throw new ArgumentException("add needs at least one URL");
                int failed = 0;
                foreach (var url in opt.Positional)
                {
                    var body = new JsonObject { ["url"] = url, ["start"] = !opt.Has("--paused") };
                    if (opt.Get("--queue") is { } q) body["queue"] = q;
                    if (opt.Get("-o", "--output") is { } f) body["folder"] = Path.GetFullPath(f);
                    if (opt.Get("-f", "--filename") is { } n) body["filename"] = n;
                    if (opt.Get("--kind") is { } k) body["kind"] = k;
                    if (opt.Get("--quality") is { } ql) body["quality"] = ql;
                    if (opt.Get("--checksum") is { } c) body["checksum"] = c;
                    try
                    {
                        var d = await api.CallAsync("POST", "/v1/downloads", body, ct).ConfigureAwait(false) as JsonObject;
                        await o.WriteLineAsync($"Added {Short(d)}  {Name(d)}").ConfigureAwait(false);
                    }
                    catch (ApiError ex) when (ex.Code != 503)
                    {
                        failed++;
                        await e.WriteLineAsync($"{url}: {ex.Message}").ConfigureAwait(false);
                    }
                }
                return failed == 0 ? 0 : 1;
            }
            case "list":
            {
                var list = (JsonArray)await api.CallAsync("GET", "/v1/downloads", null, ct).ConfigureAwait(false);
                var rows = list.OfType<JsonObject>().Where(d => opt.Get("--status") is not { } s || AppPipe.Str(d, "status") == s).ToList();
                if (opt.Has("--json"))
                {
                    await o.WriteLineAsync(new JsonArray(rows.Select(r => (JsonNode)r.DeepClone()).ToArray()).ToJsonString(pretty)).ConfigureAwait(false);
                    return 0;
                }
                if (rows.Count == 0) { await o.WriteLineAsync("No downloads.").ConfigureAwait(false); return 0; }
                await o.WriteLineAsync($"{"ID",-8}  {"STATUS",-11}  {"DONE",7}  {"SIZE",10}  {"SPEED",13}  NAME").ConfigureAwait(false);
                foreach (var d in rows)
                {
                    var size = AppPipe.Long(d, "size");
                    var speed = AppPipe.Long(d, "speed");
                    var progress = d["progress"] is JsonValue pv && pv.TryGetValue<double>(out var p) ? p : 0;
                    await o.WriteLineAsync($"{Short(d),-8}  {AppPipe.Str(d, "status"),-11}  {progress.ToString("0.0", CultureInfo.InvariantCulture) + "%",7}  "
                        + $"{(size > 0 ? Format.Size(size) : ""),10}  {(speed > 0 ? Format.Rate(speed) : ""),13}  {Name(d)}").ConfigureAwait(false);
                }
                return 0;
            }
            case "status":
            {
                var s = (JsonObject)await api.CallAsync("GET", "/v1/status", null, ct).ConfigureAwait(false);
                if (opt.Has("--json")) { await o.WriteLineAsync(s.ToJsonString(pretty)).ConfigureAwait(false); return 0; }
                var counts = s["counts"] as JsonObject ?? new JsonObject();
                var parts = counts.Select(kv => $"{kv.Value} {kv.Key}").ToList();
                var speed = AppPipe.Long(s, "speed");
                await o.WriteLineAsync($"SwiftGet {AppPipe.Str(s, "version")}: {(parts.Count > 0 ? string.Join(", ", parts) : "no downloads")}"
                    + (speed > 0 ? $", {Format.Rate(speed)}" : "")).ConfigureAwait(false);
                return 0;
            }
            case "pause":
            case "resume":
            {
                var id = Need(0, "an ID or 'all'");
                if (id == "all") await api.CallAsync("POST", $"/v1/all/{cmd}", null, ct).ConfigureAwait(false);
                else
                {
                    var d = await api.CallAsync("POST", $"/v1/downloads/{Esc(id)}/{cmd}", null, ct).ConfigureAwait(false) as JsonObject;
                    await o.WriteLineAsync($"{(cmd == "pause" ? "Paused" : "Resumed")} {Short(d)}  {Name(d)}").ConfigureAwait(false);
                }
                return 0;
            }
            case "redownload":
            {
                var d = await api.CallAsync("POST", $"/v1/downloads/{Esc(Need(0, "an ID"))}/redownload", null, ct).ConfigureAwait(false) as JsonObject;
                await o.WriteLineAsync($"Downloading again: {Name(d)}").ConfigureAwait(false);
                return 0;
            }
            case "remove":
            {
                var id = Need(0, "an ID");
                await api.CallAsync("DELETE", $"/v1/downloads/{Esc(id)}" + (opt.Has("--delete-file") ? "?delete_file=1" : ""), null, ct).ConfigureAwait(false);
                await o.WriteLineAsync("Removed.").ConfigureAwait(false);
                return 0;
            }
            case "wait":
            {
                var id = Esc(Need(0, "an ID"));
                double timeout = double.TryParse(opt.Get("--timeout"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : double.PositiveInfinity;
                var until = DateTime.UtcNow + (double.IsInfinity(timeout) ? TimeSpan.FromDays(365) : TimeSpan.FromSeconds(timeout));
                while (true)
                {
                    var d = (JsonObject)await api.CallAsync("GET", "/v1/downloads/" + id, null, ct).ConfigureAwait(false);
                    var st = AppPipe.Str(d, "status");
                    if (st is "completed" or "seeding") { await o.WriteLineAsync($"Finished: {AppPipe.Str(d, "path")}").ConfigureAwait(false); return 0; }
                    if (st == "error") { await e.WriteLineAsync($"Failed: {AppPipe.Str(d, "error")}").ConfigureAwait(false); return 1; }
                    if (DateTime.UtcNow > until) { await e.WriteLineAsync("Still not finished.").ConfigureAwait(false); return 1; }
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
            case "queues":
            {
                var qs = (JsonArray)await api.CallAsync("GET", "/v1/queues", null, ct).ConfigureAwait(false);
                foreach (var q in qs.OfType<JsonObject>())
                {
                    var sch = q["schedule"] as JsonObject;
                    var when = AppPipe.Bool(sch, "enabled") ? $"  starts {AppPipe.Str(sch, "start")}" + (AppPipe.Str(sch, "stop") is { } stop ? $", stops {stop}" : "") : "";
                    await o.WriteLineAsync($"{AppPipe.Str(q, "name"),-24} {(AppPipe.Bool(q, "running") ? "running" : "stopped"),-8} "
                        + $"{AppPipe.Long(q, "waiting")} waiting{when}").ConfigureAwait(false);
                }
                return 0;
            }
            case "start-queue":
            case "stop-queue":
            {
                var name = Need(0, "a queue name");
                await api.CallAsync("POST", $"/v1/queues/{Esc(name)}/{(cmd == "start-queue" ? "start" : "stop")}", null, ct).ConfigureAwait(false);
                await o.WriteLineAsync($"{(cmd == "start-queue" ? "Started" : "Stopped")} {name}.").ConfigureAwait(false);
                return 0;
            }
            case "limit":
            {
                var v = Need(0, "off, on or a speed in KB/s");
                var body = v == "off" ? new JsonObject { ["enabled"] = false }
                         : v == "on" ? new JsonObject { ["enabled"] = true }
                         : ParseSpeed(v) is > 0 and var bps ? new JsonObject { ["enabled"] = true, ["kbps"] = Math.Max(1, bps / 1024) }
                         : throw new ArgumentException("limit needs off, on or a speed such as 500 (KB/s), 500K or 2M");
                var r = (JsonObject)await api.CallAsync("PUT", "/v1/speed-limit", body, ct).ConfigureAwait(false);
                await o.WriteLineAsync(AppPipe.Bool(r, "enabled") ? $"Speed limit: {AppPipe.Long(r, "kbps")} KB/s" : "Speed limit: off").ConfigureAwait(false);
                return 0;
            }
            case "quit":
                await api.CallAsync("POST", "/v1/app/quit", null, ct).ConfigureAwait(false);
                await o.WriteLineAsync("SwiftGet is closing.").ConfigureAwait(false);
                return 0;
            default:
                await e.WriteLineAsync($"Unknown command \"{cmd}\". Try: swiftget-cli help").ConfigureAwait(false);
                return 2;
        }
    }

    /// <summary>"500" (KB/s), "500K", "2M", "1.5MB" → bytes per second.</summary>
    public static long ParseSpeed(string s)
    {
        var t = s.Trim().ToUpperInvariant().Replace("/S", "").Replace("B", "");
        double mult = 1024;
        if (t.EndsWith('K')) { t = t[..^1]; }
        else if (t.EndsWith('M')) { t = t[..^1]; mult = 1024 * 1024; }
        else if (t.EndsWith('G')) { t = t[..^1]; mult = 1024d * 1024 * 1024; }
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? (long)(v * mult) : 0;
    }

    private static string Short(JsonObject? d) => (AppPipe.Str(d, "id") ?? "")[..Math.Min(8, (AppPipe.Str(d, "id") ?? "").Length)];
    private static string Name(JsonObject? d) => AppPipe.Str(d, "filename") is { Length: > 0 } n ? n : AppPipe.Str(d, "url") ?? "";

    // ---------------------------------------------------------------- get (no app)

    /// <summary>Downloads into a folder with the engine in this process, printing progress; for scripts and servers.</summary>
    private static async Task<int> GetAsync(Options opt, TextWriter o, TextWriter e, CancellationToken ct)
    {
        if (opt.Positional.Count == 0) { await e.WriteLineAsync("get needs at least one URL").ConfigureAwait(false); return 2; }
        var folder = Path.GetFullPath(opt.Get("-o", "--output") ?? Directory.GetCurrentDirectory());
        int connections = int.TryParse(opt.Get("-c", "--connections"), out var c) ? Math.Clamp(c, 1, 32) : 8;
        long limit = opt.Get("--limit") is { } l ? ParseSpeed(l) : 0;
        bool quiet = opt.Has("-q", "--quiet");

        var temp = Directory.CreateTempSubdirectory("swiftget-get-");
        try
        {
            var settings = new AppSettings
            {
                DownloadRoot = folder,
                ConnectionsPerDownload = connections,
                MaxConcurrentDownloads = 3,
                SpeedLimiterEnabled = limit > 0,
                SpeedLimitKBps = Math.Max(1, limit / 1024),
            };
            await using var mgr = new DownloadManager(new Store(temp.FullName), settings);
            mgr.Load();
            mgr.Start();
            var items = new List<DownloadItem>();
            foreach (var url in opt.Positional)
            {
                try
                {
                    var kind = opt.Get("--kind") switch { "video" => DownloadKind.Video, _ => DownloadKind.File };
                    items.Add(mgr.Add(new AddRequest
                    {
                        Url = url,
                        Directory = folder,
                        FileName = opt.Positional.Count == 1 ? opt.Get("-f", "--filename") : null,
                        Checksum = opt.Get("--checksum"),
                        Kind = kind,
                        VideoFormat = kind == DownloadKind.Video ? VideoProbe.SelectorFor(opt.Get("--quality"), mgr.VideoTools.Ffmpeg is not null) : null,
                    }));
                }
                catch (ArgumentException ex)
                {
                    await e.WriteLineAsync($"{url}: {ex.Message}").ConfigureAwait(false);
                }
            }
            var reported = new HashSet<string>();
            while (items.Any(i => !i.IsFinished && i.Status != DownloadStatus.Error))
            {
                try { await Task.Delay(1000, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { await e.WriteLineAsync("Stopped. Run the same command again to continue.").ConfigureAwait(false); return 130; }
                if (!quiet)
                    foreach (var i in items.Where(i => i.IsActive))
                        await o.WriteLineAsync($"{(i.FileName.Length > 0 ? i.FileName : i.Url)}  "
                            + $"{(i.TotalBytes > 0 ? Format.Percent(i.Progress) : Format.Size(i.DownloadedBytes))}  {Format.Rate(i.Speed)}").ConfigureAwait(false);
                foreach (var i in items.Where(i => i.Status == DownloadStatus.Retrying && reported.Add(i.Id + i.Attempts)))
                    await e.WriteLineAsync($"{i.Url}: {i.Error}; trying again").ConfigureAwait(false);
            }
            foreach (var i in items)
            {
                if (i.IsFinished) { if (!quiet) await o.WriteLineAsync($"Saved {i.FullPath}").ConfigureAwait(false); }
                else await e.WriteLineAsync($"{i.Url}: {i.Error}").ConfigureAwait(false);
            }
            return items.Count > 0 && items.All(i => i.IsFinished) && items.Count == opt.Positional.Count ? 0 : 1;
        }
        finally
        {
            try { temp.Delete(true); } catch (IOException) { }
        }
    }

    /// <summary>Simple option parsing: positional values, "--flag", and "--name value" for the known value options.</summary>
    private sealed class Options
    {
        private static readonly HashSet<string> WithValue =
            ["--queue", "-o", "--output", "-f", "--filename", "--kind", "--quality", "--checksum", "--status", "--timeout", "-c", "--connections", "--limit"];
        private static readonly HashSet<string> Flags = ["--paused", "--json", "--delete-file", "-q", "--quiet"];

        public List<string> Positional { get; } = new();
        private readonly Dictionary<string, string> _values = new();
        private readonly HashSet<string> _flags = new();

        public static Options Parse(List<string> args)
        {
            var o = new Options();
            for (int i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (WithValue.Contains(a))
                {
                    if (i + 1 >= args.Count) throw new ArgumentException($"{a} needs a value");
                    o._values[a] = args[++i];
                }
                else if (Flags.Contains(a)) o._flags.Add(a);
                else if (a.StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"Unknown option {a}");
                else o.Positional.Add(a);
            }
            return o;
        }

        public string? Get(params string[] names) => names.Select(n => _values.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);
        public bool Has(params string[] names) => names.Any(_flags.Contains);
    }
}
