using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

/// <summary>A torrent engine for tests: fixed metadata, a downloader that counts up, seeding on request.</summary>
public sealed class FakeTorrentEngine : ITorrentEngine
{
    public readonly List<(string Id, bool DeleteFiles)> Removed = new();
    public readonly string CacheFolder = Path.Combine(Path.GetTempPath(), "swiftget-fake-torrents");
    public Action<DownloadItem>? LastChanged;

    public async Task<TorrentMetadata> ReadAsync(string source, CancellationToken ct)
    {
        await Task.Delay(50, ct);
        if (source.Contains("broken")) throw new DownloadException("Not a valid torrent file", false);
        Directory.CreateDirectory(CacheFolder);
        var cached = Path.Combine(CacheFolder, "abc123.torrent");
        File.WriteAllText(cached, "d4:infod4:name3:abcee");
        return new TorrentMetadata("Big Buck Bunny", "abc123", 600_000,
        [
            new TorrentFileInfo(0, "Big Buck Bunny/movie.mp4", 500_000),
            new TorrentFileInfo(1, "Big Buck Bunny/poster.jpg", 60_000),
            new TorrentFileInfo(2, "Big Buck Bunny/subtitles.srt", 40_000),
        ], cached);
    }

    public IDownloader CreateDownloader(DownloadItem item, Action<DownloadItem> changed)
    {
        LastChanged = changed;
        return new Fake(item, changed);
    }

    public Task StopSeedingAsync(DownloadItem item)
    {
        item.Seeding = false;
        item.UploadSpeed = 0;
        LastChanged?.Invoke(item);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(DownloadItem item, bool deleteFiles) { Removed.Add((item.Id, deleteFiles)); return Task.CompletedTask; }
    public Task ApplyLimitsAsync(long downloadBps, long uploadBps) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Fake(DownloadItem item, Action<DownloadItem> changed) : IDownloader
    {
        public event Action<DownloadItem>? StatusChanged;

        public async Task RunAsync(CancellationToken ct)
        {
            item.Status = DownloadStatus.Downloading;
            StatusChanged?.Invoke(item);
            for (int i = 1; i <= 5; i++)
            {
                await Task.Delay(30, ct);
                lock (item.SyncRoot) item.DownloadedBytes = item.TotalBytes * i / 5;
            }
            item.Seeding = item.SeedRatio > 0;
            item.UploadSpeed = item.Seeding ? 2048 : 0;
            item.CompletedAt = DateTimeOffset.Now;
            item.Status = DownloadStatus.Complete;
            StatusChanged?.Invoke(item);
            changed(item);
        }
    }
}

public static class TorrentTests
{
    [Test]
    public static async Task ChangingTheLinkDropsTheOldFiles()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        mgr.TorrentEngine = new FakeTorrentEngine();
        var vm = new AddTorrentViewModel(mgr, "magnet:?xt=urn:btih:abc123&dn=The%20Big+Film&tr=x");
        Assert.Equal("The Big Film", vm.Name, "name from the link while peers are asked");
        await vm.LoadAsync();
        Assert.True(vm.CanDownload && vm.Files.Count > 0, "read: " + vm.StatusText);
        vm.Source = "magnet:?xt=urn:btih:def456&dn=Other";
        Assert.True(!vm.CanDownload && vm.Files.Count == 0, "the old torrent's files cannot be downloaded for the new link");
        Assert.Equal("Other", vm.Name);
        await vm.LoadAsync();
        Assert.True(vm.CanDownload, "read again");
    }

    [Test]
    public static async Task MagnetLinkToSeedingTorrent()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var engine = new FakeTorrentEngine();
        mgr.TorrentEngine = engine;
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs
        {
            UrlAnswer = "magnet:?xt=urn:btih:abc123&dn=Big+Buck+Bunny",
            Torrent = async vm =>
            {
                await Assert.Eventually(() => !vm.IsLoading && vm.Files.Count == 3, "files listed");
                Assert.Equal("3 of 3 files, 585.94 KB", vm.SelectionText);
                vm.Files[1].Selected = false;
                Assert.Equal("2 of 3 files, 527.34 KB", vm.SelectionText);
                return AddMode.StartNow;
            },
        };
        var main = new MainViewModel(mgr, ui, dialogs, new FakeShell());
        Assert.True(main.TorrentCommand.CanExecute(null), "Torrent button on with an engine");

        await main.AddUrlCommand.ExecuteAsync();
        Assert.True(dialogs.LastFileInfo is null && dialogs.LastTorrent is not null, "magnet opened Add torrent");
        var item = mgr.Items.Single();
        Assert.Equal(DownloadKind.Torrent, item.Kind);
        Assert.Equal("0|2", string.Join("|", item.TorrentFiles!));
        Assert.Equal(540_000L, item.TotalBytes, "size of the chosen files");
        Assert.True(item.Url.StartsWith("file://"), "the cached .torrent is used: " + item.Url);
        Assert.Equal(1.0, item.SeedRatio, "seed ratio from Options");
        Assert.Equal(Categories.Video, item.Category, "category of the biggest file");

        await Assert.Eventually(() => item.IsFinished, "torrent finished", 10, () => { mgr.Tick(); ui.Drain(); });
        await Task.Delay(50);
        ui.Drain();
        var row = main.Rows.Single();
        Assert.Equal("Seeding", row.StatusText);
        Assert.Equal("\u2191 2.00 KB/sec", row.RateText);
        Assert.Equal(Glyphs.Upload, row.QGlyph);
        main.SelectedNode = main.Tree.First(n => n.Name == "Torrents");
        Assert.Equal(1, main.Rows.Count, "shown under Torrents");

        main.SetSelection(main.Rows);
        Assert.True(main.StopCommand.CanExecute(null), "a seeding torrent can be stopped");
        main.StopCommand.Execute(null);
        ui.Drain();
        Assert.False(item.Seeding, "seeding stopped");
        Assert.Equal("Complete", main.Rows.Single().StatusText);

        dialogs.DeleteAnswer = true;
        await main.DeleteCommand.ExecuteAsync();
        Assert.Equal((item.Id, true), engine.Removed.Single());
    }

    [Test]
    public static async Task TorrentFileAndErrors()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        mgr.TorrentEngine = new FakeTorrentEngine();
        var vm = new AddTorrentViewModel(mgr, "/tmp/broken.torrent");
        await vm.LoadAsync();
        Assert.Equal("Not a valid torrent file", vm.StatusText);
        Assert.False(vm.CanDownload, "nothing to download");
        vm.Source = "/tmp/good.torrent";
        await vm.LoadAsync();
        vm.SeedRatio = 0;
        vm.SelectNoneCommand.Execute(null);
        Assert.False(vm.CanDownload, "no file ticked");
        vm.SelectAllCommand.Execute(null);
        var item = vm.Commit(AddMode.Later);
        Assert.True(item.TorrentFiles is null, "all files = no list");
        Assert.Equal(0.0, item.SeedRatio);
        Assert.Equal(DownloadStatus.Queued, item.Status);
        Assert.Equal("good.torrent", item.Description);

        Assert.True(AddTorrentViewModel.IsTorrentSource("https://example.org/dl/ubuntu.iso.torrent?x=1"), "torrent address");
        Assert.False(AddTorrentViewModel.IsTorrentSource("https://example.org/ubuntu.iso"), "ordinary file");
        var cmd = LaunchCommand.Parse(["magnet:?xt=urn:btih:abc", OperatingSystem.IsWindows() ? @"C:\Users\you\Downloads\a.torrent" : "/home/you/a.torrent"]);
        Assert.Equal(2, cmd.Adds.Count, "magnet and .torrent on the command line");
    }

    [Test]
    public static async Task WithoutTorrentSupport()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var dialogs = new FakeDialogs { UrlAnswer = "magnet:?xt=urn:btih:abc" };
        var main = new MainViewModel(mgr, new QueueDispatcher(), dialogs, new FakeShell());
        Assert.False(main.TorrentCommand.CanExecute(null), "Torrent button off");
        await main.AddUrlCommand.ExecuteAsync();
        Assert.True(dialogs.Messages.Single().Contains("not a valid"), "explains");
        var vm = new AddTorrentViewModel(mgr, "magnet:?xt=urn:btih:abc");
        Assert.True(vm.StatusText.Contains("not available"), vm.StatusText);
    }
}
