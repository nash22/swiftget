using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

public static class VideoTests
{
    [Test]
    public static void ChoicesFromAVideoSitesFormats()
    {
        var json = JsonNode.Parse("""
            {"title":"How rockets work","duration":252,"extractor_key":"Youtube","webpage_url":"https://www.youtube.com/watch?v=abc",
             "formats":[
               {"format_id":"140","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":128,"filesize":4000000},
               {"format_id":"18","ext":"mp4","vcodec":"avc1","acodec":"mp4a","height":360,"tbr":600,"filesize":19000000},
               {"format_id":"135","ext":"mp4","vcodec":"avc1","acodec":"none","height":480,"tbr":900,"filesize":28000000},
               {"format_id":"136","ext":"mp4","vcodec":"avc1","acodec":"none","height":720,"tbr":1500,"filesize_approx":47000000},
               {"format_id":"137","ext":"mp4","vcodec":"avc1","acodec":"none","height":1080,"tbr":3000},
               {"format_id":"sb0","ext":"mhtml","vcodec":"none","acodec":"none"}
             ]}
            """)!.AsObject();
        var info = VideoProbe.FromJson(json, "https://youtu.be/abc", canMerge: true);
        Assert.Equal("How rockets work", info.Title);
        Assert.Equal("https://www.youtube.com/watch?v=abc", info.PageUrl);
        Assert.Equal("Best quality (1080p)|720p|480p|360p|Audio only", string.Join("|", info.Choices.Select(c => c.Label)));
        Assert.Equal("bv*[height<=720]+ba/b[height<=720]", info.Choices[1].Selector);
        Assert.Equal(3000L * 1000 / 8 * 252 + 4_000_000, info.Choices[0].Size, "size from bitrate × duration, plus audio");
        Assert.Equal(51_000_000L, info.Choices[1].Size, "approximate size plus audio");
        Assert.Equal(19_000_000L, info.Choices[3].Size, "360p already has audio");
        Assert.True(info.Choices[4].AudioOnly && info.Choices[4].Size == 4_000_000, "audio only");

        var single = VideoProbe.FromJson(json, "x", canMerge: false);
        Assert.Equal("b", single.Choices[0].Selector);
        Assert.Equal("b[height<=720]/b", single.Choices[1].Selector);
    }

    private static readonly Lazy<byte[]?> Clip = new(MakeClip);

    /// <summary>A 4-second test video made with ffmpeg (null when ffmpeg or yt-dlp is missing).</summary>
    private static byte[]? MakeClip()
    {
        var tools = VideoTools.Find();
        if (!tools.Available || tools.Ffmpeg is null) return null;
        var path = Path.Combine(Path.GetTempPath(), "swiftget-clip-" + Guid.NewGuid().ToString("N")[..6] + ".mp4");
        var psi = new ProcessStartInfo(tools.Ffmpeg)
        {
            RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false,
        };
        foreach (var a in new[] { "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=25", "-f", "lavfi",
                     "-i", "sine=frequency=440", "-t", "4", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", path })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit(60_000);
        if (!File.Exists(path)) return null;
        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        return bytes;
    }

    private static TestServer WithVideoPage(TestServer srv)
    {
        var clip = Clip.Value ?? throw new SkipException("yt-dlp and ffmpeg are not installed");
        srv.Static["clip.mp4"] = (clip, "video/mp4");
        srv.Static["page.html"] = (Encoding.UTF8.GetBytes(
            "<html><head><title>How rockets work</title></head><body><video src=\"clip.mp4\" controls></video></body></html>"), "text/html");
        return srv;
    }

    [Test]
    public static async Task VideoPageDownloadsWithYtDlp()
    {
        await using var srv = WithVideoPage(await TestServer.StartAsync());
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var vm = new AddVideoViewModel(mgr, srv.Url("/static/page.html"));
        await vm.LoadAsync();
        Assert.True(vm.Choices.Count >= 1, "choices: " + vm.StatusText);
        Assert.True(vm.Title.StartsWith("How rockets work"), vm.Title);
        Assert.Equal(Path.Combine(mgr.Settings.DownloadRoot, "Video"), vm.Folder);
        Assert.True(vm.FileName.EndsWith(".mp4") && vm.CanDownload, vm.FileName);
        vm.FileName = "Rocket test.mp4";

        var item = vm.Commit(AddMode.StartNow);
        Assert.Equal(DownloadKind.Video, item.Kind);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete, 60);
        Assert.Equal("Rocket test.mp4", item.FileName);
        Assert.Bytes(Clip.Value!, File.ReadAllBytes(item.FullPath));
        Assert.Equal((long)Clip.Value!.Length, item.TotalBytes);
    }

    [Test]
    public static async Task VideoStopAndResume()
    {
        await using var srv = WithVideoPage(await TestServer.StartAsync());
        srv.BytesPerSecond = 20_000;
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/static/page.html"), Kind = DownloadKind.Video, FileName = "clip.mp4", Category = Categories.Video });
        await Assert.Eventually(() => item.DownloadedBytes > 15_000, "progress from yt-dlp", 30, mgr.Tick);
        Assert.Equal(DownloadStatus.Downloading, item.Status);
        mgr.Stop(item.Id);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Stopped);
        Assert.True(Directory.GetFiles(item.Directory, "*.part").Length == 1, "yt-dlp's part file kept");
        srv.BytesPerSecond = 0;
        long before = srv.BytesSent;
        mgr.Resume(item.Id);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete, 60);
        Assert.Bytes(Clip.Value!, File.ReadAllBytes(item.FullPath));
        Assert.True(srv.BytesSent - before < Clip.Value!.Length, "continued, not restarted");
    }

    [Test]
    public static async Task VideoErrorsAreShown()
    {
        if (!VideoTools.Find().Available) throw new SkipException("yt-dlp is not installed");
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var vm = new AddVideoViewModel(mgr, srv.Url("/static/missing.html"));
        await vm.LoadAsync();
        Assert.Equal(0, vm.Choices.Count, "no choices");
        Assert.True(vm.StatusText.Contains("404"), vm.StatusText);
        Assert.False(vm.CanDownload, "cannot download");

        mgr.VideoTools = new VideoTools();
        var none = new AddVideoViewModel(mgr, srv.Url("/static/x.html"));
        Assert.True(none.StatusText.Contains("yt-dlp was not found"), none.StatusText);
    }

    [Test]
    public static async Task ExtensionVideoButtonOpensTheVideoDialog()
    {
        await using var srv = WithVideoPage(await TestServer.StartAsync());
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs
        {
            Video = async vm =>
            {
                await Assert.Eventually(() => !vm.IsLoading, "page read");
                vm.Choice = vm.Choices.Last();
                return AddMode.Later;
            },
        };
        var main = new MainViewModel(mgr, ui, dialogs, new FakeShell());
        var handler = new IntegrationHandler(main, mgr, ui);
        var rules = await RunWithUi(ui, handler.HandleAsync(new JsonObject { ["type"] = "rules" }));
        Assert.True(rules["rules"]!["videoButton"]!.GetValue<bool>(), "video button on when yt-dlp is there");
        var answer = await RunWithUi(ui, handler.HandleAsync(new JsonObject
        {
            ["type"] = "video", ["url"] = srv.Url("/static/page.html"), ["title"] = "How rockets work - Example",
        }));
        Assert.True(AppPipe.IsOk(answer), answer.ToJsonString());
        await Assert.Eventually(() => mgr.Items.Count == 1, "video added", 30, ui.Drain);
        var item = mgr.Items[0];
        Assert.Equal(DownloadKind.Video, item.Kind);
        Assert.Equal(DownloadStatus.Queued, item.Status);
        Assert.True(item.Description.StartsWith("How rockets work"), item.Description);
        ui.Drain();
        main.SelectedNode = main.Tree.First(n => n.Name == "Videos");
        Assert.Equal(1, main.Rows.Count, "shown under Videos");
    }

    private static async Task<JsonObject> RunWithUi(QueueDispatcher ui, Task<JsonObject> task)
    {
        while (!task.IsCompleted) { ui.Drain(); await Task.Delay(10); }
        return await task;
    }
}
