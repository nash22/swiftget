using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

public static class OpenDirectoryTests
{
    [Test]
    public static void SizesFromListingRows()
    {
        Assert.Equal(1258291L, DirectoryScanner.SizeFrom(" 2026-12-24 10:00   1.2M "));
        Assert.Equal(123456L, DirectoryScanner.SizeFrom("    24-Dec-2026 10:00          123456"));
        Assert.Equal(12345L, DirectoryScanner.SizeFrom("12/24/2026 10:00 AM 12345"));
        Assert.Equal(3758096384L, DirectoryScanner.SizeFrom("Dec 24 2026  3.5 GiB"));
        Assert.Equal(512L * 1024, DirectoryScanner.SizeFrom("512K"));
        Assert.Equal(-1L, DirectoryScanner.SizeFrom("2026-12-24 10:00  - "));
        Assert.True(DirectoryScanner.LooksLikeFolder("https://mirror.example/ubuntu/releases/"), "folder");
        Assert.False(DirectoryScanner.LooksLikeFolder("https://mirror.example/ubuntu/a.iso"), "file");
        Assert.False(DirectoryScanner.LooksLikeFolder("https://mirror.example/?page=2"), "page with a query");
    }

    [Test]
    public static void OnlyChildLinksAreTaken()
    {
        var page = new Uri("https://m.example/pub/linux/");
        const string html = """
            <a href="?C=N;O=D">Name</a> <a href="/pub/">Parent Directory</a> <a href="../">../</a>
            <a href="/">home</a> <a href="https://other.example/x.zip">mirror</a> <a href="#top">top</a>
            <a href="iso/">iso/</a> <a href="/pub/linux/kernel.tar.xz">kernel.tar.xz</a> 2026-12-24 10:00  140M
            <a href='notes%20v2.txt'>notes v2.txt</a> 24-Dec-2026 10:00 999
            <A HREF=plain.zip>plain.zip</A>
            """;
        var links = DirectoryScanner.ParseListing(html, page);
        Assert.Equal("iso/|kernel.tar.xz|notes%20v2.txt|plain.zip",
            string.Join("|", links.Select(l => l.Link.AbsolutePath["/pub/linux/".Length..])));
        Assert.Equal(140L * 1024 * 1024, links[1].Size);
        Assert.Equal(999L, links[2].Size);
    }

    private static async Task<(OpenDirectoryViewModel vm, DownloadManager mgr, TempDir dir)> Scan(string url, int depth = 3)
    {
        var (mgr, dir) = EngineTests.NewManager();
        mgr.FtpOptions = new FtpOptions();
        var vm = new OpenDirectoryViewModel(mgr, url) { Depth = depth };
        await vm.ScanAsync();
        return (vm, mgr, dir);
    }

    [Test]
    public static async Task ApacheListingWithSubFolders()
    {
        await using var srv = await TestServer.StartAsync();
        var (vm, mgr, dir) = await Scan(srv.Url("/listing/apache/"));
        using var _ = dir;
        await using var __ = mgr;
        Assert.Equal("Big Movie.mkv|docs/deep/x.zip|docs/readme.txt|docs/report.pdf|setup.exe",
            string.Join("|", vm.Files.Select(f => f.RelativePath)));
        Assert.True(vm.StatusText.StartsWith("Found 5 files in 3 folders"), vm.StatusText);
        Assert.Equal(Path.Combine(mgr.Settings.DownloadRoot, "apache"), vm.SaveFolder, "suggested folder");
        Assert.Equal("117.00 KB", vm.Files.Single(f => f.Name == "setup.exe").SizeText, "size from the listing");
        Assert.True(vm.SelectionText.StartsWith("5 of 5 files ticked"), vm.SelectionText);

        foreach (var t in vm.TypeFilters) t.On = t.Name == Categories.Video;
        Assert.Equal("Big Movie.mkv", vm.Files.Single().Name);
        foreach (var t in vm.TypeFilters) t.On = true;
        vm.Extensions = "pdf txt";
        Assert.Equal(2, vm.Files.Count, "extension filter");
        vm.Extensions = "";
        vm.NameFilter = "deep";
        Assert.Equal("docs/deep/x.zip", vm.Files.Single().RelativePath);
        vm.NameFilter = "";
        vm.Files.Single(f => f.Name == "setup.exe").Selected = false;
        Assert.True(vm.SelectionText.StartsWith("4 of 5"), vm.SelectionText);

        var items = vm.Commit(startNow: true);
        Assert.Equal(4, items.Count, "ticked files added");
        await Assert.Eventually(() => items.All(i => i.IsFinished), "all downloaded", 30, mgr.Tick);
        var root = vm.SaveFolder;
        Assert.Bytes(TestServer.Expected(20_000), File.ReadAllBytes(Path.Combine(root, "docs", "deep", "x.zip")));
        Assert.True(File.Exists(Path.Combine(root, "Big Movie.mkv")), "name with a space");
        Assert.False(File.Exists(Path.Combine(root, "setup.exe")), "unticked file not downloaded");
    }

    [Test]
    public static async Task NginxListingOnlyThisFolder()
    {
        await using var srv = await TestServer.StartAsync();
        var (vm, mgr, dir) = await Scan(srv.Url("/listing/nginx/"), depth: 0);
        using var _ = dir;
        await using var __ = mgr;
        Assert.Equal("Big Movie.mkv|setup.exe", string.Join("|", vm.Files.Select(f => f.RelativePath)));
        Assert.Equal("117.19 KB", vm.Files.Single(f => f.Name == "setup.exe").SizeText, "exact bytes from nginx");
        Assert.True(vm.StatusText.Contains("limit"), "says sub-folders were not followed: " + vm.StatusText);
        vm.KeepStructure = false;
        vm.SaveFolder = Path.Combine(dir.Path, "flat");
        var items = vm.Commit(startNow: false);
        Assert.True(items.All(i => i.Status == DownloadStatus.Queued && i.Directory == vm.SaveFolder), "queued in the chosen folder");
    }

    [Test]
    public static async Task FtpFolderToDownloads()
    {
        await using var ftp = await FtpTestServer.StartAsync();
        ftp.Put("pub/a.zip", TestServer.Expected(30_000));
        ftp.Put("pub/music/b.mp3", TestServer.Expected(40_000));
        var (vm, mgr, dir) = await Scan(ftp.Url("pub/"));
        using var _ = dir;
        await using var __ = mgr;
        Assert.Equal("a.zip|music/b.mp3", string.Join("|", vm.Files.Select(f => f.RelativePath)));
        Assert.Equal("39.06 KB", vm.Files[1].SizeText);
        var items = vm.Commit(startNow: true);
        await Assert.Eventually(() => items.All(i => i.IsFinished), "downloaded over FTP", 30, mgr.Tick);
        Assert.Bytes(TestServer.Expected(40_000), File.ReadAllBytes(Path.Combine(vm.SaveFolder, "music", "b.mp3")));
    }

    [Test]
    public static async Task AddUrlWithAFolderOpensTheFolderDialog()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var dialogs = new FakeDialogs
        {
            OpenDirectory = async vm =>
            {
                await Assert.Eventually(() => !vm.IsScanning && vm.Files.Count > 0, "scanned");
                return false;
            },
        };
        var main = new MainViewModel(mgr, new QueueDispatcher(), dialogs, new FakeShell());
        dialogs.UrlAnswer = srv.Url("/listing/nginx/docs/");
        await main.AddUrlCommand.ExecuteAsync();
        Assert.True(dialogs.LastFileInfo is null, "not the single-file dialog");
        Assert.Equal(3, mgr.Items.Count, "the folder's files were added");
        Assert.True(mgr.Items.All(i => i.Status == DownloadStatus.Queued), "Add to queue");
        Assert.Equal(3, main.Rows.Count, "rows shown");
    }
}
