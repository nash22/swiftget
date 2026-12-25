using System.Net;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Core.Util;

namespace SwiftGet.Core;

public enum AddMode
{
    /// <summary>Start as soon as a slot is free, whatever the queue is doing ("Start Download").</summary>
    StartNow,
    /// <summary>Wait in its queue until the queue is started ("Download Later").</summary>
    Later,
}

public sealed record AddRequest
{
    public required string Url { get; init; }
    public string? FileName { get; init; }
    public string? Directory { get; init; }
    public string? Category { get; init; }
    public string Description { get; init; } = "";
    public string? QueueId { get; init; }
    public string? Referrer { get; init; }
    public string? Cookies { get; init; }
    public string? UserAgent { get; init; }
    public string? Checksum { get; init; }
    public Login? Login { get; init; }
    /// <summary>Start it, but keep it out of the list until <see cref="DownloadManager.RevealAsync"/>.</summary>
    public bool Hidden { get; init; }
    /// <summary>From an earlier probe, so the list shows the size straight away; -1 = unknown.</summary>
    public long TotalBytes { get; init; } = -1;
    public AddMode Mode { get; init; } = AddMode.StartNow;
    public DownloadKind Kind { get; init; } = DownloadKind.File;
    public string? VideoFormat { get; init; }
    /// <summary>Torrent files to download; null = all.</summary>
    public List<int>? TorrentFiles { get; init; }
    /// <summary>-1 = the Options setting.</summary>
    public double SeedRatio { get; init; } = -1;
}

/// <summary>Changes to a download already in the list; null = leave as it is.</summary>
public sealed record ItemChanges
{
    public string? Url { get; init; }
    public string? Referrer { get; init; }
    public string? FileName { get; init; }
    public string? Directory { get; init; }
    public string? Description { get; init; }
    public string? Category { get; init; }
    public string? QueueId { get; init; }
    /// <summary>An empty user name removes the download's own login.</summary>
    public Login? Login { get; init; }
}

/// <summary>
/// The download list: adds, starts, stops and deletes downloads, runs queues and their schedules,
/// retries network failures, keeps the speed figures, and saves everything to the data folder.
/// <para>Events are raised on background threads; the UI must move them to its own thread.</para>
/// </summary>
public sealed class DownloadManager : IAsyncDisposable
{
    private sealed class Running(DownloadItem item, IDownloader downloader, SpeedLimiter limiter, long startBytes, long startTs)
    {
        public DownloadItem Item { get; } = item;
        public IDownloader Downloader { get; } = downloader;
        public SpeedLimiter Limiter { get; } = limiter;
        public CancellationTokenSource Cts { get; } = new();
        public Task Task { get; set; } = Task.CompletedTask;
        public long StartBytes { get; } = startBytes;
        public long LastBytes { get; set; } = startBytes;
        public long LastTs { get; set; } = startTs;
        /// <summary>The status to show once a cancel has gone through.</summary>
        public DownloadStatus StatusAfterCancel { get; set; } = DownloadStatus.Stopped;
    }

    private readonly object _gate = new();
    private readonly List<DownloadItem> _items = new();
    private readonly List<DownloadQueue> _queues = new();
    private readonly Dictionary<string, Running> _running = new();
    private readonly Store _store;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly SpeedLimiter _global;
    private ITimer? _timer;
    private bool _dirty;
    private long _lastSave;
    private int _ticking;

    public DownloadManager(Store store, AppSettings settings, HttpMessageHandler? handler = null, TimeProvider? time = null)
    {
        _store = store;
        Settings = settings;
        _time = time ?? TimeProvider.System;
        _global = new SpeedLimiter(_time);
        handler ??= new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 256,
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 20,
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _lastSave = _time.GetTimestamp();
        ApplySettings();
    }

    public AppSettings Settings { get; }
    public Store Store => _store;

    /// <summary>Engine tuning; tests use smaller parts and shorter timeouts.</summary>
    public DownloadOptions BaseOptions { get; set; } = new();

    /// <summary>Wait before retry number <c>attempt</c> (1-based): 5 s, 15 s, 30 s, 1 min, then 2 min.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } = attempt => TimeSpan.FromSeconds(attempt switch
    {
        1 => 5, 2 => 15, 3 => 30, 4 => 60, _ => 120,
    });

    public event Action<DownloadItem>? ItemAdded;
    public event Action<DownloadItem>? ItemRemoved;
    public event Action<DownloadItem>? ItemChanged;
    public event Action? QueuesChanged;
    /// <summary>A download finished. The flag says whether it was started by hand (not by a queue).</summary>
    public event Action<DownloadItem, bool>? DownloadCompleted;
    public event Action<DownloadQueue>? QueueFinished;
    /// <summary>A download stopped with an error that is not retried.</summary>
    public event Action<DownloadItem>? DownloadFailed;
    /// <summary>Once a second, after the speeds are updated.</summary>
    public event Action? Ticked;

    public double TotalSpeed { get; private set; }

    public IReadOnlyList<DownloadItem> Items { get { lock (_gate) return _items.Where(i => !i.Hidden).ToList(); } }
    public IReadOnlyList<DownloadQueue> Queues { get { lock (_gate) return _queues.ToList(); } }

    public DownloadItem? Get(string id) { lock (_gate) return _items.FirstOrDefault(i => i.Id == id); }
    public DownloadQueue? GetQueue(string id) { lock (_gate) return _queues.FirstOrDefault(q => q.Id == id); }

    /// <summary>The download with this address, however it is written ("Big%20Film" and "Big Film" are the same).</summary>
    public DownloadItem? FindByUrl(string url)
    {
        var key = UrlKey(url);
        lock (_gate) return _items.FirstOrDefault(i => !i.Hidden && string.Equals(UrlKey(i.Url), key, StringComparison.Ordinal));
    }

    /// <summary>One spelling per address, for comparing.</summary>
    public static string UrlKey(string url) => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? u.AbsoluteUri : url.Trim();

    public int RunningCount { get { lock (_gate) return _running.Count; } }

    // ------------------------------------------------------------------ lifetime

    /// <summary>Reads the saved list. Nothing resumes by itself on launch; queues are stopped.</summary>
    public void Load()
    {
        var list = _store.LoadDownloads();
        lock (_gate)
        {
            _items.Clear();
            _queues.Clear();
            foreach (var item in list.Items)
            {
                if (string.IsNullOrWhiteSpace(item.Url)) continue;
                if (item.Status is not (DownloadStatus.Complete or DownloadStatus.Error)) item.Status = DownloadStatus.Stopped;
                item.NextRetryAt = null;
                item.Segments ??= new();
                _items.Add(item);
            }
            _queues.AddRange(list.Queues.Where(q => !string.IsNullOrWhiteSpace(q.Id)));
            foreach (var q in _queues) q.Running = false;
            EnsureMainQueue();
            foreach (var item in _items)
                if (_queues.All(q => q.Id != item.QueueId)) item.QueueId = DownloadQueue.MainId;
        }
    }

    private void EnsureMainQueue()
    {
        if (_queues.All(q => q.Id != DownloadQueue.MainId))
            _queues.Insert(0, new DownloadQueue { Id = DownloadQueue.MainId, Name = "Main queue" });
    }

    /// <summary>Starts the once-a-second timer (speeds, retries, schedules, autosave).</summary>
    public void Start()
    {
        lock (_gate) EnsureMainQueue();
        _timer ??= _time.CreateTimer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private readonly object _saveLock = new();

    /// <summary>Writes downloads.json. Saves from different threads (timer, finished downloads) wait for each other.</summary>
    public void Save()
    {
        lock (_saveLock) SaveLocked();
    }

    private void SaveLocked()
    {
        DownloadList list;
        lock (_gate)
        {
            list = new DownloadList
            {
                Items = _items.Where(i => !i.Hidden).Select(i => i.CloneForSave()).ToList(),
                Queues = _queues.ToList(),
            };
            _dirty = false;
            _lastSave = _time.GetTimestamp();
        }
        _store.SaveDownloads(list);
    }

    public void SaveSettings() => _store.SaveSettings(Settings);

    /// <summary>Stops all transfers (they resume next time from where they were) and saves.</summary>
    public async ValueTask DisposeAsync()
    {
        _timer?.Dispose();
        _timer = null;
        Task[] tasks;
        lock (_gate)
        {
            foreach (var r in _running.Values) { r.StatusAfterCancel = DownloadStatus.Stopped; r.Cts.Cancel(); }
            tasks = _running.Values.Select(r => r.Task).ToArray();
        }
        await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
        List<DownloadItem> hidden;
        lock (_gate)
        {
            hidden = _items.Where(i => i.Hidden).ToList();
            foreach (var i in hidden) _items.Remove(i);
        }
        foreach (var i in hidden) DeleteFilesOf(i, finishedToo: true); // File Info was still open: nothing was asked for yet
        if (TorrentEngine is { } torrents)
        {
            // Saves the torrents' resume data; seeding stops until next time.
            try { await torrents.DisposeAsync().ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
        Save();
        _http.Dispose();
    }

    /// <summary>Call after changing <see cref="Settings"/>.</summary>
    public void ApplySettings()
    {
        _global.Rate = Settings.GlobalLimitBytes;
        if (TorrentEngine is { } t)
            _ = t.ApplyLimitsAsync(Settings.GlobalLimitBytes, Math.Max(0, Settings.TorrentUploadLimitKBps) * 1024);
        Pump();
    }

    // ------------------------------------------------------------------ adding

    /// <summary>Size, name and resume support of an address (http, https, ftp, ftps), without downloading it.</summary>
    public Task<ProbeResult> ProbeAsync(string url, string? referrer = null, string? cookies = null, CancellationToken ct = default,
        Login? login = null)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "ftp" or "ftps"
            ? new FtpSource(new DownloadItem { Url = url }, FtpOptions, login ?? LoginFor(u)).ProbeAsync(ct)
            : Prober.ProbeAsync(_http, new RequestInfo(url, referrer, cookies, NullIfEmpty(Settings.UserAgent),
                login ?? (u is null ? null : LoginFor(u))), ct);

    /// <summary>The login saved for a site in Options.</summary>
    public Login? LoginFor(Uri u)
    {
        lock (_gate) return SiteLogin.Find(Settings.SiteLogins, u);
    }

    /// <summary>Saves a login for the site of an address, replacing the one it had.</summary>
    public void RememberLogin(Uri u, Login login)
    {
        var site = u.IsDefaultPort || u.Port <= 0 ? u.Host : $"{u.Host}:{u.Port}";
        lock (_gate)
        {
            Settings.SiteLogins.RemoveAll(l => SiteLogin.Normalize(l.Site).Equals(site, StringComparison.OrdinalIgnoreCase));
            Settings.SiteLogins.Add(new SiteLogin { Site = site, User = login.User, Password = Secret.Protect(login.Password) });
        }
        try { SaveSettings(); } catch (IOException) { }
    }

    private Login? LoginOf(DownloadItem item)
        => !string.IsNullOrEmpty(item.User) ? new Login(item.User, Secret.Reveal(item.Password))
           : Uri.TryCreate(item.Url, UriKind.Absolute, out var u) ? LoginFor(u) : null;

    public DownloadItem Add(AddRequest r)
    {
        if (!Uri.TryCreate(r.Url.Trim(), UriKind.Absolute, out var uri)
            || !(uri.Scheme is "http" or "https" or "ftp" or "ftps" || (r.Kind == DownloadKind.Torrent && uri.Scheme is "magnet" or "file")))
            throw new ArgumentException("Not a valid http, https, ftp or ftps address", nameof(r));

        var login = r.Login;
        if (uri.Scheme is "http" or "https" && uri.UserInfo.Length > 0)
        {
            // https://user:password@host/… : keep the login encrypted, not in the address.
            var parts = uri.UserInfo.Split(':', 2);
            login ??= new Login(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
            uri = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        }

        var guessName = string.IsNullOrWhiteSpace(r.FileName) ? FileNames.FromUrl(uri) : FileNames.Sanitize(r.FileName);
        var category = string.IsNullOrWhiteSpace(r.Category) ? Categories.Detect(guessName) : r.Category!;
        var item = new DownloadItem
        {
            Url = uri.ToString(),
            Referrer = NullIfEmpty(r.Referrer),
            Cookies = NullIfEmpty(r.Cookies),
            UserAgent = NullIfEmpty(r.UserAgent) ?? NullIfEmpty(Settings.UserAgent),
            User = NullIfEmpty(login?.User),
            Password = string.IsNullOrWhiteSpace(login?.User) ? null : Secret.Protect(login.Password),
            Hidden = r.Hidden,
            Category = category,
            Directory = string.IsNullOrWhiteSpace(r.Directory) ? Settings.FolderFor(category) : r.Directory!,
            Description = r.Description ?? "",
            ExpectedChecksum = NullIfEmpty(r.Checksum),
            TotalBytes = r.TotalBytes,
            AddedAt = _time.GetLocalNow(),
            Kind = r.Kind,
            VideoFormat = NullIfEmpty(r.VideoFormat),
            TorrentFiles = r.TorrentFiles,
            SeedRatio = r.Kind == DownloadKind.Torrent ? (r.SeedRatio >= 0 ? r.SeedRatio : Settings.TorrentSeedRatio) : 0,
        };

        lock (_gate)
        {
            item.QueueId = r.QueueId is { } qid && _queues.Any(q => q.Id == qid) ? qid : DownloadQueue.MainId;
            // An explicit name is fixed now; otherwise the server's name is used when the download starts.
            if (!string.IsNullOrWhiteSpace(r.FileName))
                item.FileName = FileNames.Unique(item.Directory, FileNames.Sanitize(r.FileName),
                    p => File.Exists(p) || File.Exists(p + ".sgpart") || PathTakenLocked(p, null));
            if (r.Mode == AddMode.StartNow)
            {
                item.Status = DownloadStatus.Queued;
                item.StartRequested = true;
            }
            else
            {
                item.Status = DownloadStatus.Queued;
            }
            _items.Add(item);
            _dirty = true;
        }
        if (!r.Hidden) ItemAdded?.Invoke(item);
        Pump();
        return item;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>
    /// Chooses a free name for <paramref name="item"/> and sets it while holding the list lock, so downloads that
    /// start together cannot pick the same name. A name is taken by a file on disk, its .sgpart, or another download.
    /// </summary>
    private string ReserveName(DownloadItem item, string wanted)
    {
        lock (_gate)
        {
            var name = FileNames.Unique(item.Directory, FileNames.Sanitize(wanted),
                p => !IsOwnPath(item, p) && (File.Exists(p) || File.Exists(p + ".sgpart") || PathTakenLocked(p, item)));
            lock (item.SyncRoot) item.FileName = name;
            _dirty = true;
            return name;
        }
    }

    /// <summary>The item's own unfinished file does not make its own name taken (only matters before the rename).</summary>
    private static bool IsOwnPath(DownloadItem item, string path)
        => !string.IsNullOrEmpty(item.FileName) && string.Equals(item.FullPath, path, StringComparison.OrdinalIgnoreCase)
           && !File.Exists(path) && File.Exists(path + ".sgpart");

    private bool PathTakenLocked(string path, DownloadItem? except)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var i in _items)
        {
            if (ReferenceEquals(i, except) || string.IsNullOrEmpty(i.FileName)) continue;
            if (string.Equals(i.FullPath, path, cmp)) return true;
        }
        foreach (var (id, target) in _moving)
            if (id != except?.Id && string.Equals(target, path, cmp)) return true;
        return false;
    }

    // ------------------------------------------------------------------ commands

    /// <summary>Resume / Start: runs now if a slot is free, otherwise waits for one.</summary>
    public void Resume(string id)
    {
        DownloadItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null || item.IsFinished || _running.ContainsKey(id)) return;
            item.StartRequested = true;
            item.Attempts = 0;
            item.NextRetryAt = null;
            item.Error = null;
            item.Status = DownloadStatus.Queued;
            _dirty = true;
        }
        ItemChanged?.Invoke(item);
        Pump();
    }

    public void Stop(string id)
    {
        DownloadItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            item.StartRequested = false;
            item.NextRetryAt = null;
            if (item.Seeding && TorrentEngine is { } te)
            {
                _ = te.StopSeedingAsync(item);
                return;
            }
            if (_running.TryGetValue(id, out var r))
            {
                r.StatusAfterCancel = DownloadStatus.Stopped;
                r.Cts.Cancel();
                return; // the task sets the status once it has stopped
            }
            if (item.Status is DownloadStatus.Queued or DownloadStatus.Retrying) item.Status = DownloadStatus.Stopped;
            _dirty = true;
        }
        ItemChanged?.Invoke(item);
        CheckQueuesFinished();
    }

    public void StopAll()
    {
        foreach (var item in Items) if (!item.IsFinished) Stop(item.Id);
    }

    /// <summary>Removes downloads from the list. Unfinished parts are always deleted; finished files only when asked.</summary>
    public async Task DeleteAsync(IEnumerable<string> ids, bool deleteFiles)
    {
        foreach (var id in ids.ToList())
        {
            Task wait = Task.CompletedTask;
            DownloadItem? item;
            lock (_gate)
            {
                item = _items.FirstOrDefault(i => i.Id == id);
                if (item is null) continue;
                item.StartRequested = false;
                if (_running.TryGetValue(id, out var r)) { r.Cts.Cancel(); wait = r.Task; }
            }
            await wait.ConfigureAwait(false);
            lock (_gate)
            {
                _items.Remove(item);
                _dirty = true;
            }
            if (item.Kind == DownloadKind.Torrent && TorrentEngine is { } te)
            {
                try { await te.RemoveAsync(item, deleteFiles).ConfigureAwait(false); }
                catch (Exception e) when (e is not OutOfMemoryException) { }
            }
            else DeleteFilesOf(item, deleteFiles);
            ItemRemoved?.Invoke(item);
        }
        Pump();
        CheckQueuesFinished();
    }

    /// <summary>
    /// Deletes the unfinished file, and the finished one when asked. While a download is unfinished a file under its final
    /// name is not its own, so it is never touched.
    /// </summary>
    private static void DeleteFilesOf(DownloadItem item, bool finishedToo)
    {
        if (string.IsNullOrEmpty(item.FileName)) return;
        TryDelete(item.PartPath);
        if (finishedToo && item.IsFinished) TryDelete(item.FullPath);
    }

    /// <summary>
    /// Changes a download: address (for example a fresh link when the old one expired; what is downloaded so far is kept when
    /// the size is the same), login, name, folder, description, queue. A running download pauses for the moment it takes.
    /// Throws IOException when its file cannot be moved; nothing is changed then.
    /// </summary>
    public async Task UpdateAsync(string id, ItemChanges c)
    {
        DownloadItem? item;
        Task wait = Task.CompletedTask;
        bool wasRunning = false, byHand = false;
        Uri? uri = null;
        if (c.Url is { } text && (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) || uri.Scheme is not ("http" or "https" or "ftp" or "ftps")))
            throw new ArgumentException("Not a valid http, https, ftp or ftps address");
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            bool address = uri is not null && UrlKey(item.Url) != uri.AbsoluteUri;
            bool login = c.Login is not null && (c.Login.User != (item.User ?? "") || c.Login.Password != Secret.Reveal(item.Password));
            bool place = Moves(item, c);
            if (!address) uri = null;
            if ((address || login || place) && _running.TryGetValue(id, out var r))
            {
                (wasRunning, byHand, wait) = (true, item.StartRequested, r.Task);
                r.StatusAfterCancel = DownloadStatus.Stopped;
                r.Cts.Cancel();
            }
        }
        await wait.ConfigureAwait(false);

        try
        {
            if (Moves(item, c)) await MoveAsync(item, c.Directory?.Trim() ?? item.Directory, c.FileName ?? item.FileName).ConfigureAwait(false);
            lock (_gate)
            {
                lock (item.SyncRoot)
                {
                    if (uri is not null)
                    {
                        item.Url = uri.ToString();
                        // The new link may name the same file differently; the size still has to match to go on.
                        item.ETag = null;
                        item.LastModified = null;
                    }
                    if (c.Referrer is not null) item.Referrer = NullIfEmpty(c.Referrer);
                    if (c.Description is not null) item.Description = c.Description;
                    if (c.Category is not null) item.Category = c.Category;
                    if (c.QueueId is not null && _queues.Any(q => q.Id == c.QueueId)) item.QueueId = c.QueueId;
                    if (c.Login is { } l)
                    {
                        item.User = NullIfEmpty(l.User);
                        item.Password = item.User is null ? null : Secret.Protect(l.Password);
                    }
                }
                _dirty = true;
            }
        }
        finally
        {
            lock (_gate)
            {
                // It may have finished before the pause reached it.
                if (wasRunning && item.Status == DownloadStatus.Stopped)
                {
                    item.StartRequested = byHand;
                    item.Status = DownloadStatus.Queued;
                }
            }
            if (!item.Hidden) ItemChanged?.Invoke(item);
            Pump();
        }
    }

    private static bool Moves(DownloadItem item, ItemChanges c)
        => (item.Kind == DownloadKind.File || (item.Kind == DownloadKind.Video && item.IsFinished))
           && ((!string.IsNullOrWhiteSpace(c.FileName) && c.FileName != item.FileName)
               || (!string.IsNullOrWhiteSpace(c.Directory) && !string.Equals(c.Directory.Trim(), item.Directory, StringComparison.Ordinal)));

    /// <summary>Items whose file is being moved, and where to. They do not start, and the new name counts as taken.</summary>
    private readonly Dictionary<string, string> _moving = new();

    private async Task MoveAsync(DownloadItem item, string folder, string wanted)
    {
        if (!Path.IsPathFullyQualified(folder)) throw new IOException($"\"{folder}\" is not a full folder path.");
        string name, from;
        bool finished;
        lock (_gate)
        {
            if (_moving.ContainsKey(item.Id)) throw new IOException("This file is already being moved.");
            finished = item.IsFinished;
            name = string.IsNullOrWhiteSpace(wanted) ? "" : FileNames.Unique(folder, FileNames.Sanitize(wanted),
                p => File.Exists(p) || File.Exists(p + ".sgpart") || PathTakenLocked(p, item));
            from = item.FileName.Length == 0 ? "" : finished ? item.FullPath : item.PartPath;
            _moving[item.Id] = Path.Combine(folder, name);
        }
        var to = Path.Combine(folder, name) + (finished ? "" : ".sgpart");
        try
        {
            await Task.Run(() =>
            {
                if (from.Length == 0 || !File.Exists(from)) return;
                System.IO.Directory.CreateDirectory(folder);
                File.Move(from, to);
            }).ConfigureAwait(false);
            lock (_gate)
                lock (item.SyncRoot) (item.Directory, item.FileName) = (folder, name);
        }
        catch (UnauthorizedAccessException e) { throw new IOException("Windows does not allow writing there: " + e.Message, e); }
        finally
        {
            lock (_gate) _moving.Remove(item.Id);
        }
    }

    /// <summary>
    /// The user confirmed the File Info window of a <see cref="DownloadItem.Hidden"/> download: it joins the list and goes on
    /// (StartNow), or waits in its queue with what it has (Later).
    /// </summary>
    public async Task RevealAsync(string id, AddMode mode)
    {
        DownloadItem? item;
        Task wait = Task.CompletedTask;
        bool finished;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null || !item.Hidden) return;
            item.Hidden = false;
            finished = item.FinishedHidden;
            item.FinishedHidden = false;
            if (mode == AddMode.Later && !item.IsFinished)
            {
                item.StartRequested = false;
                bool queueRuns = _queues.Any(q => q.Id == item.QueueId && q.Running);
                if (_running.TryGetValue(id, out var r) && !queueRuns)
                {
                    r.StatusAfterCancel = DownloadStatus.Queued;
                    r.Cts.Cancel();
                    wait = r.Task;
                }
                else if (item.Status is DownloadStatus.Error or DownloadStatus.Retrying)
                {
                    item.Status = DownloadStatus.Queued;
                    item.NextRetryAt = null;
                    item.Error = null;
                }
            }
            _dirty = true;
        }
        await wait.ConfigureAwait(false);
        ItemAdded?.Invoke(item);
        if (finished) DownloadCompleted?.Invoke(item, mode == AddMode.StartNow);
    }

    public Task DeleteCompletedAsync()
        => DeleteAsync(Items.Where(i => i.IsFinished).Select(i => i.Id), deleteFiles: false);

    /// <summary>Throws away what was downloaded and starts again from the first byte.</summary>
    public async Task RedownloadAsync(string id)
    {
        Task wait = Task.CompletedTask;
        DownloadItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            item.StartRequested = false;
            if (_running.TryGetValue(id, out var r)) { r.Cts.Cancel(); wait = r.Task; }
        }
        await wait.ConfigureAwait(false);
        lock (item.SyncRoot)
        {
            if (!string.IsNullOrEmpty(item.FileName)) TryDelete(item.PartPath);
            item.Segments.Clear();
            item.DownloadedBytes = 0;
            item.ETag = null;
            item.CompletedAt = null;
            item.Status = DownloadStatus.Stopped;
        }
        Resume(id);
    }

    public void SetSpeedLimit(string id, long bytesPerSecond)
    {
        lock (_gate)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            item.SpeedLimit = Math.Max(0, bytesPerSecond);
            if (_running.TryGetValue(id, out var r)) r.Limiter.Rate = item.SpeedLimit;
            _dirty = true;
        }
    }

    public void SetDescription(string id, string text)
    {
        DownloadItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null) return;
            item.Description = text;
            _dirty = true;
        }
        ItemChanged?.Invoke(item);
    }

    // ------------------------------------------------------------------ queues

    public DownloadQueue AddQueue(string name)
    {
        var q = new DownloadQueue { Name = string.IsNullOrWhiteSpace(name) ? "New queue" : name.Trim() };
        lock (_gate) { _queues.Add(q); _dirty = true; }
        QueuesChanged?.Invoke();
        return q;
    }

    public void RemoveQueue(string id)
    {
        if (id == DownloadQueue.MainId) return;
        List<DownloadItem> moved;
        lock (_gate)
        {
            var q = _queues.FirstOrDefault(x => x.Id == id);
            if (q is null) return;
            _queues.Remove(q);
            moved = _items.Where(i => i.QueueId == id).ToList();
            foreach (var i in moved) i.QueueId = DownloadQueue.MainId;
            _dirty = true;
        }
        QueuesChanged?.Invoke();
        foreach (var i in moved) ItemChanged?.Invoke(i);
    }

    public void UpdateQueue(DownloadQueue queue)
    {
        lock (_gate) _dirty = true;
        QueuesChanged?.Invoke();
        Pump();
    }

    public void MoveToQueue(string id, string queueId)
    {
        DownloadItem? item;
        lock (_gate)
        {
            item = _items.FirstOrDefault(i => i.Id == id);
            if (item is null || _queues.All(q => q.Id != queueId)) return;
            item.QueueId = queueId;
            _dirty = true;
        }
        ItemChanged?.Invoke(item);
        Pump();
    }

    /// <summary>Starts the queue: every unfinished file in it waits for a slot.</summary>
    public void StartQueue(string id)
    {
        List<DownloadItem> changed = new();
        lock (_gate)
        {
            var q = _queues.FirstOrDefault(x => x.Id == id);
            if (q is null) return;
            if (!q.Running) q.DoneThisRun = 0;
            q.Running = true;
            foreach (var i in _items)
            {
                if (i.QueueId != id || i.IsFinished || _running.ContainsKey(i.Id) || i.Status == DownloadStatus.Queued) continue;
                i.Status = DownloadStatus.Queued;
                i.Error = null;
                i.Attempts = 0;
                i.NextRetryAt = null;
                changed.Add(i);
            }
            _dirty = true;
        }
        QueuesChanged?.Invoke();
        foreach (var i in changed) ItemChanged?.Invoke(i);
        Pump();
        CheckQueuesFinished();
    }

    /// <summary>Stops the queue and every file of it that was started by the queue (not ones started by hand).</summary>
    public void StopQueue(string id)
    {
        List<DownloadItem> changed = new();
        lock (_gate)
        {
            var q = _queues.FirstOrDefault(x => x.Id == id);
            if (q is null) return;
            q.Running = false;
            foreach (var i in _items)
            {
                if (i.QueueId != id || i.StartRequested) continue;
                if (_running.TryGetValue(i.Id, out var r))
                {
                    r.StatusAfterCancel = DownloadStatus.Stopped;
                    r.Cts.Cancel();
                }
                else if (i.Status is DownloadStatus.Queued or DownloadStatus.Retrying)
                {
                    i.Status = DownloadStatus.Stopped;
                    i.NextRetryAt = null;
                    changed.Add(i);
                }
            }
            _dirty = true;
        }
        QueuesChanged?.Invoke();
        foreach (var i in changed) ItemChanged?.Invoke(i);
    }

    private void CheckQueuesFinished()
    {
        List<DownloadQueue> finished = new();
        lock (_gate)
        {
            foreach (var q in _queues)
            {
                if (!q.Running) continue;
                bool pending = _items.Any(i => i.QueueId == q.Id && !i.StartRequested
                    && (i.Status is DownloadStatus.Queued or DownloadStatus.Retrying || _running.ContainsKey(i.Id)));
                if (!pending)
                {
                    q.Running = false;
                    finished.Add(q);
                    _dirty = true;
                }
            }
        }
        if (finished.Count == 0) return;
        QueuesChanged?.Invoke();
        foreach (var q in finished) QueueFinished?.Invoke(q);
    }

    // ------------------------------------------------------------------ running

    /// <summary>Starts waiting downloads while there are free slots.</summary>
    private void Pump()
    {
        List<DownloadItem> started = new();
        lock (_gate)
        {
            int cap = Settings.MaxConcurrentClamped;
            // Files started by hand go first, then queued files in list order.
            var waiting = _items.Where(i => i.Status == DownloadStatus.Queued && !_running.ContainsKey(i.Id) && !_moving.ContainsKey(i.Id))
                                .OrderByDescending(i => i.StartRequested).ToList();
            foreach (var item in waiting)
            {
                if (_running.Count >= cap) break;
                if (!item.StartRequested)
                {
                    var q = _queues.FirstOrDefault(x => x.Id == item.QueueId);
                    if (q is null || !q.Running) continue;
                    if (q.MaxConcurrent > 0)
                    {
                        int inQueue = _running.Values.Count(r => r.Item.QueueId == q.Id && !r.Item.StartRequested);
                        if (inQueue >= q.MaxConcurrent) continue;
                    }
                }
                StartLocked(item);
                started.Add(item);
            }
        }
        foreach (var i in started) ItemChanged?.Invoke(i);
    }

    private void StartLocked(DownloadItem item)
    {
        var limiter = new SpeedLimiter(_time) { Rate = item.SpeedLimit };
        var options = new DownloadOptions
        {
            Connections = item.MaxConnections > 0 ? Math.Clamp(item.MaxConnections, 1, 32) : Settings.ConnectionsClamped,
            MinSegmentSize = BaseOptions.MinSegmentSize,
            ConnectionRetries = BaseOptions.ConnectionRetries,
            ReadTimeout = BaseOptions.ReadTimeout,
            ConnectionRetryDelay = BaseOptions.ConnectionRetryDelay,
        };
        var dl = CreateDownloader(item, options, limiter);
        dl.StatusChanged += i => ItemChanged?.Invoke(i);
        long bytes;
        lock (item.SyncRoot) bytes = item.DownloadedBytes;
        var run = new Running(item, dl, limiter, bytes, _time.GetTimestamp());
        item.Status = DownloadStatus.Connecting;
        item.Speed = 0;
        _running[item.Id] = run;
        run.Task = Task.Run(() => RunAsync(run));
    }

    /// <summary>The engine for an item, by the kind of its address.</summary>
    private IDownloader CreateDownloader(DownloadItem item, DownloadOptions options, SpeedLimiter limiter)
    {
        if (item.Kind == DownloadKind.Torrent)
            return TorrentEngine?.CreateDownloader(item, i => ItemChanged?.Invoke(i))
                   ?? throw new DownloadException("Torrent support is not available in this build", false);
        if (item.Kind == DownloadKind.Video)
            return new VideoDownloader(item, VideoTools, () => MinPositive(item.SpeedLimit, Settings.GlobalLimitBytes), _time);
        IRangeSource source = Uri.TryCreate(item.Url, UriKind.Absolute, out var u) && u.Scheme is "ftp" or "ftps"
            ? new FtpSource(item, FtpOptions, LoginOf(item))
            : new HttpSource(_http, item, LoginOf(item));
        return new SegmentedDownloader(source, item, options, [_global, limiter], ReserveName, _time);
    }

    /// <summary>Lists the files of an open directory (web folder listing or FTP folder).</summary>
    public Task<ScanResult> ScanFolderAsync(Uri folder, ScanOptions options, IProgress<ScanProgress>? progress, CancellationToken ct)
        => new DirectoryScanner(_http, FtpOptions).ScanAsync(folder, options, progress, ct);

    /// <summary>Torrent support, plugged in by the app (null = no torrents).</summary>
    public ITorrentEngine? TorrentEngine { get; set; }

    /// <summary>yt-dlp and ffmpeg (found next to SwiftGet.exe or on PATH).</summary>
    public VideoTools VideoTools { get; set; } = VideoTools.Find();

    public Task<VideoInfo> ProbeVideoAsync(string url, string? referrer, CancellationToken ct)
        => VideoProbe.GetInfoAsync(VideoTools, url, referrer, ct);

    private static long MinPositive(long a, long b) => a > 0 && b > 0 ? Math.Min(a, b) : Math.Max(a, b);

    /// <summary>FTP settings (tests accept the test server's self-signed certificate here).</summary>
    public FtpOptions FtpOptions { get; set; } = new();

    private async Task RunAsync(Running run)
    {
        var item = run.Item;
        Exception? error = null;
        bool cancelled = false;
        try
        {
            await run.Downloader.RunAsync(run.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Cts.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception e)
        {
            error = e;
        }

        bool completed = false, byHand = false, failed = false, hidden;
        lock (_gate)
        {
            _running.Remove(item.Id);
            item.Speed = 0;
            item.ActiveConnections = 0;
            if (cancelled)
            {
                item.Status = run.StatusAfterCancel;
            }
            else if (error is not null)
            {
                var d = DownloadException.From(error);
                item.Error = d.Message;
                long now;
                lock (item.SyncRoot) now = item.DownloadedBytes;
                // A run that got somewhere counts as a fresh start, so long downloads survive many short outages.
                item.Attempts = now > run.StartBytes ? 1 : item.Attempts + 1;
                if (d.Transient && item.Attempts <= Settings.MaxRetries)
                {
                    item.Status = DownloadStatus.Retrying;
                    item.NextRetryAt = _time.GetLocalNow() + RetryDelay(item.Attempts);
                }
                else
                {
                    item.Status = DownloadStatus.Error;
                    item.NextRetryAt = null;
                    item.StartRequested = false;
                    failed = true;
                }
            }
            else
            {
                byHand = item.StartRequested;
                item.StartRequested = false;
                completed = true;
                if (!byHand && _queues.FirstOrDefault(q => q.Id == item.QueueId) is { } queue) queue.DoneThisRun++;
            }
            hidden = item.Hidden;
            if (hidden) (item.FinishedHidden, completed, failed) = (completed, false, false);
            _dirty = true;
        }
        ItemChanged?.Invoke(item);
        if (completed) DownloadCompleted?.Invoke(item, byHand);
        if (failed) DownloadFailed?.Invoke(item);
        Pump();
        CheckQueuesFinished();
        if (completed || error is not null) TrySave();
    }

    /// <summary>The once-a-second work. Internal so tests can drive it.</summary>
    internal void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var changed = new List<DownloadItem>();
            var toStart = new List<string>();
            var toStop = new List<string>();
            var now = _time.GetLocalNow();
            var ts = _time.GetTimestamp();
            bool saveDue;
            lock (_gate)
            {
                double total = 0;
                foreach (var r in _running.Values)
                {
                    long bytes;
                    lock (r.Item.SyncRoot) bytes = r.Item.DownloadedBytes;
                    var dt = _time.GetElapsedTime(r.LastTs, ts).TotalSeconds;
                    if (dt > 0.2)
                    {
                        var inst = Math.Max(0, bytes - r.LastBytes) / dt;
                        r.Item.Speed = r.Item.Speed <= 0 ? inst : r.Item.Speed * 0.6 + inst * 0.4;
                        r.LastBytes = bytes;
                        r.LastTs = ts;
                    }
                    total += r.Item.Speed;
                    changed.Add(r.Item);
                }
                TotalSpeed = total;

                foreach (var i in _items)
                {
                    if (i.Status == DownloadStatus.Retrying && i.NextRetryAt is { } at && at <= now)
                    {
                        i.Status = DownloadStatus.Queued;
                        i.StartRequested = true;
                        i.NextRetryAt = null;
                        changed.Add(i);
                    }
                }

                var today = DateOnly.FromDateTime(now.DateTime);
                var tod = now.TimeOfDay;
                foreach (var q in _queues)
                {
                    if (!q.ScheduleEnabled || !q.AppliesOn(now.DayOfWeek)) continue;
                    if (q.StartAt is { } start && InWindow(tod, start) && q.LastStartFired != today)
                    {
                        q.LastStartFired = today;
                        toStart.Add(q.Id);
                    }
                    if (q.StopAt is { } stop && InWindow(tod, stop) && q.LastStopFired != today)
                    {
                        q.LastStopFired = today;
                        toStop.Add(q.Id);
                    }
                }

                var sinceSave = _time.GetElapsedTime(_lastSave, ts);
                saveDue = (_dirty && sinceSave > TimeSpan.FromSeconds(3)) || (_running.Count > 0 && sinceSave > TimeSpan.FromSeconds(15));
            }

            foreach (var i in changed) ItemChanged?.Invoke(i);
            foreach (var id in toStop) StopQueue(id);
            foreach (var id in toStart) StartQueue(id);
            Pump();
            if (saveDue) TrySave();
            Ticked?.Invoke();
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    private static bool InWindow(TimeSpan now, TimeSpan at) => now >= at && now < at + TimeSpan.FromMinutes(1);

    private void TrySave()
    {
        try { Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lock (_gate) _dirty = true; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) AtomicFile.Retry(() => File.Delete(path), attempts: 5); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
