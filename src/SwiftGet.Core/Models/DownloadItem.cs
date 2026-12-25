using System.Text.Json.Serialization;

namespace SwiftGet.Core.Models;

/// <summary>Where a download is in its life. The names are stored in downloads.json, so only add to the end.</summary>
public enum DownloadStatus
{
    /// <summary>Waiting: either for a free slot (Start was pressed) or for its queue to start.</summary>
    Queued,
    /// <summary>Stopped by the user, or never started ("Download Later" with no queue running).</summary>
    Stopped,
    Connecting,
    Downloading,
    /// <summary>A network error happened; it will be tried again at <see cref="DownloadItem.NextRetryAt"/>.</summary>
    Retrying,
    Verifying,
    Complete,
    Error,
    /// <summary>A video's separate video and audio are being joined (ffmpeg).</summary>
    Merging,
}

/// <summary>What kind of download an item is; decides which engine runs it.</summary>
public enum DownloadKind
{
    /// <summary>HTTP, HTTPS, FTP or FTPS file.</summary>
    File,
    /// <summary>A video page, through yt-dlp.</summary>
    Video,
    /// <summary>A .torrent file or magnet link.</summary>
    Torrent,
}

/// <summary>One byte range of the file. <see cref="End"/> is inclusive; -1 means "until the server stops sending" (size unknown).</summary>
public sealed class Segment
{
    public long Start { get; set; }
    public long End { get; set; }
    /// <summary>The next byte to write. The segment is finished when Position &gt; End.</summary>
    public long Position { get; set; }

    [JsonIgnore] public bool Claimed { get; set; }
    [JsonIgnore] public string State { get; set; } = "";

    [JsonIgnore] public long Remaining => End < 0 ? long.MaxValue : Math.Max(0, End - Position + 1);
    [JsonIgnore] public bool IsDone => End >= 0 && Position > End;
    [JsonIgnore] public long Done => Position - Start;
}

/// <summary>
/// A download in the list. The engine updates it from worker threads; readers on other threads
/// may see a slightly stale value, never a torn one (all counters are 64-bit and the process is 64-bit).
/// Use <see cref="SyncRoot"/> for anything that touches <see cref="Segments"/>.
/// </summary>
public sealed class DownloadItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string? Referrer { get; set; }
    public string? Cookies { get; set; }
    public string? UserAgent { get; set; }
    /// <summary>This download's own login; null = the site's login from Options, if there is one.</summary>
    public string? User { get; set; }
    /// <summary>Encrypted, see <see cref="Storage.Secret"/>.</summary>
    public string? Password { get; set; }

    public string FileName { get; set; } = "";
    public string Directory { get; set; } = "";
    public string Category { get; set; } = Categories.General;
    public string Description { get; set; } = "";
    public string QueueId { get; set; } = DownloadQueue.MainId;
    public DownloadKind Kind { get; set; } = DownloadKind.File;
    /// <summary>yt-dlp format selector of a video ("bv*[height&lt;=1080]+ba/b").</summary>
    public string? VideoFormat { get; set; }
    /// <summary>Indexes of the torrent files to download; null = all.</summary>
    public List<int>? TorrentFiles { get; set; }
    /// <summary>Keep seeding until uploaded = ratio × size (0 = stop when done).</summary>
    public double SeedRatio { get; set; }

    public DownloadStatus Status { get; set; } = DownloadStatus.Stopped;
    public long TotalBytes { get; set; } = -1;
    public long DownloadedBytes { get; set; }
    public bool Resumable { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<Segment> Segments { get; set; } = new();

    /// <summary>0 = use the setting.</summary>
    public int MaxConnections { get; set; }
    /// <summary>Bytes per second; 0 = no limit for this file.</summary>
    public long SpeedLimit { get; set; }
    /// <summary>Optional "sha256:hex", "md5:hex", or bare hex (algorithm taken from the length).</summary>
    public string? ExpectedChecksum { get; set; }

    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? LastTryAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }

    public bool OpenWhenDone { get; set; }
    public bool OpenFolderWhenDone { get; set; }

    // ---- runtime only ----
    /// <summary>Downloading behind an open "Download File Info" window: not in the list and not saved until the user says so.</summary>
    [JsonIgnore] public bool Hidden { get; set; }
    /// <summary>It finished while <see cref="Hidden"/>; the "complete" event is raised once it is in the list.</summary>
    [JsonIgnore] internal bool FinishedHidden { get; set; }
    [JsonIgnore] public object SyncRoot { get; } = new();
    /// <summary>True when Start was pressed for this file, so it runs even if its queue is not running.</summary>
    [JsonIgnore] public bool StartRequested { get; set; }
    /// <summary>Smoothed bytes per second.</summary>
    [JsonIgnore] public double Speed { get; set; }
    [JsonIgnore] public int ActiveConnections { get; set; }
    /// <summary>A finished torrent still uploading to others.</summary>
    [JsonIgnore] public bool Seeding { get; set; }
    [JsonIgnore] public double UploadSpeed { get; set; }

    [JsonIgnore] public string FullPath => Path.Combine(Directory, FileName);
    [JsonIgnore] public string PartPath => FullPath + ".sgpart";

    [JsonIgnore]
    public double Progress => TotalBytes > 0 ? Math.Clamp((double)DownloadedBytes / TotalBytes, 0, 1)
                            : Status == DownloadStatus.Complete ? 1 : 0;

    [JsonIgnore]
    public bool IsActive => Status is DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying or DownloadStatus.Merging;

    [JsonIgnore] public bool IsFinished => Status == DownloadStatus.Complete;

    /// <summary>Seconds left at the current speed, or null when unknown.</summary>
    [JsonIgnore]
    public double? SecondsLeft => TotalBytes > 0 && Speed > 1 && Status == DownloadStatus.Downloading
        ? (TotalBytes - DownloadedBytes) / Speed : null;

    /// <summary>A consistent copy for saving to disk while workers keep running.</summary>
    public DownloadItem CloneForSave()
    {
        lock (SyncRoot)
        {
            var copy = (DownloadItem)MemberwiseClone();
            copy.Segments = Segments.Select(s => new Segment { Start = s.Start, End = s.End, Position = s.Position }).ToList();
            return copy;
        }
    }

    /// <summary>A copy of the segments, taken under the lock, for display.</summary>
    public IReadOnlyList<SegmentSnapshot> SnapshotSegments()
    {
        lock (SyncRoot)
            return Segments.Select(s => new SegmentSnapshot(s.Start, s.End, s.Position, s.Claimed, s.State)).ToList();
    }
}

public readonly record struct SegmentSnapshot(long Start, long End, long Position, bool Active, string State)
{
    public long Done => Position - Start;
    public bool IsDone => End >= 0 && Position > End;
}
