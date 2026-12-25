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

    public IReadOnlyList<DownloadItem> Items { get { lock (_gate) return _items.ToList(); } }
    public IReadOnlyList<DownloadQueue> Queues { get { lock (_gate) return _queues.ToList(); } }

    public DownloadItem? Get(string id) { lock (_gate) return _items.FirstOrDefault(i => i.Id == id); }
    public DownloadQueue? GetQueue(string id) { lock (_gate) return _queues.FirstOrDefault(q => q.Id == id); }

    /// <summary>The download with this address, however it is written ("Big%20Film" and "Big Film" are the same).</summary>
    public DownloadItem? FindByUrl(string url)
    {
        var key = UrlKey(url);
        lock (_gate) return _items.FirstOrDefault(i => string.Equals(UrlKey(i.Url), key, StringComparison.Ordinal));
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
                Items = _items.Select(i => i.CloneForSave()).ToList(),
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
    public Task<ProbeResult> ProbeAsync(string url, string? referrer = null, string? cookies = null, CancellationToken ct = default)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "ftp" or "ftps"
            ? new FtpSource(new DownloadItem { Url = url }, FtpOptions).ProbeAsync(ct)
            : Prober.ProbeAsync(_http, new RequestInfo(url, referrer, cookies, NullIfEmpty(Settings.UserAgent)), ct);

    public DownloadItem Add(AddRequest r)
    {
        if (!Uri.TryCreate(r.Url.Trim(), UriKind.Absolute, out var uri)
            || !(uri.Scheme is "http" or "https" or "ftp" or "ftps" || (r.Kind == DownloadKind.Torrent && uri.Scheme is "magnet" or "file")))
            throw new ArgumentException("Not a valid http, https, ftp or ftps address", nameof(r));

        var guessName = string.IsNullOrWhiteSpace(r.FileName) ? FileNames.FromUrl(uri) : FileNames.Sanitize(r.FileName);
        var category = string.IsNullOrWhiteSpace(r.Category) ? Categories.Detect(guessName) : r.Category!;
        var item = new DownloadItem
        {
            Url = uri.ToString(),
            Referrer = NullIfEmpty(r.Referrer),
            Cookies = NullIfEmpty(r.Cookies),
            UserAgent = NullIfEmpty(r.UserAgent) ?? NullIfEmpty(Settings.UserAgent),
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
        ItemAdded?.Invoke(item);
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
            else if (!string.IsNullOrEmpty(item.FileName))
            {
                TryDelete(item.PartPath);
                if (deleteFiles) TryDelete(item.FullPath);
            }
            ItemRemoved?.Invoke(item);
        }
        Pump();
        CheckQueuesFinished();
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
            var waiting = _items.Where(i => i.Status == DownloadStatus.Queued && !_running.ContainsKey(i.Id))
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
            ? new FtpSource(item, FtpOptions)
            : new HttpSource(_http, item);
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

        bool completed = false, byHand = false, failed = false;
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
            }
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
