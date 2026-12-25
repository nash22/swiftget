using System.Collections.Concurrent;
using SwiftGet.Core;
using SwiftGet.Core.Models;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

/// <summary>A UI thread stand-in: posted work runs when the test calls <see cref="Drain"/>.</summary>
public sealed class QueueDispatcher : IUiDispatcher
{
    private readonly ConcurrentQueue<Action> _q = new();
    public void Post(Action action) => _q.Enqueue(action);
    public void Drain() { while (_q.TryDequeue(out var a)) a(); }
}

public sealed class FakeDialogs : IDialogService
{
    public string? UrlAnswer;
    public string? SuggestedUrl;
    public Func<AddDownloadViewModel, Task<AddMode?>> FileInfo = _ => Task.FromResult<AddMode?>(AddMode.StartNow);
    public AddDownloadViewModel? LastFileInfo;
    public bool? DeleteAnswer = false;
    public List<string> ProgressShown = new();
    public List<string> Messages = new();

    public Login? LoginAnswer;
    public Task<UrlRequest?> AskUrlAsync(string? suggested)
    {
        SuggestedUrl = suggested;
        return Task.FromResult(UrlAnswer is null ? null : new UrlRequest(UrlAnswer, LoginAnswer, LoginAnswer is not null));
    }
    public Func<PropertiesViewModel, Task<bool>> Properties = _ => Task.FromResult(false);
    public Task<bool> ShowPropertiesAsync(PropertiesViewModel vm) => Properties(vm);
    public Func<BatchViewModel, bool> Batch = _ => false;
    public Task<bool> ShowBatchAsync(BatchViewModel vm) => Task.FromResult(Batch(vm));
    public bool CountdownAnswer = true;
    public List<string> Countdowns = new();
    public Task<bool> CountdownAsync(string title, string text, int seconds) { Countdowns.Add(text.Replace("{0}", seconds.ToString())); return Task.FromResult(CountdownAnswer); }
    public Task<AddMode?> ShowFileInfoAsync(AddDownloadViewModel vm) { LastFileInfo = vm; return FileInfo(vm); }
    public Task<bool?> ConfirmDeleteAsync(int count, bool anyFinished) => Task.FromResult(DeleteAnswer);
    public Func<OpenDirectoryViewModel, Task<bool?>> OpenDirectory = _ => Task.FromResult<bool?>(null);
    public OpenDirectoryViewModel? LastOpenDirectory;
    public Task<bool?> ShowOpenDirectoryAsync(OpenDirectoryViewModel vm) { LastOpenDirectory = vm; return OpenDirectory(vm); }
    public Func<AddTorrentViewModel, Task<AddMode?>> Torrent = _ => Task.FromResult<AddMode?>(null);
    public AddTorrentViewModel? LastTorrent;
    public string? TorrentFileAnswer;
    public Task<AddMode?> ShowTorrentAsync(AddTorrentViewModel vm) { LastTorrent = vm; return Torrent(vm); }
    public Task<string?> PickTorrentFileAsync() => Task.FromResult(TorrentFileAnswer);
    public Func<AddVideoViewModel, Task<AddMode?>> Video = _ => Task.FromResult<AddMode?>(null);
    public AddVideoViewModel? LastVideo;
    public Task<AddMode?> ShowVideoAsync(AddVideoViewModel vm) { LastVideo = vm; return Video(vm); }
    public Task ShowOptionsAsync(OptionsViewModel vm) => Task.CompletedTask;
    public Task ShowSchedulerAsync(SchedulerViewModel vm) => Task.CompletedTask;
    public void ShowProgress(DownloadRowViewModel row) => ProgressShown.Add(row.Id);
    public Task ShowMessageAsync(string title, string text) { Messages.Add(text); return Task.CompletedTask; }
    public Task<string?> PickSaveAsAsync(string folder, string fileName) => Task.FromResult<string?>(null);
    public Task<string?> PickFolderAsync(string folder) => Task.FromResult<string?>(null);
}

public sealed class FakeShell : IShellService
{
    public string? Clipboard;
    public List<string> Opened = new(), Shown = new();
    public void OpenFile(string path) => Opened.Add(path);
    public void ShowInFolder(string path) => Shown.Add(path);
    public Task<string?> GetClipboardTextAsync() => Task.FromResult(Clipboard);
    public void SetClipboardText(string text) => Clipboard = text;
    public List<QueueEndAction> Powered = new();
    public void Power(QueueEndAction action) => Powered.Add(action);
}

public static class ViewModelTests
{
    private sealed record Env(DownloadManager Mgr, TempDir Dir, QueueDispatcher Ui, FakeDialogs Dialogs, FakeShell Shell, MainViewModel Vm)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Vm.Dispose();
            await Mgr.DisposeAsync();
            Dir.Dispose();
        }

        /// <summary>Waits for a condition while running the "UI thread" and the once-a-second tick.</summary>
        public async Task Until(Func<bool> cond, string what, double seconds = 20)
        {
            await Assert.Eventually(cond, what, seconds, () => { Mgr.Tick(); Ui.Drain(); });
            await Task.Delay(50);
            Ui.Drain(); // apply the change that made the condition true
        }
    }

    private static Env Make(int maxConcurrent = 3)
    {
        var (mgr, dir) = EngineTests.NewManager(maxConcurrent: maxConcurrent);
        var ui = new QueueDispatcher();
        var dialogs = new FakeDialogs();
        var shell = new FakeShell();
        var vm = new MainViewModel(mgr, ui, dialogs, shell);
        return new Env(mgr, dir, ui, dialogs, shell, vm);
    }

    [Test]
    public static async Task TreeHasTheClassicNodes()
    {
        await using var e = Make();
        var names = e.Vm.Tree.Select(n => n.Name).ToList();
        Assert.Equal("All Downloads|Unfinished|Finished|Torrents|Videos|Queues", string.Join("|", names));
        Assert.Equal("Compressed|Documents|Music|Programs|Video", string.Join("|", e.Vm.Tree[0].Children.Select(c => c.Name)));
        Assert.Equal("Main queue", e.Vm.Tree.Single(n => n.Kind == NodeKind.QueuesRoot).Children.Single().Name);
        Assert.True(e.Vm.Tree[0].IsExpanded, "All Downloads expanded");
        Assert.Equal("Speed limiter: off", e.Vm.LimiterText);
        Assert.Equal("0 items", e.Vm.StatusText);
    }

    [Test]
    public static async Task AddUrlFlowDownloadsAndShowsProgress()
    {
        await using var srv = await TestServer.StartAsync();
        await using var e = Make();
        var url = srv.Url("/file/ubuntu-24.04-desktop-amd64.iso?size=400000");
        e.Shell.Clipboard = "  " + url + "  ";
        e.Dialogs.UrlAnswer = url;
        e.Dialogs.FileInfo = async vm =>
        {
            await Assert.Eventually(() => !vm.IsProbing && vm.SizeText.Length > 0, "probe finished");
            return AddMode.StartNow;
        };
        await e.Vm.AddUrlAsync();
        Assert.Equal(url, e.Dialogs.SuggestedUrl, "clipboard address suggested");
        var info = e.Dialogs.LastFileInfo!;
        Assert.Equal("390.63 KB", info.SizeText);
        Assert.Equal(Categories.Programs, info.Category);
        Assert.True(info.InfoText.StartsWith("resumable"), info.InfoText);
        Assert.Equal(Path.Combine(e.Dir.Path, "dl", "Programs", "ubuntu-24.04-desktop-amd64.iso"), info.SaveAs);
        Assert.Equal("Remember this path for \"Programs\" category", info.RememberLabel);

        var row = e.Vm.Rows.Single();
        await e.Until(() => row.StatusText == "Complete", "row shows Complete");
        await e.Until(() => e.Dialogs.ProgressShown.Count > 0, "progress or complete window opened");
        Assert.Equal("390.63 KB", row.SizeText);
        Assert.Equal("", row.RateText, "no rate when done");
        e.Vm.SelectedNode = e.Vm.Tree.First(n => n.Kind == NodeKind.Finished);
        Assert.Equal(1, e.Vm.Rows.Count, "finished node shows it");
        e.Vm.SelectedNode = e.Vm.Tree.First(n => n.Kind == NodeKind.Unfinished);
        Assert.Equal(0, e.Vm.Rows.Count, "unfinished node does not");
    }

    [Test]
    public static async Task CancelledDialogsAddNothing()
    {
        await using var srv = await TestServer.StartAsync();
        await using var e = Make();
        e.Dialogs.UrlAnswer = null;
        await e.Vm.AddUrlAsync();
        e.Dialogs.UrlAnswer = srv.Url("/file/a.zip?size=10");
        e.Dialogs.FileInfo = _ => Task.FromResult<AddMode?>(null);
        await e.Vm.AddUrlAsync();
        e.Dialogs.UrlAnswer = "not a url";
        await e.Vm.AddUrlAsync();
        Assert.Equal(0, e.Mgr.Items.Count, "nothing added");
        Assert.Equal(1, e.Dialogs.Messages.Count, "invalid address explained");
    }

    [Test]
    public static async Task FileInfoDialogFollowsTheCategory()
    {
        await using var e = Make();
        var vm = new AddDownloadViewModel(e.Mgr, "https://example.org/files/movie.mkv");
        Assert.Equal(Categories.Video, vm.Category);
        vm.Category = Categories.Documents;
        Assert.Equal(Path.Combine(e.Dir.Path, "dl", "Documents", "movie.mkv"), vm.SaveAs);
        vm.RememberPath = true;
        vm.SaveAs = Path.Combine(e.Dir.Path, "elsewhere", "movie.mkv");
        var item = vm.Commit(AddMode.Later);
        Assert.Equal(Path.Combine(e.Dir.Path, "elsewhere"), e.Mgr.Settings.CategoryFolders[Categories.Documents], "folder remembered");
        Assert.Equal(DownloadStatus.Queued, item.Status, "Download Later waits in the queue");
        Assert.Equal("movie.mkv", item.FileName);
        var again = new AddDownloadViewModel(e.Mgr, "https://example.org/files/movie.mkv");
        Assert.True(again.HasDuplicate, "duplicate noticed: " + again.DuplicateText);
    }

    [Test]
    public static async Task FiltersSortingAndCommands()
    {
        await using var srv = await TestServer.StartAsync();
        await using var e = Make();
        var big = e.Mgr.Add(new AddRequest { Url = srv.Url("/file/big.zip?size=300000") });
        var small = e.Mgr.Add(new AddRequest { Url = srv.Url("/file/small.pdf?size=1000") });
        var later = e.Mgr.Add(new AddRequest { Url = srv.Url("/file/later.mp3?size=5000"), Mode = AddMode.Later });
        await e.Until(() => big.IsFinished && small.IsFinished, "two complete");
        Assert.Equal(3, e.Vm.Rows.Count, "all rows");
        Assert.Equal("3 items · 1 queued", e.Vm.StatusText);

        e.Vm.SortBy(ColumnLayout.Size);
        Assert.Equal("later.mp3|small.pdf|big.zip", string.Join("|", e.Vm.Rows.Select(r => r.FileName)));
        Assert.Equal("\u25B2", e.Vm.Columns[ColumnLayout.Size].SortGlyph);
        e.Vm.SortBy(ColumnLayout.Size);
        Assert.Equal("big.zip|small.pdf|later.mp3", string.Join("|", e.Vm.Rows.Select(r => r.FileName)));

        e.Vm.SelectedNode = e.Vm.Tree[0].Children.First(c => c.Name == Categories.Music);
        Assert.Equal("later.mp3", e.Vm.Rows.Single().FileName);
        Assert.Equal("3 items · 1 queued · 1 shown", e.Vm.StatusText);

        e.Vm.SetSelection(e.Vm.Rows);
        Assert.False(e.Vm.ResumeCommand.CanExecute(null), "queued file cannot be resumed");
        Assert.True(e.Vm.StopCommand.CanExecute(null), "queued file can be stopped");
        e.Vm.StopCommand.Execute(null);
        e.Ui.Drain();
        Assert.Equal("Stopped", e.Vm.Rows.Single().StatusText);
        Assert.True(e.Vm.ResumeCommand.CanExecute(null), "now it can be resumed");

        e.Vm.SelectedNode = e.Vm.Tree[0];
        var doneRow = e.Vm.Rows.First(r => r.FileName == "small.pdf");
        e.Vm.SetSelection([doneRow]);
        Assert.True(e.Vm.OpenFileCommand.CanExecute(null), "open a finished file");
        e.Vm.Activate(doneRow);
        Assert.Equal(small.FullPath, e.Shell.Opened.Single());
        e.Vm.CopyUrlCommand.Execute(null);
        Assert.Equal(small.Url, e.Shell.Clipboard);

        e.Dialogs.DeleteAnswer = true;
        await e.Vm.DeleteCommand.ExecuteAsync();
        e.Ui.Drain();
        Assert.False(File.Exists(small.FullPath), "file deleted from disk when asked");
        Assert.Equal(2, e.Vm.Rows.Count, "row gone");
        Assert.Equal(0, e.Vm.Selection.Count, "selection cleared");

        await e.Vm.DeleteCompletedCommand.ExecuteAsync();
        e.Ui.Drain();
        Assert.Equal("later.mp3", e.Vm.Rows.Single().FileName);
        Assert.True(File.Exists(big.FullPath), "Delete completed keeps the files");
    }

    [Test]
    public static async Task QueueNodesFollowTheQueues()
    {
        await using var srv = await TestServer.StartAsync();
        await using var e = Make();
        var night = e.Mgr.AddQueue("Night downloads");
        e.Ui.Drain();
        var queues = e.Vm.Tree.First(n => n.Kind == NodeKind.QueuesRoot);
        Assert.Equal("Main queue|Night downloads", string.Join("|", queues.Children.Select(c => c.Name)));
        var item = e.Mgr.Add(new AddRequest { Url = srv.Url("/file/n.bin?size=2000"), Mode = AddMode.Later, QueueId = night.Id });
        e.Ui.Drain();
        e.Vm.SelectedNode = queues.Children[1];
        Assert.Equal(night.Id, e.Vm.TargetQueueId);
        Assert.Equal(1, e.Vm.Rows.Count, "file shows under its queue");
        Assert.True(e.Vm.StartQueueCommand.CanExecute(null), "start queue enabled");
        e.Vm.StartQueueCommand.Execute(null);
        await e.Until(() => item.IsFinished, "queue ran the file");
        Assert.Equal(0, e.Dialogs.ProgressShown.Count, "no complete window for queue downloads");

        var sched = new SchedulerViewModel(e.Mgr) { };
        sched.SelectedQueue = sched.Queues[1];
        sched.Name = "Nightly";
        sched.ScheduleEnabled = true;
        sched.Days[5].On = false; // Saturday
        sched.Save();
        e.Ui.Drain();
        Assert.Equal("Nightly", queues.Children[1].Name, "renamed in the tree");
        Assert.Equal(6, night.Days.Count, "six days");
        sched.SelectedQueue = sched.Queues[1];
        sched.DeleteQueueCommand.Execute(null);
        e.Ui.Drain();
        Assert.Equal(1, queues.Children.Count, "queue removed");
        Assert.Equal(e.Vm.Tree[0], e.Vm.SelectedNode, "selection moved off the removed queue");
    }

    [Test]
    public static async Task ProgressWindowShowsConnections()
    {
        await using var srv = await TestServer.StartAsync();
        srv.BytesPerSecond = 300_000;
        await using var e = Make();
        var item = e.Mgr.Add(new AddRequest { Url = srv.Url("/file/p.dat?size=1500000") });
        var p = new ProgressViewModel(e.Mgr, item, e.Shell);
        await e.Until(() => { p.Refresh(); return p.Connections.Count >= 4 && p.Connections.Any(c => c.Info.StartsWith("Receiving")); },
            "connections receiving");
        Assert.True(p.Title.EndsWith("p.dat"), p.Title);
        Assert.Equal("Yes", p.ResumableText);
        Assert.Equal("1.43 MB", p.FileSizeText);
        Assert.True(Math.Abs(p.Blocks.Sum(b => b.Width) - 1) < 0.0001, "blocks cover the file");
        p.UseLimiter = true;
        p.LimitKBps = 200;
        Assert.Equal(200L * 1024, item.SpeedLimit, "per-file limit");
        p.PauseCommand.Execute(null);
        await e.Until(() => item.Status == DownloadStatus.Stopped, "paused");
        p.Refresh();
        Assert.Equal("Resume", p.PauseText);
        srv.BytesPerSecond = 0;
        p.UseLimiter = false;
        p.PauseCommand.Execute(null);
        await e.Until(() => { p.Refresh(); return p.IsComplete; }, "complete");
        Assert.Equal("Download complete", p.Title);
        bool closed = false;
        p.CloseRequested += () => closed = true;
        p.OpenFolderCommand.Execute(null);
        Assert.True(closed, "window closes after Open folder");
        Assert.Equal(item.FullPath, e.Shell.Shown.Single());
    }

    [Test]
    public static async Task RetryRowCountsDown()
    {
        await using var srv = await TestServer.StartAsync();
        await using var e = Make();
        e.Mgr.RetryDelay = _ => TimeSpan.FromSeconds(30);
        var item = e.Mgr.Add(new AddRequest { Url = srv.Url("/status/503"), Description = "" });
        await e.Until(() => item.Status == DownloadStatus.Retrying, "retrying");
        var row = e.Vm.Rows.Single();
        Assert.True(row.StatusText.StartsWith("Retry in "), row.StatusText);
        Assert.True(row.DescriptionText.Contains("503"), "error shown in Description: " + row.DescriptionText);
        Assert.Equal(StatusTone.Warning, row.Tone);
        Assert.Equal(Glyphs.Warning, row.QGlyph);
    }

    [Test]
    public static async Task OptionsApplyToTheManager()
    {
        await using var e = Make();
        var o = new OptionsViewModel(e.Mgr) { ConnectionsPerDownload = 99, MaxConcurrentDownloads = 2, SpeedLimiterEnabled = true, SpeedLimitKBps = 250 };
        o.Folders.First(f => f.Category == Categories.Music).Folder = "/music";
        Assert.Equal(32.0, o.ConnectionsPerDownload, "clamped");
        o.Save();
        Assert.Equal(32, e.Mgr.Settings.ConnectionsPerDownload);
        Assert.Equal("/music", e.Mgr.Settings.FolderFor(Categories.Music));
        e.Vm.ToggleLimiterCommand.Execute(null);
        Assert.Equal("Speed limiter: off", e.Vm.LimiterText);
        e.Vm.ToggleLimiterCommand.Execute(null);
        Assert.Equal("Speed limiter: 250 KB/sec", e.Vm.LimiterText);
        var saved = new Core.Storage.Store(e.Mgr.Store.DataDir).LoadSettings();
        Assert.Equal(250L, saved.SpeedLimitKBps, "saved to settings.json");
    }

    [Test]
    public static async Task ManyStartsWhileTickingDoNotDeadlock()
    {
        await using var srv = await TestServer.StartAsync();
        await using var e = Make(maxConcurrent: 8);
        using var stop = new CancellationTokenSource();
        var hammer = Task.Run(() => { while (!stop.IsCancellationRequested) e.Mgr.Tick(); });
        var items = Enumerable.Range(0, 40).Select(i => e.Mgr.Add(new AddRequest { Url = srv.Url($"/file/same.dat?size={5000 + i}") })).ToList();
        try
        {
            await e.Until(() => items.All(i => i.IsFinished), "all 40 complete", 40);
        }
        catch (AssertException)
        {
            var summary = string.Join(", ", items.GroupBy(i => i.Status).Select(g => $"{g.Key}: {g.Count()}"));
            var stuck = items.Where(i => !i.IsFinished).Take(3)
                .Select(i => $"{i.FileName} {i.Status} {i.DownloadedBytes}/{i.TotalBytes} err={i.Error} segs={string.Join(";", i.SnapshotSegments().Select(g => $"{g.Start}-{g.End}@{g.Position} {g.State}"))}");
            throw new AssertException($"not all complete ({summary}); running={e.Mgr.RunningCount}; " + string.Join(" | ", stuck));
        }
        stop.Cancel();
        await hammer;
        Assert.Equal(40, items.Select(i => i.FullPath).Distinct().Count(), "40 different file names");
    }
}
