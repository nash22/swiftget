using System.Security.Cryptography;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Core.Util;

namespace SwiftGet.Tests;

public static class UnitTests
{
    [Test]
    public static void Formats()
    {
        Assert.Equal("6.10 GB", Format.Size(6_549_825_536));
        Assert.Equal("276.40 MB", Format.Size((long)(276.4 * 1024 * 1024)));
        Assert.Equal("512 Bytes", Format.Size(512));
        Assert.Equal("", Format.Size(-1));
        Assert.Equal("8.40 MB/sec", Format.Rate(8.4 * 1024 * 1024));
        Assert.Equal("310.00 KB/sec", Format.Rate(310 * 1024));
        Assert.Equal("7 min 12 sec", Format.TimeLeft(432));
        Assert.Equal("42 sec", Format.TimeLeft(41.2));
        Assert.Equal("1 hour 5 min", Format.TimeLeft(3900));
        Assert.Equal("", Format.TimeLeft(null));
        Assert.Equal("42.15%", Format.Percent(0.4215));
    }

    [Test]
    public static void FileNameRules()
    {
        Assert.Equal("a_b_c.txt", FileNames.Sanitize("a<b>c.txt"));
        Assert.Equal("_CON.txt", FileNames.Sanitize("CON.txt"));
        Assert.Equal("name", FileNames.Sanitize("name. . "));
        Assert.Equal("download", FileNames.Sanitize("  "));
        Assert.Equal("ubuntu 24.iso", FileNames.FromUrl(new Uri("https://x.org/a/ubuntu%2024.iso?x=1")));
        Assert.Equal(null, FileNames.FromUrl(new Uri("https://x.org/")));
        var taken = new HashSet<string> { Path.Combine("d", "f.zip"), Path.Combine("d", "f (2).zip") };
        Assert.Equal("f (3).zip", FileNames.Unique("d", "f.zip", taken.Contains));
    }

    [Test]
    public static void CategoryDetection()
    {
        Assert.Equal(Categories.Programs, Categories.Detect("ubuntu-24.04-desktop-amd64.iso"));
        Assert.Equal(Categories.Compressed, Categories.Detect("data.tar.xz"));
        Assert.Equal(Categories.Video, Categories.Detect("How rockets work.MP4"));
        Assert.Equal(Categories.Music, Categories.Detect("podcast.mp3"));
        Assert.Equal(Categories.Documents, Categories.Detect("annual-report.pdf"));
        Assert.Equal(Categories.General, Categories.Detect("noext"));
        var s = new AppSettings { DownloadRoot = "/dl" };
        Assert.Equal(Path.Combine("/dl", "Programs"), s.FolderFor(Categories.Programs));
        Assert.Equal("/dl", s.FolderFor(Categories.General));
        s.CategoryFolders[Categories.Programs] = "/apps";
        Assert.Equal("/apps", s.FolderFor(Categories.Programs));
    }

    [Test]
    public static void ChecksumParsing()
    {
        Assert.Equal(HashAlgorithmName.SHA256, Checksum.Parse("SHA-256: " + new string('a', 64)).Algorithm);
        Assert.Equal(HashAlgorithmName.MD5, Checksum.Parse(new string('B', 32)).Algorithm);
        Assert.Equal(new string('b', 32), Checksum.Parse(new string('B', 32)).Hex);
        Assert.Throws<FormatException>(() => Checksum.Parse("xyz"));
        Assert.Throws<FormatException>(() => Checksum.Parse("crc:1234"));
    }

    [Test]
    public static async Task LimiterKeepsTheRate()
    {
        var l = new SpeedLimiter { Rate = 200_000 };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 40; i++) await l.ConsumeAsync(10_000, default); // 400 kB at 200 kB/s
        var s = sw.Elapsed.TotalSeconds;
        Assert.True(s > 1.3 && s < 3.0, $"400 kB at 200 kB/s took {s:0.00} s");
        l.Rate = 0;
        Assert.Equal(TimeSpan.Zero, l.Reserve(1_000_000), "unlimited");
    }

    [Test]
    public static void StealingSplitsTheBiggestPart()
    {
        var item = new DownloadItem { Resumable = true, TotalBytes = 8 << 20 };
        item.Segments.Add(new Segment { Start = 0, End = (8 << 20) - 1, Position = 1 << 20, Claimed = true });
        var dl = new SegmentedDownloader(new HttpSource(new HttpClient(), item), item, new DownloadOptions { MinSegmentSize = 1 << 20 }, []);
        var taken = dl.Claim();
        Assert.True(taken is not null, "a part was taken");
        Assert.Equal(2, item.Segments.Count, "parts");
        Assert.Equal(item.Segments[0].End + 1, taken!.Start, "new part starts right after the shortened one");
        Assert.Equal((8L << 20) - 1, taken.End, "new part ends where the old one did");
        Assert.Equal((1L << 20) + (7L << 20) / 2, taken.Start, "split in the middle of what was left");
        // Parts smaller than twice the minimum are not split again.
        item.Segments.Clear();
        item.Segments.Add(new Segment { Start = 0, End = (3 << 19) - 1, Position = 0, Claimed = true });
        Assert.True(dl.Claim() is null, "no split of a 1.5 MiB part");
    }
}

public static class EngineTests
{
    internal static (DownloadManager mgr, TempDir dir) NewManager(int connections = 4, int maxConcurrent = 3, HttpMessageHandler? handler = null)
    {
        var dir = new TempDir();
        var store = new Store(Path.Combine(dir.Path, "data"));
        Directory.CreateDirectory(store.DataDir);
        var settings = new AppSettings
        {
            DownloadRoot = Path.Combine(dir.Path, "dl"),
            ConnectionsPerDownload = connections,
            MaxConcurrentDownloads = maxConcurrent,
        };
        var mgr = new DownloadManager(store, settings, handler)
        {
            BaseOptions = new DownloadOptions
            {
                MinSegmentSize = 128 * 1024,
                ReadTimeout = TimeSpan.FromSeconds(5),
                ConnectionRetryDelay = TimeSpan.FromMilliseconds(50),
            },
            RetryDelay = _ => TimeSpan.FromMilliseconds(100),
        };
        mgr.Load();
        return (mgr, dir);
    }

    internal static async Task WaitFor(DownloadManager mgr, DownloadItem item, DownloadStatus status, double seconds = 30)
        => await Assert.Eventually(() => item.Status == status, $"{item.FileName} to be {status} (is {item.Status}: {item.Error})", seconds, mgr.Tick);

    [Test]
    public static async Task ProbeReadsSizeNameAndErrors()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;

        var p = await mgr.ProbeAsync(srv.Url("/file/setup-x64.exe?size=5000"));
        Assert.Equal(5000L, p.TotalBytes);
        Assert.True(p.Resumable, "resumable");
        Assert.Equal("setup-x64.exe", p.FileName);

        p = await mgr.ProbeAsync(srv.Url("/norange/a.bin?size=777"));
        Assert.False(p.Resumable, "norange resumable");
        Assert.Equal(777L, p.TotalBytes);

        p = await mgr.ProbeAsync(srv.Url("/disposition?size=10&name=" + Uri.EscapeDataString("Résumé 2026.pdf")));
        Assert.Equal("Résumé 2026.pdf", p.FileName);

        var e = await Assert.ThrowsAsync<DownloadException>(() => mgr.ProbeAsync(srv.Url("/status/404")));
        Assert.False(e.Transient, "404 transient");
        e = await Assert.ThrowsAsync<DownloadException>(() => mgr.ProbeAsync(srv.Url("/status/503")));
        Assert.True(e.Transient, "503 transient");
        e = await Assert.ThrowsAsync<DownloadException>(() => mgr.ProbeAsync("http://127.0.0.1:1/x"));
        Assert.True(e.Transient, "refused connection is transient");
    }

    [Test]
    public static async Task SegmentedDownloadIsExact()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager(connections: 6);
        using var _ = dir;
        await using var __ = mgr;
        const int size = 3 * 1024 * 1024 + 12345;
        var item = mgr.Add(new AddRequest { Url = srv.Url($"/file/big.dat?size={size}") });
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Equal("big.dat", item.FileName);
        Assert.Equal(Path.Combine(dir.Path, "dl"), item.Directory, "General files go to the root folder");
        Assert.Bytes(TestServer.Expected(size), File.ReadAllBytes(item.FullPath));
        Assert.False(File.Exists(item.PartPath), "part file removed");
        Assert.True(srv.Ranges.Count(r => r != "bytes=0-0") >= 6, $"used several connections ({srv.Ranges.Count})");
    }

    [Test]
    public static async Task ServerWithoutRangesUsesOneConnection()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/norange/album.zip?size=900000") });
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.False(item.Resumable, "resumable");
        Assert.Equal(Categories.Compressed, item.Category);
        Assert.True(item.Directory.EndsWith("Compressed"), "category folder");
        Assert.Bytes(TestServer.Expected(900000), File.ReadAllBytes(item.FullPath));
    }

    [Test]
    public static async Task UnknownSizeDownload()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/unknown/stream.txt?size=300001") });
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Equal(300001L, item.TotalBytes);
        Assert.Bytes(TestServer.Expected(300001), File.ReadAllBytes(item.FullPath));
    }

    [Test]
    public static async Task StopAndResumeContinues()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 400_000;
        var (mgr, dir) = NewManager(connections: 4);
        using var _ = dir;
        await using var __ = mgr;
        const int size = 2 * 1024 * 1024;
        var item = mgr.Add(new AddRequest { Url = srv.Url($"/file/data.tar.xz?size={size}") });
        await Assert.Eventually(() => item.DownloadedBytes > 500_000, "some progress", 20, mgr.Tick);
        mgr.Stop(item.Id);
        await WaitFor(mgr, item, DownloadStatus.Stopped);
        var done = item.DownloadedBytes;
        Assert.True(File.Exists(item.PartPath), "part file kept");
        Assert.True(item.Segments.Count >= 4, "parts kept");

        // Save and load in a fresh manager, as after closing the app.
        mgr.Save();
        var mgr2 = new DownloadManager(mgr.Store, mgr.Settings) { BaseOptions = mgr.BaseOptions };
        await using var ___ = mgr2;
        mgr2.Load();
        var again = mgr2.Get(item.Id)!;
        var saved = again.Segments.Select(g => (g.Start, g.Position)).ToList();
        Assert.Equal(DownloadStatus.Stopped, again.Status);
        Assert.Equal(done, again.DownloadedBytes, "progress restored");

        srv.BytesPerSecond = 0;
        srv.Ranges.Clear();
        mgr2.Resume(again.Id);
        await WaitFor(mgr2, again, DownloadStatus.Complete);
        Assert.Bytes(TestServer.Expected(size), File.ReadAllBytes(again.FullPath));
        // Nothing already on disk was asked for again: every request starts in a part that was still missing.
        var had = saved.Select(g => (g.Start, g.Position)).ToList();
        foreach (var r in srv.Ranges.Where(r => r != "bytes=0-0"))
        {
            long from = long.Parse(r[6..].Split('-')[0]);
            Assert.False(had.Any(h => from >= h.Start && from < h.Position), $"request {r} re-fetches downloaded bytes");
        }
        Assert.True(srv.Ranges.Count(r => r != "bytes=0-0") >= 1, "resumed with range requests");
    }

    [Test]
    public static async Task DroppedConnectionsAreRetried()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager(connections: 3);
        using var _ = dir;
        await using var __ = mgr;
        const int size = 1_500_000;
        var item = mgr.Add(new AddRequest { Url = srv.Url($"/flaky/setup.exe?size={size}&drops=4") });
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Bytes(TestServer.Expected(size), File.ReadAllBytes(item.FullPath));
    }

    [Test]
    public static async Task ServerErrorsAreRetriedLater()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/fail-then-ok/report.pdf?size=50000&fails=2") });
        await Assert.Eventually(() => item.Status == DownloadStatus.Retrying, "retrying after a 503", 20, mgr.Tick);
        Assert.True(item.Error!.Contains("503"), "error says 503: " + item.Error);
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Bytes(TestServer.Expected(50000), File.ReadAllBytes(item.FullPath));
    }

    [Test]
    public static async Task NotFoundIsAnErrorWithoutRetry()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/status/404") });
        await WaitFor(mgr, item, DownloadStatus.Error);
        Assert.True(item.Error!.Contains("404"), item.Error);
        Assert.Equal(1, srv.Hits["/status/404"], "requests");
    }

    [Test]
    public static async Task ChecksumIsVerified()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var good = Convert.ToHexStringLower(SHA256.HashData(TestServer.Expected(70000)));
        var ok = mgr.Add(new AddRequest { Url = srv.Url("/file/ok.bin?size=70000"), Checksum = "sha256:" + good });
        var bad = mgr.Add(new AddRequest { Url = srv.Url("/file/bad.bin?size=70000"), Checksum = new string('0', 64) });
        await WaitFor(mgr, ok, DownloadStatus.Complete);
        await WaitFor(mgr, bad, DownloadStatus.Error);
        Assert.True(bad.Error!.Contains("Checksum"), bad.Error);
    }

    [Test]
    public static async Task ChangedFileStartsOver()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 300_000;
        var (mgr, dir) = NewManager(connections: 2);
        using var _ = dir;
        await using var __ = mgr;
        const int size = 1_000_000;
        var item = mgr.Add(new AddRequest { Url = srv.Url($"/etag/doc.pdf?size={size}") });
        await Assert.Eventually(() => item.DownloadedBytes > 200_000, "some progress", 20, mgr.Tick);
        mgr.Stop(item.Id);
        await WaitFor(mgr, item, DownloadStatus.Stopped);
        srv.ChangeEtag();
        srv.BytesPerSecond = 0;
        long before = srv.BytesSent;
        mgr.Resume(item.Id);
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.True(srv.BytesSent - before >= size, "downloaded the whole (new) file again");
        Assert.Bytes(TestServer.Expected(size), File.ReadAllBytes(item.FullPath));
    }

    [Test]
    public static async Task ExistingFileGetsANewName()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var folder = Path.Combine(dir.Path, "dl", "Documents");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notes.pdf"), "mine");
        var item = mgr.Add(new AddRequest { Url = srv.Url("/file/notes.pdf?size=1000") });
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Equal("notes (2).pdf", item.FileName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "notes.pdf")), "the user's file is untouched");
    }

    [Test]
    public static async Task SpeedLimitApplies()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = NewManager(connections: 4);
        using var _ = dir;
        await using var __ = mgr;
        mgr.Settings.SpeedLimiterEnabled = true;
        mgr.Settings.SpeedLimitKBps = 300;
        mgr.ApplySettings();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var item = mgr.Add(new AddRequest { Url = srv.Url("/file/slow.bin?size=600000") });
        await WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.True(sw.Elapsed.TotalSeconds > 1.4, $"600 KB at 300 KB/s took {sw.Elapsed.TotalSeconds:0.0} s");
    }
}

public static class ManagerTests
{
    [Test]
    public static async Task OnlyMaxConcurrentRunAtOnce()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 500_000;
        var (mgr, dir) = EngineTests.NewManager(connections: 2, maxConcurrent: 1);
        using var _ = dir;
        await using var __ = mgr;
        var items = Enumerable.Range(1, 3).Select(i => mgr.Add(new AddRequest { Url = srv.Url($"/file/f{i}.bin?size=200000") })).ToList();
        int maxSeen = 0;
        await Assert.Eventually(() =>
        {
            maxSeen = Math.Max(maxSeen, mgr.RunningCount);
            return items.All(i => i.Status == DownloadStatus.Complete);
        }, "all complete", 30, mgr.Tick);
        Assert.Equal(1, maxSeen, "running at once");
    }

    [Test]
    public static async Task QueueRunsLaterFilesAndFinishes()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var night = mgr.AddQueue("Night downloads");
        var a = mgr.Add(new AddRequest { Url = srv.Url("/file/a.zip?size=100000"), Mode = AddMode.Later, QueueId = night.Id });
        var b = mgr.Add(new AddRequest { Url = srv.Url("/file/b.zip?size=100000"), Mode = AddMode.Later, QueueId = night.Id });
        await Task.Delay(300);
        mgr.Tick();
        Assert.Equal(DownloadStatus.Queued, a.Status, "waits for the queue");
        Assert.Equal(0, mgr.RunningCount, "running");

        DownloadQueue? finished = null;
        mgr.QueueFinished += q => finished = q;
        mgr.StartQueue(night.Id);
        await EngineTests.WaitFor(mgr, a, DownloadStatus.Complete);
        await EngineTests.WaitFor(mgr, b, DownloadStatus.Complete);
        await Assert.Eventually(() => finished is not null, "queue finished event", 5, mgr.Tick);
        Assert.False(night.Running, "queue stops when empty");
    }

    [Test]
    public static async Task StopQueueStopsItsFiles()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 100_000;
        var (mgr, dir) = EngineTests.NewManager(maxConcurrent: 1);
        using var _ = dir;
        await using var __ = mgr;
        var a = mgr.Add(new AddRequest { Url = srv.Url("/file/a.bin?size=2000000"), Mode = AddMode.Later });
        var b = mgr.Add(new AddRequest { Url = srv.Url("/file/b.bin?size=2000000"), Mode = AddMode.Later });
        mgr.StartQueue(DownloadQueue.MainId);
        await Assert.Eventually(() => a.Status == DownloadStatus.Downloading, "a running", 10, mgr.Tick);
        Assert.Equal(DownloadStatus.Queued, b.Status, "b waits for a slot");
        mgr.StopQueue(DownloadQueue.MainId);
        await EngineTests.WaitFor(mgr, a, DownloadStatus.Stopped);
        Assert.Equal(DownloadStatus.Stopped, b.Status, "b stopped");
    }

    [Test]
    public static async Task ScheduleStartsTheQueue()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var q = mgr.AddQueue("Night");
        var now = DateTime.Now.TimeOfDay;
        q.ScheduleEnabled = true;
        q.StartAt = new TimeSpan(now.Hours, now.Minutes, 0);
        var item = mgr.Add(new AddRequest { Url = srv.Url("/file/sched.bin?size=10000"), Mode = AddMode.Later, QueueId = q.Id });
        mgr.Tick();
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        // It fires once per day, not on every tick within the minute.
        mgr.Tick();
        Assert.False(q.Running, "not started twice");
    }

    [Test]
    public static async Task DeleteRemovesPartsAndOptionallyFiles()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 200_000;
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var running = mgr.Add(new AddRequest { Url = srv.Url("/file/run.bin?size=3000000") });
        await Assert.Eventually(() => File.Exists(running.PartPath), "part file exists", 10, mgr.Tick);
        srv.BytesPerSecond = 0;
        var done = mgr.Add(new AddRequest { Url = srv.Url("/file/done.bin?size=1000") });
        await EngineTests.WaitFor(mgr, done, DownloadStatus.Complete);

        await mgr.DeleteAsync([running.Id], deleteFiles: false);
        Assert.False(File.Exists(running.PartPath), "part deleted");
        await mgr.DeleteCompletedAsync();
        Assert.True(File.Exists(done.FullPath), "finished file kept");
        Assert.Equal(0, mgr.Items.Count, "list empty");
    }

    [Test]
    public static async Task RedownloadStartsAgain()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/file/again.bin?size=100000"), FileName = "again.bin" });
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        File.Delete(item.FullPath);
        await mgr.RedownloadAsync(item.Id);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Equal("again.bin", item.FileName);
        Assert.True(File.Exists(item.FullPath), "file is back");
    }

    [Test]
    public static void BrokenListFileIsKeptAsideAndReplaced()
    {
        using var dir = new TempDir();
        var store = new Store(dir.Path);
        File.WriteAllText(store.DownloadsPath, "{ not json");
        var list = store.LoadDownloads();
        Assert.Equal(0, list.Items.Count, "empty list");
        Assert.True(File.Exists(store.DownloadsPath + ".bad"), "copy kept");
    }

    [Test]
    public static async Task InvalidUrlsAreRejected()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        Assert.Throws<ArgumentException>(() => mgr.Add(new AddRequest { Url = "ftp//nope" }));
        Assert.Throws<ArgumentException>(() => mgr.Add(new AddRequest { Url = "file:///etc/passwd" }));
    }
}
