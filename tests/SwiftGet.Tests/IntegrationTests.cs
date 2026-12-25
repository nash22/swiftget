using System.Text.Json.Nodes;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

public sealed class FakeNotifier : INotificationService
{
    public List<(string Title, string Text, string? Path)> Shown = new();
    public void Show(string title, string text, string? path = null) { lock (Shown) Shown.Add((title, text, path)); }
}

public static class IntegrationTests
{
    [Test]
    public static void CaptureRulesFollowSettings()
    {
        var s = new AppSettings { CaptureExcludeSites = "Example.com, .intranet.local", CaptureMinKB = 100 };
        var r = CaptureRules.From(s);
        Assert.True(r.MatchesLink("https://dl.site.org/files/setup-x64.EXE"), "exe");
        Assert.True(r.MatchesLink("https://files.invalid/a/archive.part.r01"), "r0* wildcard");
        Assert.True(r.MatchesLink("https://files.invalid/a/b/Big%20Movie.mkv?token=1"), "query string ignored");
        Assert.False(r.MatchesLink("https://files.invalid/page.html"), "html");
        Assert.False(r.MatchesLink("https://files.invalid/a.zip https://files.invalid/b.zip"), "two links");
        Assert.True(r.MatchesLink("ftp://x.org/a.zip"), "ftp links too");
        Assert.False(r.MatchesLink("https://cdn.example.com/a.zip"), "excluded site (subdomain)");
        Assert.False(r.MatchesLink("https://files.intranet.local/a.zip"), "excluded site with leading dot");
        Assert.False((r with { Enabled = false }).MatchesLink("https://files.invalid/a.zip"), "switched off");

        var json = r.ToJson();
        Assert.Equal(100, json["minSizeKB"]!.GetValue<int>(), "minSizeKB");
        Assert.True(json["types"]!.AsArray().Any(t => t!.GetValue<string>() == "r0*"), "types keep wildcards");
        Assert.Equal("example.com", json["excludeSites"]![0]!.GetValue<string>());
        Assert.False(json["videoButton"]!.GetValue<bool>(), "no video button until video pages are supported");
        Assert.Equal("zip|rar|mkv", string.Join("|", CaptureRules.SplitTypes(".zip, rar;*.mkv zip")));
    }

    [Test]
    public static async Task NativeMessagingFraming()
    {
        var ms = new MemoryStream();
        await NativeMessaging.WriteAsync(ms, new JsonObject { ["type"] = "ping" });
        await NativeMessaging.WriteAsync(ms, new JsonObject { ["text"] = "Résumé ✓" });
        int expected = 8 + System.Text.Encoding.UTF8.GetByteCount("{\"type\":\"ping\"}")
                         + System.Text.Encoding.UTF8.GetByteCount(new JsonObject { ["text"] = "Résumé ✓" }.ToJsonString());
        Assert.Equal((long)expected, ms.Length, "two frames, each a 4-byte length plus the JSON");
        Assert.Equal((byte)15, ms.ToArray()[0], "little-endian length of the first message");
        ms.Position = 0;
        Assert.Equal("ping", (await NativeMessaging.ReadAsync(ms))!["type"]!.GetValue<string>());
        Assert.Equal("Résumé ✓", (await NativeMessaging.ReadAsync(ms))!["text"]!.GetValue<string>());
        Assert.True(await NativeMessaging.ReadAsync(ms) is null, "end of input");

        var truncated = new MemoryStream(ms.ToArray()[..10]);
        Assert.True(await NativeMessaging.ReadAsync(truncated) is null, "truncated message");
        var huge = new MemoryStream([0xFF, 0xFF, 0xFF, 0x7F, 1, 2]);
        Assert.True(await NativeMessaging.ReadAsync(huge) is null, "absurd length refused");
    }

    [Test]
    public static void CommandLineUnderstandsIdmSwitches()
    {
        var c = LaunchCommand.Parse(["/d", "https://files.invalid/a.zip", "/p", @"D:\Files", "/f", "b.zip", "/n", "/d", "https://files.invalid/c.iso", "/a", "/s"]);
        Assert.Equal(2, c.Adds.Count, "adds");
        Assert.Equal(new AddSpec("https://files.invalid/a.zip", @"D:\Files", "b.zip"), c.Adds[0]);
        Assert.Equal(new AddSpec("https://files.invalid/c.iso"), c.Adds[1]);
        Assert.True(c.Silent && c.Later && c.StartQueue, "flags");
        Assert.Equal(0, c.Problems.Count, "no problems");

        c = LaunchCommand.Parse(["https://files.invalid/one.pdf", "-minimized"]);
        Assert.Equal("https://files.invalid/one.pdf", c.Adds.Single().Url);
        Assert.True(c.Minimized, "minimized");
        Assert.False(c.Silent, "asks with the dialog");

        c = LaunchCommand.Parse(["/d", "notaurl", "/p", "x", "--what"]);
        Assert.Equal(3, c.Problems.Count, "problems: " + string.Join("; ", c.Problems));

        Assert.True(LaunchCommand.Parse(["chrome-extension://ohdibbdblaphekkpciofmpbkhkebkdkk/", "--parent-window=0"]).HostMode, "chrome");
        Assert.True(LaunchCommand.Parse([@"C:\Users\you\AppData\Local\SwiftGet\nmhost\com.swiftget.host.firefox.json", "swiftget@swiftget.app"]).HostMode, "firefox");
        Assert.False(LaunchCommand.Parse([]).HostMode, "plain start");
        var toast = LaunchCommand.Parse(["----AppNotificationActivated:", "-Embedding"]);
        Assert.True(toast.Problems.Count == 0 && !toast.HasWork, "started by a notification click: nothing to complain about");
        Assert.False(LaunchCommand.Parse([]).HasWork, "nothing to do");

        var back = LaunchCommand.FromMessage(LaunchCommand.Parse(["/d", "https://files.invalid/a.zip", "/f", "n.zip", "/a"]).ToMessage());
        Assert.Equal(new AddSpec("https://files.invalid/a.zip", null, "n.zip"), back.Adds.Single());
        Assert.True(back.Later, "later survives the pipe");
    }

    [Test]
    public static void HostManifestsPointAtSwiftGet()
    {
        using var dir = new TempDir();
        var m = HostRegistration.WriteManifests(dir.Path, @"C:\Program Files\SwiftGet\SwiftGet.exe", ["abcdefghijklmnopabcdefghijklmnop"]);
        var chrome = JsonNode.Parse(File.ReadAllText(m.Chrome))!.AsObject();
        Assert.Equal("com.swiftget.host", chrome["name"]!.GetValue<string>());
        Assert.Equal("stdio", chrome["type"]!.GetValue<string>());
        Assert.Equal(@"C:\Program Files\SwiftGet\SwiftGet.exe", chrome["path"]!.GetValue<string>());
        var origins = chrome["allowed_origins"]!.AsArray().Select(o => o!.GetValue<string>()).ToList();
        Assert.Equal("chrome-extension://ohdibbdblaphekkpciofmpbkhkebkdkk/", origins[0]);
        Assert.Equal(2, origins.Count, "extra id added");
        var firefox = JsonNode.Parse(File.ReadAllText(m.Firefox))!.AsObject();
        Assert.Equal("swiftget@swiftget.app", firefox["allowed_extensions"]![0]!.GetValue<string>());
    }

    [Test]
    public static async Task PipeCarriesOneAnswerPerMessage()
    {
        var name = "SwiftGetTest-" + Guid.NewGuid().ToString("N")[..8];
        await using var server = new AppPipeServer(msg => Task.FromResult(new JsonObject
        {
            ["ok"] = true, ["echo"] = AppPipe.Str(msg, "text"),
        }), name);
        server.Start();
        var tasks = Enumerable.Range(0, 8).Select(i =>
            AppPipe.SendAsync(new JsonObject { ["text"] = "hello " + i }, TimeSpan.FromSeconds(5), name)).ToList();
        var answers = await Task.WhenAll(tasks);
        for (int i = 0; i < 8; i++) Assert.Equal("hello " + i, AppPipe.Str(answers[i], "echo"));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var none = await AppPipe.SendAsync(new JsonObject { ["type"] = "ping" }, TimeSpan.FromMilliseconds(400), "SwiftGetTest-nobody");
        Assert.True(none is null, "no server, no answer");
        Assert.True(sw.Elapsed.TotalSeconds < 0.2, $"answers at once when nothing runs ({sw.ElapsedMilliseconds} ms)");
        Assert.True(AppPipe.Exists(name), "running server is seen");
    }

    [Test]
    public static async Task NativeHostWhenSwiftGetIsNotRunning()
    {
        bool running = false;
        int starts = 0;
        var forwarded = new List<JsonObject>();
        Task<JsonObject?> Send(JsonObject m, TimeSpan _)
        {
            if (!running) return Task.FromResult<JsonObject?>(null);
            if (AppPipe.Str(m, "type") == "ping") return Task.FromResult<JsonObject?>(new JsonObject { ["ok"] = true, ["pid"] = 1 });
            forwarded.Add(m);
            return Task.FromResult<JsonObject?>(new JsonObject { ["ok"] = true });
        }
        var settings = new AppSettings { CaptureMinKB = 42 };
        var host = new NativeHost(Send, () => CaptureRules.From(settings), () => { starts++; running = true; return true; },
            TimeSpan.FromSeconds(3));

        var ping = await host.HandleAsync(new JsonObject { ["type"] = "ping" });
        Assert.True(AppPipe.IsOk(ping) && !AppPipe.Bool(ping, "running"), "host answers, app not running");
        var rules = await host.HandleAsync(new JsonObject { ["type"] = "rules" });
        Assert.Equal(42, rules["rules"]!["minSizeKB"]!.GetValue<int>(), "rules from settings.json");

        var caught = await host.HandleAsync(new JsonObject { ["type"] = "download", ["url"] = "https://files.invalid/a.zip" });
        Assert.False(AppPipe.IsOk(caught), "caught download goes back to the browser");
        Assert.Equal(0, starts, "not started for a caught download");

        var clicked = await host.HandleAsync(new JsonObject { ["type"] = "download", ["url"] = "https://files.invalid/a.zip", ["launch"] = true });
        Assert.True(AppPipe.IsOk(clicked), "context-menu click starts SwiftGet and hands over");
        Assert.Equal(1, starts, "started once");
        Assert.Equal("https://files.invalid/a.zip", AppPipe.Str(forwarded.Single(), "url"));

        var unknown = await host.HandleAsync(new JsonObject { ["type"] = "dance" });
        Assert.False(AppPipe.IsOk(unknown), "unknown type");

        // The stdio loop, as the browser uses it.
        var input = new MemoryStream();
        await NativeMessaging.WriteAsync(input, new JsonObject { ["type"] = "ping" });
        await NativeMessaging.WriteAsync(input, new JsonObject { ["type"] = "rules" });
        input.Position = 0;
        var output = new MemoryStream();
        await host.RunAsync(input, output);
        output.Position = 0;
        Assert.True(AppPipe.Bool(await NativeMessaging.ReadAsync(output), "running"), "now running");
        Assert.True((await NativeMessaging.ReadAsync(output))!["rules"] is JsonObject, "rules answer");
    }

    private sealed class Pump : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _task;
        public Pump(QueueDispatcher ui, DownloadManager mgr) => _task = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested) { ui.Drain(); mgr.Tick(); await Task.Delay(20); }
        });
        public async ValueTask DisposeAsync() { _stop.Cancel(); await _task; }
    }

    [Test]
    public static async Task BrowserDownloadReachesTheList()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs();
        var vm = new MainViewModel(mgr, ui, dialogs, new FakeShell());
        int shown = 0;
        vm.ShowRequested += () => shown++;
        var name = "SwiftGetTest-" + Guid.NewGuid().ToString("N")[..8];
        await using var server = new AppPipeServer(new IntegrationHandler(vm, mgr, ui).HandleAsync, name);
        server.Start();
        var host = new NativeHost((m, t) => AppPipe.SendAsync(m, t, name), () => CaptureRules.From(mgr.Settings), () => false);
        mgr.VideoTools = new Core.Engine.VideoTools(); // as on a PC without yt-dlp

        mgr.Settings.CaptureMinKB = 7;
        JsonObject ping, rules, answer;
        await using (new Pump(ui, mgr))
        {
            ping = await host.HandleAsync(new JsonObject { ["type"] = "ping" });
            rules = await host.HandleAsync(new JsonObject { ["type"] = "rules" });
            answer = await host.HandleAsync(new JsonObject
            {
                ["type"] = "download", ["url"] = srv.Url("/file/report.pdf?size=3000"), ["referrer"] = "https://site.org/page",
                ["cookies"] = "session=abc", ["filename"] = "Quarterly report.pdf", ["fileSize"] = 3000,
            });
            await Assert.Eventually(() => mgr.Items.Count == 1 && mgr.Items[0].IsFinished, "download finished");
        }
        Assert.True(AppPipe.Bool(ping, "running"), "running through the pipe");
        Assert.Equal(7, rules["rules"]!["minSizeKB"]!.GetValue<int>(), "live rules from the app");
        Assert.True(AppPipe.IsOk(answer), "accepted: " + answer.ToJsonString());
        var item = mgr.Items[0];
        Assert.Equal("Quarterly report.pdf", item.FileName, "browser's file name kept");
        Assert.Equal("session=abc", item.Cookies);
        Assert.Equal("https://site.org/page", item.Referrer);
        Assert.Equal("2.93 KB", dialogs.LastFileInfo!.SizeText, "size shown");
        Assert.Equal(0, shown, "only the dialog opens; the main window stays where it is");

        var video = await host.HandleAsync(new JsonObject { ["type"] = "video", ["url"] = "https://v.org/watch" });
        Assert.False(AppPipe.IsOk(video), "no yt-dlp, no video");
        Assert.False(rules["rules"]!["videoButton"]!.GetValue<bool>(), "no video button without yt-dlp");
    }

    [Test]
    public static async Task ClipboardLinksOpenTheDialog()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var dialogs = new FakeDialogs { FileInfo = _ => Task.FromResult<AddMode?>(null) };
        var shell = new FakeShell();
        var vm = new MainViewModel(mgr, new QueueDispatcher(), dialogs, shell);
        int shown = 0;
        vm.ShowRequested += () => shown++;

        vm.OnClipboardText("  https://files.invalid/files/tool.msi  ");
        Assert.Equal("https://files.invalid/files/tool.msi", dialogs.LastFileInfo?.Url, "dialog for a file link");
        Assert.Equal(0, shown, "the main window stays where it is");
        dialogs.LastFileInfo = null;
        vm.OnClipboardText("https://files.invalid/files/tool.msi");
        Assert.True(dialogs.LastFileInfo is null, "same text twice: once");
        vm.OnClipboardText("https://files.invalid/index.html");
        Assert.True(dialogs.LastFileInfo is null, "web page ignored");
        vm.OnClipboardText("some words https://files.invalid/a.zip");
        Assert.True(dialogs.LastFileInfo is null, "text with a link inside ignored");

        var item = mgr.Add(new AddRequest { Url = "https://files.invalid/known.zip", Mode = AddMode.Later });
        vm.OnClipboardText(item.Url);
        Assert.True(dialogs.LastFileInfo is null, "already in the list");

        vm.SetSelection([new DownloadRowViewModel(item)]);
        vm.CopyUrlCommand.Execute(null);
        vm.OnClipboardText(shell.Clipboard);
        Assert.True(dialogs.LastFileInfo is null, "our own Copy address is ignored");

        mgr.Settings.MonitorClipboard = false;
        vm.OnClipboardText("https://files.invalid/other.zip");
        Assert.True(dialogs.LastFileInfo is null, "monitoring switched off");
    }

    [Test]
    public static async Task SameLinkTwiceOpensOneDialog()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        int opened = 0;
        var answers = new Queue<TaskCompletionSource<AddMode?>>();
        var dialogs = new FakeDialogs();
        dialogs.FileInfo = _ => { opened++; var t = new TaskCompletionSource<AddMode?>(); answers.Enqueue(t); return t.Task; };
        var ui = new QueueDispatcher();
        var vm = new MainViewModel(mgr, ui, dialogs, new FakeShell());
        const string link = "https://files.invalid/Movies/Big%20Film.mkv";

        vm.OnClipboardText(link);                                                            // copied in the browser
        var fromBrowser = vm.AddFromBrowserAsync("https://FILES.invalid/Movies/Big Film.mkv", // and caught by the extension
            "https://files.invalid/Movies/", "session=1", null, -1, silent: false);
        dialogs.UrlAnswer = link;
        vm.AddUrlCommand.Execute(null);                                                      // and pasted into Add URL
        Assert.Equal(1, opened, "one dialog for one link");
        Assert.True(fromBrowser.IsCompleted, "the repeat does not wait for a dialog of its own");
        Assert.Equal("session=1", dialogs.LastFileInfo!.Cookies, "the browser's cookies are kept");

        var other = vm.AddAsync("https://files.invalid/Movies/Other.mkv", null);
        Assert.Equal(2, opened, "another link still gets its dialog");

        answers.Dequeue().SetResult(AddMode.Later);
        await Assert.Eventually(() => mgr.Items.Count == 1, "added once", 20, ui.Drain);
        answers.Dequeue().SetResult(null);
        await other;
        Assert.Equal(2, opened, "no dialog left over after the download was added");
        Assert.Equal("https://files.invalid/Movies/", mgr.Items[0].Referrer);

        // Once the dialog is gone, adding the link again on purpose asks again (with the "already in the list" note).
        for (int i = 0; i < 100 && opened == 2; i++) { ui.Drain(); var again = vm.AddAsync(link, null); await Task.Delay(50); }
        Assert.Equal(3, opened);
        Assert.True(dialogs.LastFileInfo!.HasDuplicate, "duplicate note");
        answers.Dequeue().SetResult(null);
        vm.OnClipboardText("https://files.invalid/Movies/Big%20Film.mkv ");
        vm.OnClipboardText("https://files.invalid/Movies/Big Film.mkv");
        Assert.Equal(3, opened, "a copied link that is already in the list opens nothing");
    }

    [Test]
    public static async Task CommandLineAddsDownloads()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var dialogs = new FakeDialogs { FileInfo = _ => Task.FromResult<AddMode?>(AddMode.Later) };
        var vm = new MainViewModel(mgr, new QueueDispatcher(), dialogs, new FakeShell());
        var target = Path.Combine(dir.Path, "Cmd");

        await vm.RunCommandAsync(LaunchCommand.Parse(["/d", "https://files.invalid/a.zip", "/p", target, "/f", "named.zip", "/a"]));
        var a = mgr.Items.Single();
        Assert.Equal(Path.Combine(target, "named.zip"), a.FullPath, "folder and name from /p and /f");
        Assert.Equal(DownloadStatus.Queued, a.Status, "/a waits in the queue");
        Assert.True(dialogs.LastFileInfo is null, "no dialog with /a");

        await vm.RunCommandAsync(LaunchCommand.Parse(["/d", "https://files.invalid/b.iso", "/p", target]));
        var info = dialogs.LastFileInfo!;
        Assert.Equal(Path.Combine(target, "b.iso"), info.SaveAs, "dialog uses the given folder");
        info.Category = Categories.Music;
        Assert.Equal(Path.Combine(target, "b.iso"), info.SaveAs, "category change keeps the given folder");
        Assert.Equal(2, mgr.Items.Count, "added from the dialog");

        bool shownForPlainStart = false;
        vm.ShowRequested += () => shownForPlainStart = true;
        await vm.RunCommandAsync(LaunchCommand.Parse([]));
        Assert.True(shownForPlainStart, "a second plain launch shows the window");
    }

    [Test]
    public static async Task NotificationsForQueueAndFailures()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs();
        var vm = new MainViewModel(mgr, ui, dialogs, new FakeShell());
        var toasts = new FakeNotifier();
        vm.Notifications = toasts;

        var queued = mgr.Add(new AddRequest { Url = srv.Url("/file/q.zip?size=2000"), Mode = AddMode.Later });
        mgr.StartQueue(DownloadQueue.MainId);
        var byHand = mgr.Add(new AddRequest { Url = srv.Url("/file/hand.zip?size=2000") });
        var broken = mgr.Add(new AddRequest { Url = srv.Url("/status/404") });
        await Assert.Eventually(() => queued.IsFinished && byHand.IsFinished && broken.Status == DownloadStatus.Error,
            "all done", 20, () => { mgr.Tick(); ui.Drain(); });
        await Task.Delay(100);
        ui.Drain();

        var titles = toasts.Shown.Select(t => t.Title + ": " + t.Text.Split('\n')[0]).ToList();
        Assert.True(titles.Contains("Download complete: q.zip"), "queue file → toast. Got: " + string.Join(" | ", titles));
        Assert.False(titles.Contains("Download complete: hand.zip"), "started by hand → complete window instead");
        Assert.True(dialogs.ProgressShown.Contains(byHand.Id), "complete window for the hand-started file");
        Assert.Equal(1, titles.Count(t => t.StartsWith("Download failed")), "one failure toast");
        Assert.True(titles.Any(t => t.StartsWith("Queue finished")), "queue finished toast");
        Assert.Equal(queued.FullPath, toasts.Shown.First(t => t.Text == "q.zip").Path, "toast knows the file");

        mgr.Settings.ShowNotifications = false;
        toasts.Shown.Clear();
        var quiet = mgr.Add(new AddRequest { Url = srv.Url("/status/410") });
        await Assert.Eventually(() => quiet.Status == DownloadStatus.Error, "failed", 10, () => { mgr.Tick(); ui.Drain(); });
        await Task.Delay(100);
        ui.Drain();
        Assert.Equal(0, toasts.Shown.Count, "notifications switched off");
    }

    [Test]
    public static void NewSettingsAreSaved()
    {
        using var dir = new TempDir();
        var store = new Store(dir.Path);
        var s = store.LoadSettings();
        Assert.True(s.CloseToTray && s.MonitorClipboard && s.ShowNotifications && s.CaptureEnabled, "defaults on");
        Assert.True(s.CaptureTypes.Contains("zip"), "default types");
        s.CaptureTypes = "zip 7z";
        s.CloseToTray = false;
        store.SaveSettings(s);
        var t = store.LoadSettings();
        Assert.Equal("zip 7z", t.CaptureTypes);
        Assert.False(t.CloseToTray, "close to tray off");
    }
}
