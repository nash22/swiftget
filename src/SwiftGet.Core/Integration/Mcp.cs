using System.Text.Json;
using System.Text.Json.Nodes;

namespace SwiftGet.Core.Integration;

/// <summary>
/// An MCP (Model Context Protocol) server over stdio, so AI assistants (Claude Desktop, Claude Code, VS Code…) can
/// manage downloads: <c>swiftget-cli mcp</c>. One JSON-RPC message per line. Same tool names as SwiftGet 2.
/// It talks to the running app through the local API and starts SwiftGet (in the tray) when needed.
/// </summary>
public sealed class McpServer(IApiBackend api, Func<Task<bool>>? startApp = null)
{
    public static readonly string[] SupportedVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    private static readonly JsonObject IdProp = new()
    {
        ["type"] = "string", ["description"] = "Download id (or its first 4+ characters) or the exact file name",
    };

    private static JsonObject Schema(JsonObject props, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = props,
        ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
    };

    private static JsonObject Tool(string name, string description, JsonObject schema, bool readOnly = false) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = schema,
        ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly },
    };

    public static JsonArray Tools() =>
    [
        Tool("list_downloads", "List downloads with status, progress, size and speed.", Schema(new JsonObject
        {
            ["status"] = new JsonObject { ["type"] = "string", ["description"] = "Only this status: downloading, queued, retrying, paused, completed, seeding, error" },
        }), readOnly: true),
        Tool("get_download", "Details of one download.", Schema(new JsonObject { ["id"] = IdProp.DeepClone() }, "id"), readOnly: true),
        Tool("add_download",
            "Add a download: an http(s) or ftp(s) link, a magnet link or .torrent URL, or a video page (kind=video). " +
            "Starts at once unless start is false.",
            Schema(new JsonObject
            {
                ["url"] = new JsonObject { ["type"] = "string" },
                ["filename"] = new JsonObject { ["type"] = "string", ["description"] = "File name to save as (default: from the server)" },
                ["folder"] = new JsonObject { ["type"] = "string", ["description"] = "Folder to save into (default: the category's folder)" },
                ["queue"] = new JsonObject { ["type"] = "string", ["description"] = "Queue name (default: Main queue)" },
                ["start"] = new JsonObject { ["type"] = "boolean", ["description"] = "Start now (default true); false = add paused" },
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("file", "video", "torrent") },
                ["quality"] = new JsonObject { ["type"] = "string", ["description"] = "Video only: best, 1080, 720, 480, audio" },
                ["checksum"] = new JsonObject { ["type"] = "string", ["description"] = "e.g. sha256:<hex>; the file is verified when done" },
            }, "url")),
        Tool("pause_download", "Pause a download, or every download with id 'all'.", Schema(new JsonObject { ["id"] = IdProp.DeepClone() }, "id")),
        Tool("resume_download", "Resume a download, or every download with id 'all'.", Schema(new JsonObject { ["id"] = IdProp.DeepClone() }, "id")),
        Tool("remove_download", "Remove a download from the list (unfinished data is deleted; the finished file only with delete_file).",
            Schema(new JsonObject { ["id"] = IdProp.DeepClone(), ["delete_file"] = new JsonObject { ["type"] = "boolean" } }, "id")),
        Tool("list_queues", "List queues with their schedule.", Schema(new JsonObject()), readOnly: true),
        Tool("start_queue", "Start every waiting download in a queue.", Schema(new JsonObject { ["name"] = new JsonObject { ["type"] = "string" } }, "name")),
        Tool("stop_queue", "Stop the downloads of a queue.", Schema(new JsonObject { ["name"] = new JsonObject { ["type"] = "string" } }, "name")),
        Tool("set_speed_limit", "Limit the total download speed (KB/s), or turn the limit off with 0.",
            Schema(new JsonObject { ["kbps"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 } }, "kbps")),
    ];

    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct = default)
    {
        while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? reply;
            try
            {
                reply = JsonNode.Parse(line) is JsonObject msg ? await HandleAsync(msg).ConfigureAwait(false)
                      : Error(null, -32600, "Invalid request");
            }
            catch (JsonException) { reply = Error(null, -32700, "Parse error"); }
            if (reply is null) continue;
            await output.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>The answer to one message, or null for notifications (no id).</summary>
    public async Task<JsonObject?> HandleAsync(JsonObject msg)
    {
        var id = msg["id"]?.DeepClone();
        var method = AppPipe.Str(msg, "method");
        if (id is null) return null; // notifications/initialized and the like
        var p = msg["params"] as JsonObject ?? new JsonObject();
        switch (method)
        {
            case "initialize":
                var asked = AppPipe.Str(p, "protocolVersion");
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = asked is not null && SupportedVersions.Contains(asked) ? asked : SupportedVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "swiftget", ["title"] = "SwiftGet download manager", ["version"] = ApiService.Version },
                    ["instructions"] = "Manages the downloads of the SwiftGet download manager on this computer: add links, "
                                       + "check progress, pause, resume, remove, run queues and set the speed limit.",
                });
            case "ping":
                return Result(id, new JsonObject());
            case "tools/list":
                return Result(id, new JsonObject { ["tools"] = Tools() });
            case "tools/call":
                var name = AppPipe.Str(p, "name") ?? "";
                var args = p["arguments"] as JsonObject ?? new JsonObject();
                return Result(id, await CallToolAsync(name, args).ConfigureAwait(false));
            default:
                return Error(id, -32601, $"Unknown method {method}");
        }
    }

    private async Task<JsonObject> CallToolAsync(string name, JsonObject a)
    {
        try
        {
            JsonNode data;
            try { data = await RunToolAsync(name, a).ConfigureAwait(false); }
            catch (ApiError e) when (e.Code == 503 && startApp is not null)
            {
                if (!await startApp().ConfigureAwait(false)) throw;
                data = await RunToolAsync(name, a).ConfigureAwait(false);
            }
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) }),
                ["isError"] = false,
            };
        }
        catch (ApiError e)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = e.Message }),
                ["isError"] = true,
            };
        }
    }

    private async Task<JsonNode> RunToolAsync(string name, JsonObject a)
    {
        string Id() => Uri.EscapeDataString(AppPipe.Str(a, "id") ?? throw new ApiError(400, "id is required"));
        string Name() => Uri.EscapeDataString(AppPipe.Str(a, "name") ?? throw new ApiError(400, "name is required"));
        switch (name)
        {
            case "list_downloads":
                var all = await api.CallAsync("GET", "/v1/downloads").ConfigureAwait(false);
                if (AppPipe.Str(a, "status") is { Length: > 0 } st && all is JsonArray arr)
                    return new JsonArray(arr.OfType<JsonObject>().Where(d => AppPipe.Str(d, "status") == st.ToLowerInvariant())
                        .Select(d => (JsonNode)d.DeepClone()).ToArray());
                return all;
            case "get_download":
                return await api.CallAsync("GET", "/v1/downloads/" + Id()).ConfigureAwait(false);
            case "add_download":
                return await api.CallAsync("POST", "/v1/downloads", (JsonObject)a.DeepClone()).ConfigureAwait(false);
            case "pause_download":
            case "resume_download":
                var what = name == "pause_download" ? "pause" : "resume";
                return AppPipe.Str(a, "id") == "all"
                    ? await api.CallAsync("POST", "/v1/all/" + what).ConfigureAwait(false)
                    : await api.CallAsync("POST", $"/v1/downloads/{Id()}/{what}").ConfigureAwait(false);
            case "remove_download":
                return await api.CallAsync("DELETE", $"/v1/downloads/{Id()}" + (AppPipe.Bool(a, "delete_file") ? "?delete_file=1" : ""))
                    .ConfigureAwait(false);
            case "list_queues":
                return await api.CallAsync("GET", "/v1/queues").ConfigureAwait(false);
            case "start_queue":
                return await api.CallAsync("POST", $"/v1/queues/{Name()}/start").ConfigureAwait(false);
            case "stop_queue":
                return await api.CallAsync("POST", $"/v1/queues/{Name()}/stop").ConfigureAwait(false);
            case "set_speed_limit":
                var kbps = AppPipe.Long(a, "kbps");
                return await api.CallAsync("PUT", "/v1/speed-limit",
                    kbps > 0 ? new JsonObject { ["enabled"] = true, ["kbps"] = kbps } : new JsonObject { ["enabled"] = false }).ConfigureAwait(false);
            default:
                throw new ApiError(404, $"Unknown tool {name}");
        }
    }

    private static JsonObject Result(JsonNode id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}
