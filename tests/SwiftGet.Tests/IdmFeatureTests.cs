using System.Text.Json.Nodes;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

/// <summary>The features SwiftGet had to catch up on: File Info downloads, Properties, logins, batches, link lists, queue ends, columns, search.</summary>
public static class IdmFeatureTests
{
    private static byte[] Read(DownloadItem i) => File.ReadAllBytes(i.FullPath);

    // ---------------------------------------------------------------- downloading behind File Info

    [Test]
    public static async Task DownloadsWhileFileInfoIsOpenAndMovesToTheChosenPlace()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 400_000;
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        int added = 0;
        mgr.ItemAdded += _ => added++;

        var vm = new AddDownloadViewModel(mgr, srv.Url("/file/big.zip?size=1500000"));
        await vm.ProbeAsync();
        var p = vm.Preview!;
        Assert.True(p is not null, "started behind the window: " + vm.InfoText);
        await Assert.Eventually(() => p!.DownloadedBytes > 100_000, "bytes arrive before OK", 20, mgr.Tick);
        Assert.Equal(0, mgr.Items.Count, "not in the list yet");
        Assert.Equal(0, added, "and not announced");
        mgr.Save();
        Assert.Equal(0, mgr.Store.LoadDownloads().Items.Count, "nor saved");

        var target = Path.Combine(dir.Path, "other folder", "renamed.zip");
        vm.ChooseSaveAs(target);
        vm.Description = "moved";
        long before = p!.DownloadedBytes;
        var item = await vm.CommitAsync(AddMode.StartNow);
        Assert.Equal(p.Id, item.Id, "the same download goes on");
        Assert.Equal(target, item.FullPath);
        Assert.Equal(1, added, "announced once");
        Assert.True(item.DownloadedBytes >= before, "kept what it had");
        srv.BytesPerSecond = 0;
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Bytes(TestServer.Expected(1500000), Read(item));
        Assert.Equal(0, Directory.GetFiles(Path.Combine(dir.Path, "dl"), "*", SearchOption.AllDirectories).Length, "nothing left at the first place");
    }

    [Test]
    public static async Task CancellingFileInfoLeavesNothing()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        int completed = 0;
        mgr.DownloadCompleted += (_, _) => completed++;

        // Even when it had already finished.
        var vm = new AddDownloadViewModel(mgr, srv.Url("/file/small.zip?size=5000"));
        await vm.ProbeAsync();
        await EngineTests.WaitFor(mgr, vm.Preview!, DownloadStatus.Complete);
        await Assert.Eventually(() => vm.Preview!.FinishedHidden, "noted as finished", 10);
        Assert.Equal(0, completed, "no 'Download complete' for something nobody asked for");
        await vm.DiscardAsync();
        Assert.Equal(0, Directory.GetFiles(Path.Combine(dir.Path, "dl"), "*", SearchOption.AllDirectories).Length, "files gone");

        // Finished while the window was open, then OK: complete is announced now, once.
        vm = new AddDownloadViewModel(mgr, srv.Url("/file/small2.zip?size=5000"));
        await vm.ProbeAsync();
        await EngineTests.WaitFor(mgr, vm.Preview!, DownloadStatus.Complete);
        await Assert.Eventually(() => vm.Preview!.FinishedHidden, "noted as finished", 10);
        vm.ChooseSaveAs(Path.Combine(dir.Path, "x", "final.zip"));
        var item = await vm.CommitAsync(AddMode.StartNow);
        Assert.Equal(1, completed);
        Assert.Bytes(TestServer.Expected(5000), File.ReadAllBytes(Path.Combine(dir.Path, "x", "final.zip")));

        // Web pages and files already in the list are not fetched ahead; nor anything when switched off.
        srv.Static["login"] = ("<html>login</html>"u8.ToArray(), "text/html");
        vm = new AddDownloadViewModel(mgr, srv.Url("/static/login"));
        await vm.ProbeAsync();
        Assert.True(vm.Preview is null, "a login page is not a file");
        vm = new AddDownloadViewModel(mgr, item.Url);
        await vm.ProbeAsync();
        Assert.True(vm.HasDuplicate && vm.Preview is null, "already in the list");
        mgr.Settings.DownloadWhileInfo = false;
        vm = new AddDownloadViewModel(mgr, srv.Url("/file/off.zip?size=10"));
        await vm.ProbeAsync();
        Assert.True(vm.Preview is null, "switched off in Options");
    }

    [Test]
    public static async Task DownloadLaterKeepsWhatItHasAndWaits()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 300_000;
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var vm = new AddDownloadViewModel(mgr, srv.Url("/file/later.zip?size=2000000"));
        await vm.ProbeAsync();
        await Assert.Eventually(() => vm.Preview!.DownloadedBytes > 100_000, "some bytes", 20, mgr.Tick);
        var item = await vm.CommitAsync(AddMode.Later);
        Assert.Equal(DownloadStatus.Queued, item.Status, "waits in its queue");
        Assert.Equal(0, mgr.RunningCount, "not running");
        Assert.True(item.DownloadedBytes > 100_000, "keeps its bytes");
        srv.BytesPerSecond = 0;
        mgr.StartQueue(DownloadQueue.MainId);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Bytes(TestServer.Expected(2000000), Read(item));

        // Editing the address makes it another file.
        vm = new AddDownloadViewModel(mgr, srv.Url("/file/one.zip?size=9000"));
        await vm.ProbeAsync();
        var first = vm.Preview!;
        vm.Url = srv.Url("/file/two.zip?size=7000");
        item = await vm.CommitAsync(AddMode.StartNow);
        Assert.True(item.Id != first.Id && mgr.Get(first.Id) is null, "the first one is gone");
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Equal(7000L, new FileInfo(item.FullPath).Length);
    }

    [Test]
    public static async Task ClosingTheAppDropsHiddenDownloads()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 200_000;
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        var vm = new AddDownloadViewModel(mgr, srv.Url("/file/open.zip?size=2000000"));
        await vm.ProbeAsync();
        await Assert.Eventually(() => vm.Preview!.DownloadedBytes > 0, "running", 20, mgr.Tick);
        await mgr.DisposeAsync();
        Assert.Equal(0, Directory.GetFiles(Path.Combine(dir.Path, "dl"), "*", SearchOption.AllDirectories).Length, "no .sgpart left behind");
    }

    // ---------------------------------------------------------------- Properties

    [Test]
    public static async Task PropertiesRefreshesAnExpiredLinkAndMovesFiles()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 300_000;
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = srv.Url("/file/movie.mkv?size=2000000&token=old") });
        await Assert.Eventually(() => item.DownloadedBytes > 200_000, "under way", 20, mgr.Tick);

        var vm = new PropertiesViewModel(mgr, new DownloadRowViewModel(item));
        // Same file, other link and another ETag: the size matches, so it goes on from where it was.
        vm.Url = srv.Url("/etag/movie.mkv?size=2000000&token=new");
        vm.SaveAs = Path.Combine(dir.Path, "films", "Movie (1).mkv");
        long had = item.DownloadedBytes;
        Assert.True(await vm.SaveAsync() is null, "saved");
        Assert.True(item.Url.Contains("token=new"), item.Url);
        await Assert.Eventually(() => item.Status == DownloadStatus.Downloading, "running again by itself", 20, mgr.Tick);
        Assert.True(item.DownloadedBytes >= had, "progress kept with the new link");
        srv.BytesPerSecond = 0;
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Equal(Path.Combine(dir.Path, "films", "Movie (1).mkv"), item.FullPath);
        Assert.Bytes(TestServer.Expected(2000000), Read(item));

        // A finished file moves too, and never over another one.
        Directory.CreateDirectory(Path.Combine(dir.Path, "done"));
        File.WriteAllText(Path.Combine(dir.Path, "done", "a.mkv"), "someone else's");
        vm = new PropertiesViewModel(mgr, new DownloadRowViewModel(item)) { SaveAs = Path.Combine(dir.Path, "done", "a.mkv") };
        Assert.True(await vm.SaveAsync() is null, "moved");
        Assert.Equal("someone else's", File.ReadAllText(Path.Combine(dir.Path, "done", "a.mkv")), "other file untouched");
        Assert.True(File.Exists(item.FullPath) && item.FileName != "a.mkv", "own file beside it: " + item.FileName);
        Assert.False(File.Exists(Path.Combine(dir.Path, "films", "Movie (1).mkv")), "old place empty");

        // A folder that cannot be made: told, and nothing changed.
        File.WriteAllText(dir.File("blocked"), "a file, not a folder");
        var place = item.FullPath;
        vm = new PropertiesViewModel(mgr, new DownloadRowViewModel(item)) { SaveAs = Path.Combine(dir.File("blocked"), "b.mkv"), Description = "x" };
        Assert.True(await vm.SaveAsync() is { Length: > 0 }, "problem reported");
        Assert.Equal(place, item.FullPath);
        Assert.True(File.Exists(place), "file still there");
        vm.Url = "nonsense";
        Assert.False(vm.CanSave, "OK is off for a bad address");
    }

    // ---------------------------------------------------------------- logins

    [Test]
    public static async Task LoginsPerDownloadAndPerSite()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var login = new Login("bob", "s3cret:pw");

        var none = mgr.Add(new AddRequest { Url = srv.Url("/auth/none.bin?size=4000") });
        await EngineTests.WaitFor(mgr, none, DownloadStatus.Error);
        Assert.True(none.Error!.Contains("401"), none.Error);

        // Properties: enter the login, resume.
        var vm = new PropertiesViewModel(mgr, new DownloadRowViewModel(none)) { User = "bob", Password = "s3cret:pw" };
        Assert.True(await vm.SaveAsync() is null, "saved");
        mgr.Resume(none.Id);
        await EngineTests.WaitFor(mgr, none, DownloadStatus.Complete);
        mgr.Save();
        var json = File.ReadAllText(Directory.GetFiles(mgr.Store.DataDir, "downloads.json").Single());
        Assert.False(json.Contains("s3cret"), "password not readable in downloads.json");

        var own = mgr.Add(new AddRequest { Url = srv.Url("/auth/own.bin?size=300000"), Login = login });
        await EngineTests.WaitFor(mgr, own, DownloadStatus.Complete);
        var moved = mgr.Add(new AddRequest { Url = srv.Url("/auth/moved/redirected.bin?size=4000"), Login = login });
        await EngineTests.WaitFor(mgr, moved, DownloadStatus.Complete);

        var inUrl = mgr.Add(new AddRequest { Url = srv.Url("/auth/url.bin?size=4000").Replace("http://", "http://bob:s3cret%3Apw@") });
        Assert.False(inUrl.Url.Contains("bob"), "login taken out of the address: " + inUrl.Url);
        await EngineTests.WaitFor(mgr, inUrl, DownloadStatus.Complete);

        // Add URL with "remember for this site": the next one needs nothing.
        var dialogs = new FakeDialogs { UrlAnswer = srv.Url("/auth/asked.bin?size=4000"), LoginAnswer = login, FileInfo = _ => Task.FromResult<AddMode?>(null) };
        using var main = new MainViewModel(mgr, new QueueDispatcher(), dialogs, new FakeShell());
        await main.AddUrlAsync();
        Assert.Equal(1, mgr.Settings.SiteLogins.Count, "site login saved");
        var site = mgr.Add(new AddRequest { Url = srv.Url("/auth/site.bin?size=4000") });
        await EngineTests.WaitFor(mgr, site, DownloadStatus.Complete);
        Assert.False(File.ReadAllText(Directory.GetFiles(mgr.Store.DataDir, "settings.json").Single()).Contains("s3cret"), "nor in settings.json");

        SiteLogin L(string s, string u) => new() { Site = s, User = u, Password = Secret.Protect("p") };
        var list = new[] { L("example.com", "all"), L("https://Example.com/files/", "files") };
        Assert.Equal("all", SiteLogin.Find(list, new Uri("https://dl.example.com/a"))!.User, "sub-domains too");
        Assert.Equal("files", SiteLogin.Find(list, new Uri("http://example.com/files/x.zip"))!.User, "the more exact one wins");
        Assert.Equal("all", SiteLogin.Find(list, new Uri("http://example.com/files2/x.zip"))!.User, "a folder, not a prefix");
        Assert.True(SiteLogin.Find(list, new Uri("http://badexample.com/")) is null, "other sites never get it");
        Assert.Equal("", Secret.Reveal("dpapi:AAAA"), "from another PC: empty, no crash");

        var o = new OptionsViewModel(mgr);
        var before = mgr.Settings.SiteLogins[0].Password;
        o.AddLoginCommand.Execute(null);                       // left empty: ignored
        o.Logins[0].User = "bobby";
        o.Save();
        Assert.Equal(1, mgr.Settings.SiteLogins.Count);
        Assert.Equal("bobby", mgr.Settings.SiteLogins[0].User);
        Assert.Equal(before, mgr.Settings.SiteLogins[0].Password, "untouched password kept as it was");
    }

    [Test]
    public static async Task FtpUsesTheSiteLogin()
    {
        await using var ftp = await FtpTestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        ftp.Put("private/report.pdf", TestServer.Expected(4000));
        var uri = new Uri(ftp.Url("private/report.pdf"));
        mgr.RememberLogin(uri, new Login("alice", "wrong"));
        var item = mgr.Add(new AddRequest { Url = uri.ToString() });
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Error);
        Assert.True(item.Error!.Contains("530"), "the saved login is used, not anonymous: " + item.Error);
        mgr.RememberLogin(uri, new Login("alice", "secret"));
        Assert.Equal(1, mgr.Settings.SiteLogins.Count, "replaced, not added");
        mgr.Resume(item.Id);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
    }

    // ---------------------------------------------------------------- batches and link lists

    [Test]
    public static async Task BatchAndLinkLists()
    {
        Assert.Equal("https://s.org/img001.jpg,https://s.org/img002.jpg,https://s.org/img003.jpg", string.Join(',', BatchPattern.Numbers("https://s.org/img*.jpg", 1, 3, 3)));
        Assert.Equal("https://s.org/c,https://s.org/b,https://s.org/a", string.Join(',', BatchPattern.Letters("https://s.org/*", 'c', 'a')));
        Assert.Throws<FormatException>(() => BatchPattern.Numbers("https://s.org/img.jpg", 1, 3, 1));
        Assert.Throws<FormatException>(() => BatchPattern.Numbers("https://s.org/*", 1, 99_999, 1));
        Assert.Throws<FormatException>(() => BatchPattern.Letters("https://s.org/*", 'a', 'Z'));
        Assert.Equal(("https://s.org/v2/ep*.mkv", 7L, 2), BatchPattern.Suggest("https://s.org/v2/ep07.mkv")!.Value);
        Assert.True(BatchPattern.Suggest("https://s2.org") is null, "not the host's number");
        Assert.Equal("https://a.org/x.zip|http://b.org/y?z=1", string.Join('|', BatchPattern.LinksIn("see https://a.org/x.zip, and (http://b.org/y?z=1)\nhttps://a.org/x.zip")));

        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var dialogs = new FakeDialogs();
        var shell = new FakeShell { Clipboard = srv.Url("/file/part01.zip") };
        using var main = new MainViewModel(mgr, new QueueDispatcher(), dialogs, shell);
        dialogs.Batch = b =>
        {
            Assert.Equal(srv.Url("/file/part*.zip"), b.Address, "the copied address with its number as *");
            Assert.True(b.First.EndsWith("part01.zip") && b.Last.EndsWith("part100.zip"), b.First + " … " + b.Last);
            b.To = 3;
            Assert.Equal("3 files", b.CountText);
            b.Address = "https://x/none";
            Assert.True(b.HasError && !b.CanAdd, "no star: explained, OK off");
            b.Address = srv.Url("/file/part*.zip");
            return true;
        };
        dialogs.OpenDirectory = v => { v.Files[1].Selected = false; return Task.FromResult<bool?>(true); };
        await main.BatchAsync();
        await Assert.Eventually(() => mgr.Items.Count == 2 && mgr.Items.All(i => i.IsFinished), "two of three downloaded", 20, mgr.Tick);
        Assert.Equal("part01.zip,part03.zip", string.Join(',', mgr.Items.Select(i => i.FileName).Order()));
        Assert.True(mgr.Items[0].Directory.EndsWith("Compressed"), "into the category folder");

        // All links of a page, from the browser: web pages start unticked; cookies stay on their own site.
        var page = srv.Url("/listing/x");
        dialogs.OpenDirectory = v =>
        {
            Assert.True(v.IsLinkList && v.WindowTitle == "Download links", "link window");
            Assert.Equal("doc.pdf,clip.mp4", string.Join(',', v.Files.Select(f => f.Name)), "files only, doubles gone");
            Assert.Equal(4, v.TotalFound);
            v.TypeFilters.Single(t => t.Name == "Other").On = true;
            Assert.Equal(4, v.Files.Count, "pages on request");
            v.UseCategoryFolders = false;
            v.SaveFolder = dir.File("links");
            return Task.FromResult<bool?>(false);
        };
        var answer = new IntegrationHandler(main, mgr, new Direct()).HandleAsync(new JsonObject
        {
            ["type"] = "links", ["pageUrl"] = page, ["cookies"] = "s=1",
            ["links"] = new JsonArray(srv.Url("/file/doc.pdf"), srv.Url("/file/doc.pdf#p2"), "https://files.invalid/clip.mp4", "https://files.invalid/about", srv.Url("/"), "javascript:void(0)"),
        });
        Assert.True(AppPipe.IsOk(await answer), "accepted");
        var fresh = mgr.Items.Skip(2).ToList();
        Assert.Equal(4, fresh.Count);
        Assert.Equal("s=1", fresh[0].Cookies);
        Assert.True(fresh.Where(i => i.Url.Contains("files.invalid")).All(i => i.Cookies is null), "another site never gets the page's cookies");
        Assert.True(fresh.All(i => i.Referrer == page && i.Directory == dir.File("links")), "referrer and folder");
    }

    private sealed class Direct : IUiDispatcher { public void Post(Action action) => action(); }

    // ---------------------------------------------------------------- queues, columns, search

    [Test]
    public static async Task QueueEndActions()
    {
        await using var srv = await TestServer.StartAsync();
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs();
        var shell = new FakeShell();
        using var main = new MainViewModel(mgr, ui, dialogs, shell);
        int exits = 0;
        main.ExitRequested += () => exits++;
        var sched = new SchedulerViewModel(mgr) { WhenDoneIndex = (int)QueueEndAction.ShutDown, OpenWhenDone = "\"C:\\done.bat\"" };
        sched.Save();
        Assert.Equal(QueueEndAction.ShutDown, new SchedulerViewModel(mgr).Let(s => (QueueEndAction)s.WhenDoneIndex), "read back");
        var saved = mgr.Store.LoadDownloads().Queues.Single();
        Assert.Equal(QueueEndAction.ShutDown, saved.WhenDone, "saved");

        mgr.StartQueue(DownloadQueue.MainId); // nothing in it
        await Task.Delay(100);
        ui.Drain();
        Assert.Equal(0, dialogs.Countdowns.Count, "an empty queue shuts nothing down");

        var item = mgr.Add(new AddRequest { Url = srv.Url("/file/q.bin?size=3000"), Mode = AddMode.Later });
        mgr.StartQueue(DownloadQueue.MainId);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        await Assert.Eventually(() => shell.Powered.Count == 1, "shuts down after the countdown", 10, ui.Drain);
        Assert.True(dialogs.Countdowns.Single().Contains("shuts down in 60 seconds"), dialogs.Countdowns.Single());
        Assert.Equal("C:\\done.bat", shell.Opened.Single());
        Assert.Equal(1, exits, "SwiftGet saves and exits first");

        dialogs.CountdownAnswer = false;
        item = mgr.Add(new AddRequest { Url = srv.Url("/file/q2.bin?size=3000"), Mode = AddMode.Later });
        mgr.StartQueue(DownloadQueue.MainId);
        await Assert.Eventually(() => dialogs.Countdowns.Count == 2, "asked again", 20, () => { mgr.Tick(); ui.Drain(); });
        Assert.Equal(1, shell.Powered.Count, "cancelled: the PC stays on");
    }

    private static R Let<T, R>(this T t, Func<T, R> f) => f(t);

    [Test]
    public static async Task ColumnsAndSearch()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        foreach (var n in new[] { "Holiday video.mp4", "Holiday song.mp3", "report.pdf" })
            mgr.Add(new AddRequest { Url = "https://files.invalid/" + Uri.EscapeDataString(n), FileName = n, Mode = AddMode.Later });
        var ui = new QueueDispatcher();
        using (var vm = new MainViewModel(mgr, ui, new FakeDialogs(), new FakeShell()))
        {
            vm.SearchText = "holiday vid";
            Assert.Equal("Holiday video.mp4", vm.Rows.Single().FileName);
            mgr.Add(new AddRequest { Url = "https://files.invalid/x.bin", FileName = "x.bin", Mode = AddMode.Later });
            ui.Drain();
            Assert.Equal(1, vm.Rows.Count, "a new download that does not match stays out");
            vm.SearchText = "";
            Assert.Equal(4, vm.Rows.Count);

            var c = vm.Columns;
            double width = c.TotalWidth;
            c[ColumnLayout.Rate].Visible = false;
            Assert.Equal(width - c[ColumnLayout.Rate].Width, c.TotalWidth, "hidden columns take no room");
            c.Move(c[ColumnLayout.LastTry], -1);
            Assert.True(c.InOrder.ToList().IndexOf(c[ColumnLayout.LastTry]) < c.InOrder.ToList().IndexOf(c[ColumnLayout.TimeLeft]), "skips the hidden neighbour");
            c.Move(c[ColumnLayout.Name], -1);
            Assert.Equal(ColumnLayout.Name, c.InOrder[0].Key, "stops at the edge");
            vm.SaveLayout();
        }
        using var again = new MainViewModel(mgr, ui, new FakeDialogs(), new FakeShell());
        Assert.False(again.Columns[ColumnLayout.Rate].Visible, "remembered");
        Assert.Equal(ColumnLayout.LastTry, again.Columns.InOrder[4].Key, "order remembered");
        again.Columns.Reset();
        Assert.True(again.Columns.Columns.SequenceEqual(again.Columns.InOrder) && again.Columns.Columns.All(x => x.Visible), "reset");
    }
}
