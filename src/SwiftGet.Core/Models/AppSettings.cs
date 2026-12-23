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

    public bool ShowProgressWindow { get; set; } = true;
    public bool ShowCompleteDialog { get; set; } = true;
    public bool ShowCategoriesPane { get; set; } = true;
    public string UserAgent { get; set; } = "";

    /// <summary>Saved list column widths, by column key.</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = new();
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
