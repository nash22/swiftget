using SwiftGet.Core.Models;

namespace SwiftGet.Core.Engine;

public sealed record TorrentFileInfo(int Index, string Path, long Size);

/// <summary>What a torrent contains. <see cref="CachedTorrentPath"/> is a saved copy of its .torrent data.</summary>
public sealed record TorrentMetadata(string Name, string InfoHash, long TotalSize, IReadOnlyList<TorrentFileInfo> Files, string CachedTorrentPath);

/// <summary>
/// Torrent support. The app plugs in an implementation (SwiftGet.Torrents, built on MonoTorrent); the core only
/// knows this interface, so everything around torrents (the dialog, file choice, seeding display) is testable on its own.
/// </summary>
public interface ITorrentEngine : IAsyncDisposable
{
    /// <summary>
    /// Reads a torrent: a magnet link (its file list comes from peers and can take a while), a .torrent file path,
    /// or an http(s) address of a .torrent file.
    /// </summary>
    Task<TorrentMetadata> ReadAsync(string source, CancellationToken ct);

    /// <summary>
    /// The downloader for a torrent item. It returns when the chosen files are complete; seeding then goes on in
    /// the engine until the item's ratio is reached. <paramref name="changed"/> reports seeding progress.
    /// </summary>
    IDownloader CreateDownloader(DownloadItem item, Action<DownloadItem> changed);

    /// <summary>Stops seeding a finished torrent.</summary>
    Task StopSeedingAsync(DownloadItem item);

    /// <summary>Forgets a torrent; with <paramref name="deleteFiles"/> its downloaded files go too.</summary>
    Task RemoveAsync(DownloadItem item, bool deleteFiles);

    /// <summary>Total limits for all torrents, bytes per second (0 = none).</summary>
    Task ApplyLimitsAsync(long downloadBps, long uploadBps);
}
