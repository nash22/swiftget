using System.Collections.Concurrent;
using MonoTorrent;
using MonoTorrent.Client;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Torrents;

/// <summary>
/// <see cref="ITorrentEngine"/> on MonoTorrent: one ClientEngine for the app, with DHT, port forwarding (UPnP/NAT-PMP),
/// resume data and magnet metadata kept in the data folder.
/// </summary>
public sealed class MonoTorrentEngine : ITorrentEngine
{
    private readonly ClientEngine _engine;
    private readonly string _torrentsDir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly ConcurrentDictionary<string, TorrentManager> _managers = new();
    private readonly ConcurrentDictionary<string, (DownloadItem Item, Action<DownloadItem> Changed)> _seeding = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _seedLoop;

    public MonoTorrentEngine(string dataDir, long downloadBps = 0, long uploadBps = 0)
    {
        _torrentsDir = Path.Combine(dataDir, "torrents");
        Directory.CreateDirectory(_torrentsDir);
        var settings = new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(dataDir, "torrent-cache"),
            AllowPortForwarding = true,
            AutoSaveLoadDhtCache = true,
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            MaximumDownloadRate = Rate(downloadBps),
            MaximumUploadRate = Rate(uploadBps),
        }.ToSettings();
        _engine = new ClientEngine(settings);
        _seedLoop = Task.Run(SeedLoopAsync);
    }

    private static int Rate(long bps) => (int)Math.Clamp(bps, 0, int.MaxValue);

    // ---------------------------------------------------------------- reading

    public async Task<TorrentMetadata> ReadAsync(string source, CancellationToken ct)
    {
        var s = source.Trim();
        Torrent torrent;
        byte[] raw;
        try
        {
            if (s.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
            {
                var magnet = MagnetLink.Parse(s);
                raw = Bytes(await _engine.DownloadMetadataAsync(magnet, ct).ConfigureAwait(false));
            }
            else if (Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            {
                raw = await _http.GetByteArrayAsync(u, ct).ConfigureAwait(false);
            }
            else
            {
                var path = Uri.TryCreate(s, UriKind.Absolute, out var f) && f.IsFile ? f.LocalPath : s;
                raw = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            }
            using var ms = new MemoryStream(raw);
            torrent = Torrent.Load(ms);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is not DownloadException)
        {
            throw new DownloadException("Could not read the torrent: " + e.Message, false, e);
        }

        var hash = torrent.InfoHashes.V1OrV2.ToHex();
        var cached = Path.Combine(_torrentsDir, hash + ".torrent");
        // Keep a copy, so the download does not depend on the original file or on asking peers again.
        if (!File.Exists(cached)) await File.WriteAllBytesAsync(cached, raw, ct).ConfigureAwait(false);
        var files = torrent.Files.Select((f, i) => new TorrentFileInfo(i, Combine(torrent, f.Path), f.Length)).ToList();
        return new TorrentMetadata(torrent.Name, hash, torrent.Size, files, cached);
    }

    // MonoTorrent's metadata download returns either a byte[] or a ReadOnlyMemory<byte>, depending on the version.
    private static byte[] Bytes(byte[] b) => b;
    private static byte[] Bytes(ReadOnlyMemory<byte> m) => m.ToArray();

    /// <summary>Multi-file torrents are saved in a folder named after the torrent.</summary>
    private static string Combine(Torrent t, string path) => t.Files.Count > 1 ? t.Name + "/" + path : path;

    // ---------------------------------------------------------------- downloading

    public IDownloader CreateDownloader(DownloadItem item, Action<DownloadItem> changed) => new Downloader(this, item, changed);

    private async Task<TorrentManager> ManagerForAsync(DownloadItem item, CancellationToken ct)
    {
        // Added from the API, the console tool or the command line: a magnet or a .torrent on the web. Fetch it once;
        // from then on the item points at the cached copy, like one added through the Add torrent dialog.
        if (!Uri.TryCreate(item.Url, UriKind.Absolute, out var u) || !u.IsFile)
        {
            var meta = await ReadAsync(item.Url, ct).ConfigureAwait(false);
            lock (item.SyncRoot)
            {
                item.Url = new Uri(meta.CachedTorrentPath).AbsoluteUri;
                if (string.IsNullOrEmpty(item.FileName)) item.FileName = meta.Name;
                if (item.TotalBytes <= 0) item.TotalBytes = meta.TotalSize;
            }
        }
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_managers.TryGetValue(item.Id, out var m)) return m;
            var path = new Uri(item.Url).LocalPath;
            var torrent = await Torrent.LoadAsync(path).ConfigureAwait(false);
            Directory.CreateDirectory(item.Directory);
            m = await _engine.AddAsync(torrent, item.Directory).ConfigureAwait(false);
            _managers[item.Id] = m;
            return m;
        }
        finally
        {
            _lock.Release();
        }
    }

    private sealed class Downloader(MonoTorrentEngine owner, DownloadItem item, Action<DownloadItem> changed) : IDownloader
    {
        public event Action<DownloadItem>? StatusChanged;

        private void SetStatus(DownloadStatus s)
        {
            if (item.Status == s) return;
            item.Status = s;
            StatusChanged?.Invoke(item);
        }

        public async Task RunAsync(CancellationToken ct)
        {
            item.Error = null;
            item.LastTryAt = DateTimeOffset.Now;
            SetStatus(DownloadStatus.Connecting);
            TorrentManager m;
            try { m = await owner.ManagerForAsync(item, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new DownloadException("Could not open the torrent: " + e.Message, false, e);
            }

            var wanted = item.TorrentFiles is { Count: > 0 } list ? list.ToHashSet() : null;
            for (int i = 0; i < m.Files.Count; i++)
                await m.SetFilePriorityAsync(m.Files[i], wanted is null || wanted.Contains(i) ? Priority.Normal : Priority.DoNotDownload)
                    .ConfigureAwait(false);
            await m.StartAsync().ConfigureAwait(false);

            try
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (m.State == TorrentState.Error)
                        throw new DownloadException("Torrent error: " + (m.Error?.Exception?.Message ?? "unknown"), true);

                    long total = 0, have = 0;
                    for (int i = 0; i < m.Files.Count; i++)
                    {
                        var f = m.Files[i];
                        if (f.Priority == Priority.DoNotDownload) continue;
                        total += f.Length;
                        have += (long)(f.BitField.PercentComplete / 100.0 * f.Length);
                    }
                    lock (item.SyncRoot)
                    {
                        item.TotalBytes = total;
                        item.DownloadedBytes = Math.Min(have, total);
                        item.ActiveConnections = m.OpenConnections;
                    }
                    SetStatus(m.State == TorrentState.Hashing ? DownloadStatus.Verifying : DownloadStatus.Downloading);
                    if (total > 0 && have >= total) break;
                    await Task.Delay(500, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                await m.StopAsync().ConfigureAwait(false);
                throw;
            }

            lock (item.SyncRoot)
            {
                item.ActiveConnections = 0;
                item.CompletedAt = DateTimeOffset.Now;
                item.Attempts = 0;
                item.Seeding = item.SeedRatio > 0;
            }
            if (item.Seeding) owner._seeding[item.Id] = (item, changed);
            else await m.StopAsync().ConfigureAwait(false);
            SetStatus(DownloadStatus.Complete);
        }
    }

    /// <summary>Every 2 seconds: upload speed of seeding torrents; stop each once it reached its ratio.</summary>
    private async Task SeedLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(2000, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            foreach (var (id, (item, changed)) in _seeding.ToList())
            {
                if (!_managers.TryGetValue(id, out var m)) { _seeding.TryRemove(id, out _); continue; }
                item.UploadSpeed = m.Monitor.UploadRate;
                var size = Math.Max(1, item.TotalBytes);
                if ((double)m.Monitor.DataBytesSent / size >= item.SeedRatio)
                {
                    await StopSeedingAsync(item).ConfigureAwait(false);
                    continue;
                }
                changed(item);
            }
        }
    }

    public async Task StopSeedingAsync(DownloadItem item)
    {
        if (_seeding.TryRemove(item.Id, out var entry) && _managers.TryGetValue(item.Id, out var m))
            await m.StopAsync().ConfigureAwait(false);
        item.Seeding = false;
        item.UploadSpeed = 0;
        entry.Changed?.Invoke(item);
    }

    public async Task RemoveAsync(DownloadItem item, bool deleteFiles)
    {
        _seeding.TryRemove(item.Id, out _);
        if (!_managers.TryRemove(item.Id, out var m)) return;
        if (m.State != TorrentState.Stopped) await m.StopAsync().ConfigureAwait(false);
        await _engine.RemoveAsync(m, deleteFiles ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly).ConfigureAwait(false);
    }

    public async Task ApplyLimitsAsync(long downloadBps, long uploadBps)
    {
        var b = new EngineSettingsBuilder(_engine.Settings)
        {
            MaximumDownloadRate = Rate(downloadBps),
            MaximumUploadRate = Rate(uploadBps),
        };
        await _engine.UpdateSettingsAsync(b.ToSettings()).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _seedLoop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        foreach (var m in _managers.Values.ToList())
        {
            try { if (m.State != TorrentState.Stopped) await m.StopAsync().ConfigureAwait(false); }
            catch (Exception e) when (e is not OutOfMemoryException) { }
        }
        _engine.Dispose();
        _http.Dispose();
    }
}
