using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;

namespace SwiftGet.Core.Integration;

public sealed class ApiError(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>Something that answers API calls: the running app over HTTP, or an <see cref="ApiService"/> in the same process.</summary>
public interface IApiBackend
{
    /// <summary>Throws <see cref="ApiError"/> for error answers, and ApiError 503 when SwiftGet is not running.</summary>
    Task<JsonNode> CallAsync(string method, string path, JsonObject? body = null, CancellationToken ct = default);
}

/// <summary>
/// The local API, compatible with SwiftGet 2 (same paths, fields and token header), so scripts, the console tool
/// and the MCP server work with either version.
/// <code>
/// GET    /v1/status                         app, version, counts, speed
/// GET    /v1/downloads                      all downloads
/// GET    /v1/downloads/{id}                 one (id, its first 4+ characters, or the exact file name)
/// POST   /v1/downloads                      {url, filename?, folder?, start?, queue?, kind?, quality?, referer?, cookies?,
///                                           checksum?, description?, interactive?}
/// POST   /v1/downloads/{id}/pause|resume|redownload
/// DELETE /v1/downloads/{id}?delete_file=1
/// POST   /v1/all/pause|resume
/// GET    /v1/queues ; POST /v1/queues/{name or id}/start|stop
/// GET    /v1/speed-limit ; PUT /v1/speed-limit {enabled, kbps}
/// GET    /v1/capture-rules ; POST /v1/app/quit
/// </code>
/// </summary>
public sealed class ApiService(DownloadManager mgr) : IApiBackend
{
    public const string TokenHeader = "X-SwiftGet-Token";
    public static string Version => typeof(ApiService).Assembly.GetName().Version?.ToString(3) ?? "3";

    /// <summary>Shows the Add dialog for {"interactive":true} requests (set by the app).</summary>
    public Func<JsonObject, Task>? InteractiveAdd { get; set; }
    /// <summary>Quits the app (set by the app).</summary>
    public Action? Quit { get; set; }

    public Task<JsonNode> CallAsync(string method, string path, JsonObject? body = null, CancellationToken ct = default)
        => HandleAsync(method, path, body);

    public async Task<JsonNode> HandleAsync(string method, string pathAndQuery, JsonObject? body)
    {
        var q = pathAndQuery.Split('?', 2);
        var parts = q[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var query = q.Length > 1 ? q[1] : "";
        if (parts.Length == 0 || parts[0] != "v1") throw new ApiError(404, "Not found");
        parts = parts[1..];
        switch (method, parts.Length > 0 ? parts[0] : "", parts.Length)
        {
            case ("GET", "status", 1): return Status();
            case ("GET", "downloads", 1): return new JsonArray(mgr.Items.Select(i => (JsonNode)Describe(i)).ToArray());
            case ("GET", "downloads", 2): return Describe(Find(parts[1]));
            case ("POST", "downloads", 1): return await AddAsync(body ?? new JsonObject());
            case ("POST", "downloads", 3): return await ActionAsync(parts[1], parts[2]);
            case ("DELETE", "downloads", 2):
            {
                var item = Find(parts[1]);
                bool delete = query.Split('&').Any(p => p is "delete_file=1" or "delete_file=true");
                await mgr.DeleteAsync([item.Id], delete);
                return new JsonObject { ["removed"] = item.Id };
            }
            case ("POST", "all", 2) when parts[1] is "pause" or "resume":
                if (parts[1] == "pause") mgr.StopAll();
                else foreach (var i in mgr.Items.Where(i => !i.IsFinished && !i.IsActive)) mgr.Resume(i.Id);
                return Status();
            case ("GET", "queues", 1): return Queues();
            case ("POST", "queues", 3) when parts[2] is "start" or "stop":
            {
                var queue = FindQueue(parts[1]);
                bool start = parts[2] == "start";
                var mine = mgr.Items.Where(i => i.QueueId == queue.Id && !i.IsFinished).ToList();
                // What the manager will touch: on start, files neither running nor waiting; on stop, those the queue started.
                int changed = start
                    ? mine.Count(i => i.Status is not (DownloadStatus.Queued or DownloadStatus.Connecting or DownloadStatus.Downloading
                                                        or DownloadStatus.Verifying or DownloadStatus.Merging))
                    : mine.Count(i => !i.StartRequested && i.Status is not (DownloadStatus.Stopped or DownloadStatus.Error));
                if (start) mgr.StartQueue(queue.Id); else mgr.StopQueue(queue.Id);
                return new JsonObject { ["queue"] = queue.Name, ["changed"] = changed };
            }
            case ("GET", "speed-limit", 1): return SpeedLimit();
            case ("PUT", "speed-limit", 1):
            {
                var b = body ?? new JsonObject();
                if (b["enabled"] is JsonValue e && e.TryGetValue<bool>(out var on)) mgr.Settings.SpeedLimiterEnabled = on;
                var kbps = AppPipe.Long(b, "kbps");
                if (kbps > 0) mgr.Settings.SpeedLimitKBps = kbps;
                mgr.ApplySettings();
                try { mgr.SaveSettings(); } catch (IOException) { }
                return SpeedLimit();
            }
            case ("GET", "capture-rules", 1): return CaptureRules.From(mgr.Settings).ToJson();
            case ("POST", "app", 2) when parts[1] == "quit":
                if (Quit is null) throw new ApiError(501, "Not available");
                Quit();
                return new JsonObject { ["quitting"] = true };
        }
        throw new ApiError(404, "Not found");
    }

    private JsonObject Status()
    {
        var items = mgr.Items;
        var counts = new JsonObject();
        foreach (var g in items.GroupBy(i => StatusName(i)).OrderBy(g => g.Key)) counts[g.Key] = g.Count();
        return new JsonObject
        {
            ["app"] = "SwiftGet",
            ["version"] = Version,
            ["counts"] = counts,
            ["speed"] = Math.Round(mgr.TotalSpeed),
            ["upload_speed"] = Math.Round(items.Where(i => i.Seeding).Sum(i => i.UploadSpeed)),
        };
    }

    private JsonObject SpeedLimit() => new()
    {
        ["enabled"] = mgr.Settings.SpeedLimiterEnabled,
        ["kbps"] = mgr.Settings.SpeedLimitKBps,
    };

    private JsonArray Queues()
    {
        var items = mgr.Items;
        return new JsonArray(mgr.Queues.Select(q => (JsonNode)new JsonObject
        {
            ["id"] = q.Id,
            ["name"] = q.Name,
            ["running"] = q.Running,
            ["max_simultaneous"] = q.MaxConcurrent,
            ["waiting"] = items.Count(i => i.QueueId == q.Id && !i.IsFinished),
            ["schedule"] = new JsonObject
            {
                ["enabled"] = q.ScheduleEnabled,
                ["start"] = q.StartAt?.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                ["stop"] = q.StopAt?.ToString(@"hh\:mm", CultureInfo.InvariantCulture),
            },
        }).ToArray());
    }

    /// <summary>SwiftGet 2's status words: downloading, queued, retrying, paused, completed, error.</summary>
    public static string StatusName(DownloadItem i) => i.Status switch
    {
        DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying or DownloadStatus.Merging => "downloading",
        DownloadStatus.Queued => "queued",
        DownloadStatus.Retrying => "retrying",
        DownloadStatus.Complete => i.Seeding ? "seeding" : "completed",
        DownloadStatus.Error => "error",
        _ => "paused",
    };

    public static JsonObject Describe(DownloadItem i) => new()
    {
        ["id"] = i.Id,
        ["url"] = i.Url,
        ["filename"] = i.FileName,
        ["folder"] = i.Directory,
        ["path"] = string.IsNullOrEmpty(i.FileName) ? null : i.FullPath,
        ["kind"] = i.Kind.ToString().ToLowerInvariant(),
        ["status"] = StatusName(i),
        ["progress"] = Math.Round(i.Progress * 100, 2),
        ["size"] = i.TotalBytes >= 0 ? i.TotalBytes : null,
        ["downloaded"] = i.DownloadedBytes,
        ["speed"] = Math.Round(i.Speed),
        ["eta"] = i.SecondsLeft is { } s ? Math.Round(s) : null,
        ["category"] = i.Category,
        ["queue"] = i.QueueId,
        ["description"] = i.Description,
        ["error"] = i.Error,
        ["added"] = i.AddedAt.ToString("o", CultureInfo.InvariantCulture),
        ["completed"] = i.CompletedAt?.ToString("o", CultureInfo.InvariantCulture),
    };

    /// <summary>A download by id, by the first 4+ characters of its id, or by its exact file name.</summary>
    public DownloadItem Find(string key)
    {
        var items = mgr.Items;
        var exact = items.FirstOrDefault(i => i.Id == key);
        if (exact is not null) return exact;
        if (key.Length >= 4)
        {
            var byPrefix = items.Where(i => i.Id.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (byPrefix.Count == 1) return byPrefix[0];
            if (byPrefix.Count > 1) throw new ApiError(409, $"\"{key}\" matches {byPrefix.Count} downloads; give more of the id");
        }
        var byName = items.Where(i => string.Equals(i.FileName, key, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1) return byName[0];
        throw new ApiError(404, byName.Count > 1 ? $"Several downloads are called \"{key}\"; use the id" : "No such download");
    }

    private DownloadQueue FindQueue(string key)
        => mgr.Queues.FirstOrDefault(q => q.Id == key)
           ?? mgr.Queues.FirstOrDefault(q => string.Equals(q.Name, key, StringComparison.OrdinalIgnoreCase))
           ?? throw new ApiError(404, "No such queue");

    private async Task<JsonNode> ActionAsync(string key, string what)
    {
        var item = Find(key);
        switch (what)
        {
            case "pause": mgr.Stop(item.Id); break;
            case "resume": mgr.Resume(item.Id); break;
            case "redownload": await mgr.RedownloadAsync(item.Id); break;
            default: throw new ApiError(404, "Unknown action");
        }
        return Describe(item);
    }

    private async Task<JsonNode> AddAsync(JsonObject body)
    {
        var url = AppPipe.Str(body, "url")?.Trim() ?? "";
        var kindText = AppPipe.Str(body, "kind")?.ToLowerInvariant();
        bool isMagnet = url.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase);
        bool isWeb = Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps";
        if (!isMagnet && !isWeb) throw new ApiError(400, "A valid http(s), ftp(s) or magnet link is required");

        var kind = kindText switch
        {
            "video" => DownloadKind.Video,
            "torrent" => DownloadKind.Torrent,
            "file" => DownloadKind.File,
            _ => isMagnet || (u?.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) == true && mgr.TorrentEngine is not null)
                ? DownloadKind.Torrent : DownloadKind.File,
        };
        if (kind == DownloadKind.Torrent && mgr.TorrentEngine is null) throw new ApiError(400, "Torrent support is not available");
        if (kind == DownloadKind.Video && !mgr.VideoTools.Available) throw new ApiError(400, "yt-dlp was not found next to SwiftGet");

        if (AppPipe.Bool(body, "interactive") && InteractiveAdd is not null)
        {
            await InteractiveAdd(body);
            return new JsonObject { ["accepted"] = true, ["interactive"] = true };
        }

        string? queueId = null;
        if (AppPipe.Str(body, "queue") is { Length: > 0 } qn) queueId = FindQueue(qn).Id;
        var checksum = AppPipe.Str(body, "checksum");
        if (!string.IsNullOrWhiteSpace(checksum))
        {
            try { Checksum.Parse(checksum); }
            catch (FormatException e) { throw new ApiError(400, e.Message); }
        }
        bool start = body["start"] is not JsonValue sv || !sv.TryGetValue<bool>(out var st) || st;
        var item = mgr.Add(new AddRequest
        {
            Url = url,
            FileName = AppPipe.Str(body, "filename"),
            Directory = AppPipe.Str(body, "folder"),
            Referrer = AppPipe.Str(body, "referer"),
            Cookies = AppPipe.Str(body, "cookies"),
            Checksum = checksum,
            Description = AppPipe.Str(body, "description") ?? "",
            QueueId = queueId,
            TotalBytes = AppPipe.Long(body, "size") is > 0 and var size ? size : -1,
            Kind = kind,
            VideoFormat = kind == DownloadKind.Video ? VideoProbe.SelectorFor(AppPipe.Str(body, "quality"), mgr.VideoTools.Ffmpeg is not null) : null,
            Category = kind == DownloadKind.Video ? (AppPipe.Str(body, "quality") == "audio" ? Categories.Music : Categories.Video) : null,
            Mode = start ? AddMode.StartNow : AddMode.Later,
        });
        if (!start && queueId is null) mgr.Stop(item.Id); // "paused": neither running nor waiting for a queue
        return Describe(item);
    }
}

/// <summary>Where the running app's API is: api.json in the data folder (port and token), as in SwiftGet 2.</summary>
public sealed record ApiInfo(int Port, string Token, string Version)
{
    public static string PathIn(string dataDir) => Path.Combine(dataDir, "api.json");

    public static ApiInfo? Read(string dataDir)
    {
        try
        {
            var o = JsonNode.Parse(File.ReadAllText(PathIn(dataDir))) as JsonObject;
            var port = (int)AppPipe.Long(o, "port");
            var token = AppPipe.Str(o, "token");
            return port > 0 && token is { Length: > 0 } ? new ApiInfo(port, token, AppPipe.Str(o, "version") ?? "") : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public void Write(string dataDir)
    {
        var json = new JsonObject { ["port"] = Port, ["token"] = Token, ["version"] = Version }.ToJsonString();
        AtomicFile.WriteAllBytes(PathIn(dataDir), Encoding.UTF8.GetBytes(json));
    }
}

/// <summary>
/// The app's end of the API: plain HTTP/1.1 on 127.0.0.1 only. Every request needs the token from api.json in the
/// X-SwiftGet-Token header; browsers cannot send that header to another site without permission, so web pages
/// cannot use the API either.
/// </summary>
public sealed class LocalApiServer : IAsyncDisposable
{
    private readonly ApiService _api;
    private readonly string _dataDir;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task _loop = Task.CompletedTask;

    public LocalApiServer(ApiService api, string dataDir, int port = 0)
    {
        _api = api;
        _dataDir = dataDir;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public ApiInfo? Info { get; private set; }

    public void Start()
    {
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        // Keep the token between starts so scripts that copied it keep working.
        var token = ApiInfo.Read(_dataDir)?.Token is { Length: >= 20 } old ? old
            : Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Info = new ApiInfo(port, token, ApiService.Version);
        Info.Write(_dataDir);
        _loop = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException) { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var stream = client.GetStream();
                var (method, target, headers, body) = await ReadRequestAsync(stream, timeout.Token).ConfigureAwait(false);
                int code = 200;
                JsonNode answer;
                try
                {
                    headers.TryGetValue(ApiService.TokenHeader.ToLowerInvariant(), out var token);
                    if (token is null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(Info!.Token)))
                        throw new ApiError(401, "Missing or wrong token");
                    JsonObject? json = null;
                    if (body.Length > 0)
                    {
                        try { json = JsonNode.Parse(body) as JsonObject ?? throw new ApiError(400, "Body must be a JSON object"); }
                        catch (JsonException) { throw new ApiError(400, "Body must be JSON"); }
                    }
                    answer = await _api.HandleAsync(method, target, json).ConfigureAwait(false);
                    if (method == "POST" && target.TrimEnd('/') == "/v1/downloads") code = 201;
                }
                catch (ApiError e) { code = e.Code; answer = new JsonObject { ["error"] = e.Message }; }
                catch (ArgumentException e) { code = 400; answer = new JsonObject { ["error"] = e.Message }; }
                catch (Exception e) { code = 500; answer = new JsonObject { ["error"] = $"{e.GetType().Name}: {e.Message}" }; }
                await WriteResponseAsync(stream, code, answer, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ApiError or SocketException) { }
        }
    }

    private static async Task<(string Method, string Target, Dictionary<string, string> Headers, byte[] Body)> ReadRequestAsync(Stream s, CancellationToken ct)
    {
        var head = new MemoryStream();
        var one = new byte[1];
        // Read up to the blank line that ends the headers (at most 32 KB).
        while (head.Length < 32 * 1024)
        {
            if (await s.ReadAsync(one, ct).ConfigureAwait(false) == 0) throw new IOException("closed");
            head.WriteByte(one[0]);
            var b = head.GetBuffer();
            int n = (int)head.Length;
            if (n >= 4 && b[n - 4] == '\r' && b[n - 3] == '\n' && b[n - 2] == '\r' && b[n - 1] == '\n') break;
        }
        var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 3) throw new ApiError(400, "Bad request");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines.Skip(1))
        {
            var c = l.IndexOf(':');
            if (c > 0) headers[l[..c].Trim().ToLowerInvariant()] = l[(c + 1)..].Trim();
        }
        int length = headers.TryGetValue("content-length", out var cl) && int.TryParse(cl, out var x) ? x : 0;
        if (length > 1_000_000) throw new ApiError(413, "Request too large");
        var body = new byte[length];
        int got = 0;
        while (got < length)
        {
            int r = await s.ReadAsync(body.AsMemory(got), ct).ConfigureAwait(false);
            if (r == 0) throw new IOException("closed");
            got += r;
        }
        return (first[0].ToUpperInvariant(), first[1], headers, body);
    }

    private static async Task WriteResponseAsync(Stream s, int code, JsonNode answer, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(answer.ToJsonString());
        var reason = code switch { 200 => "OK", 201 => "Created", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", 409 => "Conflict", 413 => "Payload Too Large", 501 => "Not Implemented", _ => "Error" };
        var head = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await s.WriteAsync(body, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        // Leave api.json: the token stays the same next time; the port is rewritten on start.
    }
}

/// <summary>Calls the running app's API (the console tool and the MCP server use this).</summary>
public sealed class ApiClient(string dataDir) : IApiBackend
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };

    public async Task<bool> IsRunningAsync()
    {
        if (ApiInfo.Read(dataDir) is null) return false;
        try { await CallAsync("GET", "/v1/status").ConfigureAwait(false); return true; }
        catch (ApiError) { return false; }
    }

    public async Task<JsonNode> CallAsync(string method, string path, JsonObject? body = null, CancellationToken ct = default)
    {
        var info = ApiInfo.Read(dataDir) ?? throw new ApiError(503, "SwiftGet is not running");
        using var req = new HttpRequestMessage(new HttpMethod(method), $"http://127.0.0.1:{info.Port}{path}");
        req.Headers.TryAddWithoutValidation(ApiService.TokenHeader, info.Token);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage resp;
        try { resp = await Http.SendAsync(req, ct).ConfigureAwait(false); }
        catch (HttpRequestException) { throw new ApiError(503, "SwiftGet is not running"); }
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonNode? node;
            try { node = JsonNode.Parse(text); }
            catch (JsonException) { throw new ApiError((int)resp.StatusCode, "Unreadable answer from SwiftGet"); }
            if (!resp.IsSuccessStatusCode)
                throw new ApiError((int)resp.StatusCode, AppPipe.Str(node as JsonObject, "error") ?? resp.ReasonPhrase ?? "Error");
            return node ?? new JsonObject();
        }
    }
}
