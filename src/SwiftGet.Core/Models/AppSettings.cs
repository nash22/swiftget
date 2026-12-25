namespace SwiftGet.Core.Models;

public sealed class AppSettings
{
    /// <summary>Root download folder; the categories get sub-folders of it unless overridden.</summary>
    public string DownloadRoot { get; set; } = "";
    /// <summary>Category name → folder, set by "Remember this path for … category".</summary>
    public Dictionary<string, string> CategoryFolders { get; set; } = new();

    public int ConnectionsPerDownload { get; set; } = 8;
    public int MaxConcurrentDownloads { get; set; } = 3;
    /// <summary>How many times a download that failed with a network error is tried again; 0 = never.</summary>
    public int MaxRetries { get; set; } = 5;

    public bool SpeedLimiterEnabled { get; set; }
    /// <summary>KB/s, used when the limiter is on.</summary>
    public long SpeedLimitKBps { get; set; } = 1024;

    /// <summary>Start downloading as soon as the File Info window opens, while the user still picks a folder.</summary>
    public bool DownloadWhileInfo { get; set; } = true;
    public List<SiteLogin> SiteLogins { get; set; } = new();

    public bool ShowProgressWindow { get; set; } = true;
    public bool ShowCompleteDialog { get; set; } = true;
    public bool ShowCategoriesPane { get; set; } = true;
    public string UserAgent { get; set; } = "";

    // ---- General
    /// <summary>Closing the window keeps SwiftGet running in the notification area (tray).</summary>
    public bool CloseToTray { get; set; } = true;
    /// <summary>A copied link to a file of a captured type opens the Add dialog.</summary>
    public bool MonitorClipboard { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    /// <summary>The "still running in the notification area" note was shown once.</summary>
    public bool TrayHintShown { get; set; }

    // ---- Browser integration (sent to the extension as its capture rules)
    public bool CaptureEnabled { get; set; } = true;
    /// <summary>Extensions, separated by spaces; "r0*" matches r00, r01…</summary>
    public string CaptureTypes { get; set; } = Integration.CaptureRules.DefaultTypes;
    public int CaptureMinKB { get; set; }
    /// <summary>Sites whose downloads stay in the browser, separated by spaces or commas.</summary>
    public string CaptureExcludeSites { get; set; } = "";
    /// <summary>Torrents seed until they have uploaded this many times their size (0 = no seeding).</summary>
    public double TorrentSeedRatio { get; set; } = 1.0;
    /// <summary>KB/s for all torrent uploads together; 0 = no limit.</summary>
    public long TorrentUploadLimitKBps { get; set; }

    /// <summary>The "Download video" button the extension adds to video pages.</summary>
    public bool CaptureVideoButton { get; set; } = true;

    /// <summary>"System" (follow Windows), "Light" or "Dark". Applied when SwiftGet starts.</summary>
    public string Theme { get; set; } = "System";

    /// <summary>Saved list column widths, by column key.</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = new();
    /// <summary>Columns in the order the user put them (keys); empty = the usual order.</summary>
    public List<string> ColumnOrder { get; set; } = new();
    public List<string> HiddenColumns { get; set; } = new();
    public string SortColumn { get; set; } = "";
    public bool SortDescending { get; set; }

    public string FolderFor(string category)
    {
        if (CategoryFolders.TryGetValue(category, out var f) && !string.IsNullOrWhiteSpace(f)) return f;
        return category == Categories.General ? DownloadRoot : Path.Combine(DownloadRoot, category);
    }

    public int ConnectionsClamped => Math.Clamp(ConnectionsPerDownload, 1, 32);
    public int MaxConcurrentClamped => Math.Clamp(MaxConcurrentDownloads, 1, 20);
    public long GlobalLimitBytes => SpeedLimiterEnabled ? Math.Max(1, SpeedLimitKBps) * 1024 : 0;
}
