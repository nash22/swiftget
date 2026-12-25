using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SwiftGet.Core;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Core.Util;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

/// <summary>The parts of "Test all windows" that do not need Windows.</summary>
public static class WindowTestingTests
{
    [Test]
    public static void PngRoundTrip()
    {
        var px = new byte[5 * 3 * 4];
        new Random(4).NextBytes(px);
        var png = PngWriter.Encode(px, 5, 3);
        Assert.Equal("IHDR", Encoding.ASCII.GetString(png, 12, 4));
        Assert.Equal(5, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20)));
        int n = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        using var z = new ZLibStream(new MemoryStream(png, 41, n), CompressionMode.Decompress);
        using var raw = new MemoryStream();
        z.CopyTo(raw);
        var r = raw.ToArray();
        Assert.Equal(3 * 16, r.Length);
        for (int y = 0; y < 3; y++)
            for (int x = 0, red = 0; x < 5; x++)
            {
                red = (red + r[y * 16 + 1 + x * 3]) & 255;
                Assert.Equal((int)px[(y * 5 + x) * 4 + 2], red, $"red at {x},{y}");
            }
        // The standard check value of the empty end chunk.
        Assert.Equal(0xAE426082u, BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(png.Length - 4)), "CRC");
    }

    [Test]
    public static void BlankPictures()
    {
        var px = new byte[40 * 40 * 4];
        for (int i = 0; i < 40 * 10 * 4; i++) px[i] = (byte)i; // a title bar
        Assert.True(PngWriter.IsBlank(px, 40, 40, 10), "only a title bar");
        px[(20 * 40 + 20) * 4 + 1] = 9;
        Assert.False(PngWriter.IsBlank(px, 40, 40, 10), "something is drawn");
    }

    [Test]
    public static void LayoutProblems()
    {
        LayoutBox a = new("Box A", 10, 10, 100, 32), b = new("Box B", 110, 10, 60, 32);
        Assert.Equal(0, LayoutRules.Check([a, b], 200, 100).Count, "touching is fine");
        Assert.Equal("Box A and Box B overlap by 40 x 32", LayoutRules.Check([a, b with { X = 70 }], 200, 100).Single());
        Assert.True(LayoutRules.Check([b with { X = 150 }], 200, 100).Single().Contains("cut off"), "out of the window");
        Assert.Equal(0, LayoutRules.Check([b with { X = 150, Scrolls = true }], 200, 100).Count, "it can be scrolled to");
    }

    [Test]
    public static void RequestAndLog()
    {
        Assert.True(WindowTestRequest.Parse(["https://a.com/b.zip"]) is null, "normal start");
        using var dir = new TempDir();
        var r = WindowTestRequest.Parse(["--window-test", dir.Path, "dark", "7"])!;
        Assert.True(r.Dark && r.FirstStep == 7 && r.Folder == dir.Path, "all arguments");
        r.Log("PROBLEM", 7, "Options", "07 Options.png", "one\ttwo\r\nthree");
        Assert.Equal("PROBLEM\t7\tOptions\t07 Options.png\tone two | three\n", File.ReadAllText(Path.Combine(dir.Path, "steps.txt")));
        Assert.Equal("07 Options- Site logins.png", WindowTestRequest.PictureName(7, "Options: Site logins"));
    }

    [Test]
    public static async Task SampleDataFillsTheWindows()
    {
        using var dir = new TempDir();
        SampleData.Prepare(dir.Path, dark: true);
        var store = new Store(dir.Path);
        await using var mgr = new DownloadManager(store, store.LoadSettings(), new SampleSite()) { TorrentEngine = new SampleTorrents() };
        mgr.Load();
        SampleData.MakeBusy(mgr);
        Assert.Equal("Dark", mgr.Settings.Theme);
        Assert.Equal(2, mgr.Queues.Count, "queues");
        using var vm = new MainViewModel(mgr, new QueueDispatcher(), new FakeDialogs(), new FakeShell());
        Assert.Equal(9, vm.Rows.Count, "rows");
        foreach (var s in new[] { DownloadStatus.Downloading, DownloadStatus.Complete, DownloadStatus.Stopped, DownloadStatus.Retrying, DownloadStatus.Error })
            Assert.True(mgr.Items.Any(i => i.Status == s), "one is " + s);
        var busy = mgr.Items.First(i => i.IsActive);
        Assert.True(busy.Progress is > 0.3 and < 0.6, $"progress {busy.Progress}");
        var p = new ProgressViewModel(mgr, busy, new FakeShell());
        Assert.Equal(8, p.Connections.Count, "connections shown");

        var folder = new OpenDirectoryViewModel(mgr, SampleData.Site + "/pub/");
        await folder.ScanAsync();
        Assert.Equal(9, folder.Files.Count, "listing: " + folder.StatusText);
        Assert.True(folder.Files.Count(f => f.SizeText.Length > 0) >= 8, "with sizes");
        Assert.True(OpenDirectoryViewModel.ForLinks(mgr, SampleData.PageLinks, SampleData.Site).Files.Count >= 13, "page links");
        var torrent = new AddTorrentViewModel(mgr, "magnet:?xt=urn:btih:aa&dn=Open+Course");
        await torrent.LoadAsync();
        Assert.Equal(4, torrent.Files.Count, "torrent files");
        Assert.Equal(0, mgr.RunningCount, "nothing really runs");
    }
}
