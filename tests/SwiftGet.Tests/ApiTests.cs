using System.Net;
using System.Text.Json.Nodes;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

public static class ApiTests
{
    private static string S(JsonNode? n, string key) => n?[key]?.GetValue<string>() ?? "";

    private static async Task<int> Code(Func<Task> call)
    {
        try { await call(); return 200; }
        catch (ApiError e) { return e.Code; }
    }

    [Test]
    public static async Task ApiServiceAnswersLikeSwiftGet2()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var api = new ApiService(mgr);

        var added = (JsonObject)await api.HandleAsync("POST", "/v1/downloads", new JsonObject
        {
            ["url"] = srv.Url("/file/report.pdf?size=200000"), ["description"] = "from a script",
        });
        Assert.Equal("file", S(added, "kind"));
        var item = mgr.Items.Single();
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);

        var one = await api.HandleAsync("GET", "/v1/downloads/" + item.Id[..5], null);
        Assert.Equal("completed", S(one, "status"));
        Assert.Equal("report.pdf", S(one, "filename"));
        Assert.Equal(item.FullPath, S(one, "path"));
        Assert.Equal(100.0, one!["progress"]!.GetValue<double>(), "progress in percent");
        Assert.Equal(200000L, one["size"]!.GetValue<long>());
        Assert.Equal("from a script", S(one, "description"));
        Assert.Equal(item.Id, S(await api.HandleAsync("GET", "/v1/downloads/REPORT.PDF", null), "id"), "found by file name");

        var paused = (JsonObject)await api.HandleAsync("POST", "/v1/downloads", new JsonObject
        {
            ["url"] = srv.Url("/file/later.zip?size=1000"), ["start"] = false,
        });
        Assert.Equal("paused", S(paused, "status"), "start:false adds it paused");
        var status = await api.HandleAsync("GET", "/v1/status", null);
        Assert.Equal("SwiftGet", S(status, "app"));
        Assert.Equal(1, status!["counts"]!["completed"]!.GetValue<int>());
        Assert.Equal(1, status["counts"]!["paused"]!.GetValue<int>());

        var list = (JsonArray)await api.HandleAsync("GET", "/v1/downloads", null);
        Assert.Equal(2, list.Count);

        // Errors carry SwiftGet 2's codes.
        Assert.Equal(400, await Code(() => api.HandleAsync("POST", "/v1/downloads", new JsonObject { ["url"] = "javascript:alert(1)" })));
        Assert.Equal(400, await Code(() => api.HandleAsync("POST", "/v1/downloads", new JsonObject { ["url"] = "magnet:?xt=urn:btih:abc" })), "no torrent engine");
        Assert.Equal(400, await Code(() => api.HandleAsync("POST", "/v1/downloads",
            new JsonObject { ["url"] = srv.Url("/file/x.bin?size=10"), ["checksum"] = "sha256:zz" })), "bad checksum");
        Assert.Equal(404, await Code(() => api.HandleAsync("GET", "/v1/downloads/nothing-like-this", null)));
        Assert.Equal(404, await Code(() => api.HandleAsync("POST", "/v1/queues/No such queue/start", null)));
        Assert.Equal(404, await Code(() => api.HandleAsync("GET", "/v2/status", null)));
        Assert.Equal(501, await Code(() => api.HandleAsync("POST", "/v1/app/quit", null)), "quit only inside the app");

        // Queues by name, and the speed limit.
        var queues = (JsonArray)await api.HandleAsync("GET", "/v1/queues", null);
        var main = queues.Single()!;
        Assert.Equal(1, main["waiting"]!.GetValue<int>(), "one unfinished file in the queue");
        var started = await api.HandleAsync("POST", $"/v1/queues/{Uri.EscapeDataString(S(main, "name"))}/start", null);
        Assert.Equal(1, started!["changed"]!.GetValue<int>(), "the paused file starts with its queue");
        await EngineTests.WaitFor(mgr, mgr.Items.Single(i => i.Id == S(paused, "id")), DownloadStatus.Complete);

        var limit = await api.HandleAsync("PUT", "/v1/speed-limit", new JsonObject { ["enabled"] = true, ["kbps"] = 300 });
        Assert.True(limit!["enabled"]!.GetValue<bool>(), "limit on");
        Assert.True(mgr.Settings.SpeedLimiterEnabled && mgr.Settings.SpeedLimitKBps == 300, "applied to the settings");

        var removed = await api.HandleAsync("DELETE", $"/v1/downloads/{item.Id}?delete_file=1", null);
        Assert.Equal(item.Id, S(removed, "removed"));
        Assert.False(File.Exists(item.FullPath), "file deleted with delete_file=1");
        Assert.Equal(1, mgr.Items.Count);
    }

    [Test]
    public static async Task ApiAddsVideosTorrentsAndInteractive()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        mgr.TorrentEngine = new FakeTorrentEngine();
        var api = new ApiService(mgr);

        var t = await api.HandleAsync("POST", "/v1/downloads", new JsonObject { ["url"] = "magnet:?xt=urn:btih:abc123&dn=x", ["start"] = false });
        Assert.Equal("torrent", S(t, "kind"), "magnet links are torrents");

        JsonObject? shown = null;
        api.InteractiveAdd = b => { shown = b; return Task.CompletedTask; };
        var r = await api.HandleAsync("POST", "/v1/downloads", new JsonObject { ["url"] = "https://files.invalid/a.zip", ["interactive"] = true });
        Assert.True(r!["interactive"]!.GetValue<bool>() && shown is not null, "interactive adds go to the dialog");
        Assert.Equal(1, mgr.Items.Count, "and are not added directly");

        Assert.Equal("bv*[height<=720]+ba/b[height<=720]", SwiftGet.Core.Engine.VideoProbe.SelectorFor("720p", true));
        Assert.Equal("b[height<=480]/b", SwiftGet.Core.Engine.VideoProbe.SelectorFor("480", false));
        Assert.Equal("ba[ext=m4a]/ba/b", SwiftGet.Core.Engine.VideoProbe.SelectorFor("audio", true));
        Assert.Equal("bv*+ba/b", SwiftGet.Core.Engine.VideoProbe.SelectorFor(null, true));
    }

    [Test]
    public static async Task LocalServerNeedsTheToken()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var data = dir.File("data");
        var api = new ApiService(mgr);
        bool quit = false;
        api.Quit = () => quit = true;

        string firstToken;
        await using (var server = new LocalApiServer(api, data))
        {
            server.Start();
            var info = ApiInfo.Read(data)!;
            Assert.True(info.Port > 0 && info.Token.Length >= 20, "api.json written");
            firstToken = info.Token;

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            var noToken = await http.GetAsync($"http://127.0.0.1:{info.Port}/v1/status");
            Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode, "no token");
            var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{info.Port}/v1/status");
            req.Headers.Add(ApiService.TokenHeader, info.Token + "x");
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(req)).StatusCode, "wrong token");
            var bad = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{info.Port}/v1/downloads") { Content = new StringContent("{not json") };
            bad.Headers.Add(ApiService.TokenHeader, info.Token);
            var badResp = await http.SendAsync(bad);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode, "bad JSON");
            Assert.True((await badResp.Content.ReadAsStringAsync()).Contains("\"error\""), "errors as {error}");
            var add = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{info.Port}/v1/downloads")
            {
                Content = new StringContent($"{{\"url\":\"{srv.Url("/file/via-http.bin?size=150000")}\"}}"),
            };
            add.Headers.Add(ApiService.TokenHeader, info.Token);
            Assert.Equal(HttpStatusCode.Created, (await http.SendAsync(add)).StatusCode, "201 for a new download");

            var client = new ApiClient(data);
            Assert.True(await client.IsRunningAsync(), "client sees the app");
            var item = mgr.Items.Single();
            await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
            var d = await client.CallAsync("GET", "/v1/downloads/via-http.bin");
            Assert.Equal("completed", S(d, "status"));
            var e = await Assert.ThrowsAsync<ApiError>(() => client.CallAsync("GET", "/v1/downloads/zzzzzz"));
            Assert.Equal(404, e.Code);
            await client.CallAsync("POST", "/v1/app/quit");
            Assert.True(quit, "quit reaches the app");
        }

        await using (var again = new LocalApiServer(api, data))
        {
            again.Start();
            Assert.Equal(firstToken, ApiInfo.Read(data)!.Token, "token kept between starts");
        }
        var gone = await Assert.ThrowsAsync<ApiError>(() => new ApiClient(data).CallAsync("GET", "/v1/status"));
        Assert.Equal(503, gone.Code, "not running");
        Assert.False(await new ApiClient(dir.File("nowhere")).IsRunningAsync(), "no api.json");
    }

    private static async Task<(int Code, string Out, string Err)> Cli(IApiBackend api, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await ConsoleTool.RunAsync(args, o, e, api);
        return (code, o.ToString(), e.ToString());
    }

    [Test]
    public static async Task ConsoleToolCommands()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var api = new ApiService(mgr);

        var r = await Cli(api, "add", srv.Url("/file/one.iso?size=300000"), srv.Url("/file/two.iso?size=1000"), "--paused", "-f", "named.iso");
        Assert.Equal(0, r.Code, r.Err);
        Assert.Equal(2, r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length, "one line per link");
        Assert.True(mgr.Items.All(i => i.Status == DownloadStatus.Stopped), "--paused");

        r = await Cli(api, "list");
        Assert.True(r.Out.Contains("STATUS") && r.Out.Contains("paused"), r.Out);
        r = await Cli(api, "list", "--json", "--status", "paused");
        Assert.Equal(2, JsonNode.Parse(r.Out)!.AsArray().Count, "list --json");

        var first = mgr.Items[0];
        r = await Cli(api, "resume", first.Id[..6]);
        Assert.Equal(0, r.Code, r.Err);
        r = await Cli(api, "wait", first.Id, "--timeout", "30");
        Assert.Equal(0, r.Code, r.Err);
        Assert.True(r.Out.Contains(first.FullPath), "wait prints the path");

        r = await Cli(api, "status");
        Assert.True(r.Out.Contains("1 completed") && r.Out.Contains("1 paused"), r.Out);
        r = await Cli(api, "queues");
        Assert.True(r.Out.Contains("waiting"), r.Out);
        r = await Cli(api, "limit", "2M");
        Assert.Equal("Speed limit: 2048 KB/s", r.Out.Trim());
        r = await Cli(api, "limit", "off");
        Assert.False(mgr.Settings.SpeedLimiterEnabled, "limit off");
        r = await Cli(api, "remove", "named.iso");
        Assert.Equal(0, r.Code, r.Err);
        Assert.Equal(1, mgr.Items.Count, "removed by name");

        Assert.Equal(2, (await Cli(api, "frobnicate")).Code, "unknown command");
        Assert.Equal(2, (await Cli(api, "add", "--queue")).Code, "option without value");
        Assert.Equal(2, (await Cli(api, "add", "x", "--bogus")).Code, "unknown option");
        r = await Cli(api, "pause", "nope-nope");
        Assert.Equal(1, r.Code);
        Assert.True(r.Err.Contains("No such download"), r.Err);
        Assert.Equal(1, (await Cli(api, "add", "not a link")).Code, "bad link");
        Assert.Equal(0, (await Cli(api, "help")).Code);

        r = await Cli(new ApiClient(dir.File("nowhere")), "list");
        Assert.Equal(3, r.Code, "not running");
        Assert.True(r.Err.Contains("not running"), r.Err);

        Assert.Equal(512 * 1024L, ConsoleTool.ParseSpeed("512"));
        Assert.Equal(1536 * 1024L, ConsoleTool.ParseSpeed("1.5MB/s"));
        Assert.Equal(0L, ConsoleTool.ParseSpeed("fast"));
    }

    [Test]
    public static async Task ConsoleAddStartsTheAppWhenNeeded()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var real = new ApiService(mgr);
        bool running = false;
        var backend = new Switch(() => running ? real : null);
        int starts = 0;
        var o = new StringWriter();
        int code = await ConsoleTool.RunAsync(["add", "https://files.invalid/x.zip", "--paused"], o, new StringWriter(), backend,
            () => { starts++; running = true; return Task.FromResult(true); });
        Assert.Equal(0, code);
        Assert.Equal(1, starts, "started once");
        Assert.Equal(1, mgr.Items.Count);
        running = false;
        code = await ConsoleTool.RunAsync(["list"], o, new StringWriter(), backend, () => { starts++; return Task.FromResult(true); });
        Assert.Equal(3, code, "list does not start the app");
    }

    private sealed class Switch(Func<IApiBackend?> current) : IApiBackend
    {
        public Task<JsonNode> CallAsync(string method, string path, JsonObject? body = null, CancellationToken ct = default)
            => (current() ?? throw new ApiError(503, "SwiftGet is not running")).CallAsync(method, path, body, ct);
    }

    [Test]
    public static async Task ConsoleGetDownloadsWithoutTheApp()
    {
        await using var srv = await TestServer.StartAsync();
        using var dir = new TempDir();
        var o = new StringWriter();
        var e = new StringWriter();
        int code = await ConsoleTool.RunAsync(["get", srv.Url("/file/standalone.bin?size=700000"), "-o", dir.File("out"), "-c", "3", "-q"],
            o, e, new ApiClient(dir.File("none")));
        Assert.Equal(0, code, e.ToString());
        Assert.Bytes(TestServer.Expected(700000), File.ReadAllBytes(Path.Combine(dir.File("out"), "standalone.bin")));
        Assert.Equal("", o.ToString(), "-q prints nothing");

        code = await ConsoleTool.RunAsync(["get", srv.Url("/status/404"), "-o", dir.File("out")], o, e, new ApiClient(dir.File("none")));
        Assert.Equal(1, code, "a failed download fails the command");
    }

    [Test]
    public static async Task McpServerSpeaksJsonRpc()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var mcp = new McpServer(new ApiService(mgr));

        var init = await mcp.HandleAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize",
            ["params"] = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "t" } },
        });
        Assert.Equal("2025-06-18", S(init!["result"], "protocolVersion"), "echoes a supported version");
        Assert.Equal("swiftget", S(init["result"]!["serverInfo"], "name"));
        var unknownVersion = await mcp.HandleAsync(new JsonObject { ["id"] = 2, ["method"] = "initialize", ["params"] = new JsonObject { ["protocolVersion"] = "1999-01-01" } });
        Assert.Equal(McpServer.SupportedVersions[0], S(unknownVersion!["result"], "protocolVersion"), "offers its own version");
        Assert.True(await mcp.HandleAsync(new JsonObject { ["method"] = "notifications/initialized" }) is null, "no answer to notifications");

        var tools = (await mcp.HandleAsync(new JsonObject { ["id"] = "t", ["method"] = "tools/list" }))!["result"]!["tools"]!.AsArray();
        var names = tools.Select(t => S(t, "name")).ToHashSet();
        foreach (var n in new[] { "list_downloads", "get_download", "add_download", "pause_download", "resume_download", "remove_download", "list_queues", "start_queue", "stop_queue" })
            Assert.True(names.Contains(n), "SwiftGet 2 tool " + n);

        async Task<(bool IsError, string Text)> Call(string name, JsonObject args)
        {
            var r = await mcp.HandleAsync(new JsonObject { ["id"] = 9, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = args } });
            var res = r!["result"]!;
            return (res["isError"]!.GetValue<bool>(), S(res["content"]![0], "text"));
        }

        var add = await Call("add_download", new JsonObject { ["url"] = srv.Url("/file/mcp.bin?size=120000") });
        Assert.False(add.IsError, add.Text);
        var id = S(JsonNode.Parse(add.Text), "id");
        await EngineTests.WaitFor(mgr, mgr.Items.Single(), DownloadStatus.Complete);
        var done = await Call("list_downloads", new JsonObject { ["status"] = "completed" });
        Assert.Equal(1, JsonNode.Parse(done.Text)!.AsArray().Count, "status filter");
        var none = await Call("list_downloads", new JsonObject { ["status"] = "error" });
        Assert.Equal(0, JsonNode.Parse(none.Text)!.AsArray().Count);
        Assert.False((await Call("get_download", new JsonObject { ["id"] = id[..4] })).IsError, "4-character id");
        Assert.False((await Call("pause_download", new JsonObject { ["id"] = "all" })).IsError, "pause all");
        var missing = await Call("get_download", new JsonObject { ["id"] = "no-such-thing" });
        Assert.True(missing.IsError && missing.Text.Contains("No such download"), "tool errors are results, not protocol errors");
        Assert.True((await Call("teleport", new JsonObject())).IsError, "unknown tool");
        Assert.False((await Call("set_speed_limit", new JsonObject { ["kbps"] = 0 })).IsError);
        Assert.False((await Call("remove_download", new JsonObject { ["id"] = "mcp.bin" })).IsError);
        Assert.Equal(0, mgr.Items.Count);

        var err = await mcp.HandleAsync(new JsonObject { ["id"] = 5, ["method"] = "resources/list" });
        Assert.Equal(-32601, err!["error"]!["code"]!.GetValue<int>(), "unknown method");

        // Over stdio: one message per line, bad lines answered with a parse error.
        var input = new StringReader("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n\nnot json\n{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n");
        var output = new StringWriter();
        await mcp.RunAsync(input, output);
        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length, "ping answer and parse error only");
        Assert.True(JsonNode.Parse(lines[0])!["result"] is JsonObject, "ping");
        Assert.Equal(-32700, JsonNode.Parse(lines[1])!["error"]!["code"]!.GetValue<int>(), "parse error");
    }
}

public static class ApiWindowTests
{
    [Test]
    public static async Task InteractiveAddOpensTheDialogAndQuitExits()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs();
        using var vm = new MainViewModel(mgr, ui, dialogs, new FakeShell());
        var api = new IntegrationHandler(vm, mgr, ui).CreateApi();
        bool exit = false;
        vm.ExitRequested += () => exit = true;

        var answer = api.HandleAsync("POST", "/v1/downloads", new System.Text.Json.Nodes.JsonObject
        {
            ["url"] = "https://files.invalid/setup.exe", ["interactive"] = true, ["filename"] = "tool.exe",
        });
        dialogs.FileInfo = _ => Task.FromResult<AddMode?>(null); // the user cancels
        await Assert.Eventually(() => answer.IsCompleted, "API answer", 10, ui.Drain);
        await Assert.Eventually(() => dialogs.LastFileInfo is not null, "the Add dialog is shown", 20, ui.Drain);
        Assert.Equal("tool.exe", dialogs.LastFileInfo!.FileName, "with the name the caller gave");
        Assert.Equal(0, mgr.Items.Count, "nothing added until the user says so");

        await api.HandleAsync("POST", "/v1/app/quit", null);
        ui.Drain();
        Assert.True(exit, "quit asks the window to exit");
    }
}
