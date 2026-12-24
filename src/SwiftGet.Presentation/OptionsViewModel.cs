using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;

namespace SwiftGet.Presentation;

public sealed class CategoryFolderViewModel(string category, string folder) : ObservableObject
{
    private string _folder = folder;
    public string Category { get; } = category;
    public string Folder { get => _folder; set => Set(ref _folder, value); }
}

/// <summary>The Options dialog. Edits a copy; <see cref="Save"/> applies it.</summary>
public sealed class OptionsViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private double _connections, _maxConcurrent, _maxRetries, _limitKBps;
    private bool _limiterOn, _showProgress, _showComplete, _closeToTray, _clipboard, _notifications, _capture;
    private string _captureTypes, _excludeSites;
    private double _minKB, _seedRatio, _uploadKB;
    private bool _videoButton, _startWithWindows, _opensTorrents;
    private int _themeIndex;
    private readonly bool _startedWithWindows, _openedTorrents;
    private readonly WindowsShell? _shell;
    private string _root, _userAgent;

    /// <param name="shell">Start with Windows and file types (Windows only; null hides them).</param>
    public OptionsViewModel(DownloadManager mgr, WindowsShell? shell = null)
    {
        _mgr = mgr;
        _shell = shell;
        _themeIndex = Math.Max(0, Themes.ToList().FindIndex(t => t.Equals(mgr.Settings.Theme, StringComparison.OrdinalIgnoreCase)));
        try
        {
            _startWithWindows = _startedWithWindows = shell?.StartWithWindows ?? false;
            _opensTorrents = _openedTorrents = shell?.OpensTorrents ?? false;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        var s = mgr.Settings;
        _connections = s.ConnectionsClamped;
        _maxConcurrent = s.MaxConcurrentClamped;
        _maxRetries = s.MaxRetries;
        _limiterOn = s.SpeedLimiterEnabled;
        _limitKBps = s.SpeedLimitKBps;
        _showProgress = s.ShowProgressWindow;
        _showComplete = s.ShowCompleteDialog;
        _root = s.DownloadRoot;
        _userAgent = s.UserAgent;
        _closeToTray = s.CloseToTray;
        _clipboard = s.MonitorClipboard;
        _notifications = s.ShowNotifications;
        _capture = s.CaptureEnabled;
        _captureTypes = s.CaptureTypes;
        _excludeSites = s.CaptureExcludeSites;
        _minKB = s.CaptureMinKB;
        _seedRatio = s.TorrentSeedRatio;
        _uploadKB = s.TorrentUploadLimitKBps;
        _videoButton = s.CaptureVideoButton;
        var tools = mgr.VideoTools;
        VideoStatus = tools.Available
            ? "Video pages: yt-dlp found" + (tools.Ffmpeg is null ? " (ffmpeg missing: only single-file qualities)." : ", ffmpeg found.")
            : "Video pages: yt-dlp not found (it belongs in the Tools folder next to SwiftGet.exe).";
        TorrentStatus = mgr.TorrentEngine is null ? "Torrents: not available in this build." : "Torrents: ready.";
        foreach (var c in Categories.All.Prepend(Categories.General))
            Folders.Add(new CategoryFolderViewModel(c, s.CategoryFolders.TryGetValue(c, out var f) ? f : ""));
    }

    public double ConnectionsPerDownload { get => _connections; set => Set(ref _connections, Clamp(value, 1, 32)); }
    public double MaxConcurrentDownloads { get => _maxConcurrent; set => Set(ref _maxConcurrent, Clamp(value, 1, 20)); }
    public double MaxRetries { get => _maxRetries; set => Set(ref _maxRetries, Clamp(value, 0, 100)); }
    public bool SpeedLimiterEnabled { get => _limiterOn; set => Set(ref _limiterOn, value); }
    public double SpeedLimitKBps { get => _limitKBps; set => Set(ref _limitKBps, Clamp(value, 1, 10_000_000)); }
    public bool ShowProgressWindow { get => _showProgress; set => Set(ref _showProgress, value); }
    public bool ShowCompleteDialog { get => _showComplete; set => Set(ref _showComplete, value); }
    public string DownloadRoot { get => _root; set => Set(ref _root, value); }
    public string UserAgent { get => _userAgent; set => Set(ref _userAgent, value); }
    /// <summary>Per-category folders; empty = "Download root\Category".</summary>
    public ObservableCollection<CategoryFolderViewModel> Folders { get; } = new();

    // ---- General
    public bool CloseToTray { get => _closeToTray; set => Set(ref _closeToTray, value); }
    public bool MonitorClipboard { get => _clipboard; set => Set(ref _clipboard, value); }
    public bool ShowNotifications { get => _notifications; set => Set(ref _notifications, value); }

    /// <summary>Setting values behind <see cref="ThemeIndex"/>, in the order of <see cref="ThemeNames"/>.</summary>
    public static readonly IReadOnlyList<string> Themes = ["System", "Light", "Dark"];
    public IReadOnlyList<string> ThemeNames { get; } = ["Same as Windows", "Light", "Dark"];
    public int ThemeIndex { get => _themeIndex; set => Set(ref _themeIndex, Math.Clamp(value, 0, Themes.Count - 1)); }
    /// <summary>True after Save when the theme changed: it applies once SwiftGet starts again.</summary>
    public bool ThemeChanged { get; private set; }

    public bool HasWindowsShell => _shell is not null;
    public bool StartWithWindows { get => _startWithWindows; set => Set(ref _startWithWindows, value); }
    public bool OpensTorrents { get => _opensTorrents; set => Set(ref _opensTorrents, value); }
    /// <summary>Why a Windows setting could not be changed, after Save (empty when all went well).</summary>
    public string ShellError { get; private set; } = "";

    // ---- Browser integration
    public bool CaptureEnabled { get => _capture; set => Set(ref _capture, value); }
    /// <summary>File types SwiftGet takes over from the browser and the clipboard, separated by spaces.</summary>
    public string CaptureTypes { get => _captureTypes; set => Set(ref _captureTypes, value); }
    public string CaptureExcludeSites { get => _excludeSites; set => Set(ref _excludeSites, value); }
    public double CaptureMinKB { get => _minKB; set => Set(ref _minKB, Clamp(value, 0, 10_000_000)); }
    public void ResetCaptureTypes() => CaptureTypes = Core.Integration.CaptureRules.DefaultTypes;

    /// <summary>Shown in the Browser section: where the extension is and whether the browsers can find SwiftGet.</summary>
    public string ExtensionFolder { get; init; } = "";
    public string BrowserStatus { get; init; } = "";

    // ---- Torrents and videos
    public double TorrentSeedRatio { get => _seedRatio; set => Set(ref _seedRatio, double.IsNaN(value) ? 0 : Math.Clamp(Math.Round(value, 1), 0, 100)); }
    public double TorrentUploadLimitKBps { get => _uploadKB; set => Set(ref _uploadKB, Clamp(value, 0, 10_000_000)); }
    public bool CaptureVideoButton { get => _videoButton; set => Set(ref _videoButton, value); }
    public string VideoStatus { get; }
    public string TorrentStatus { get; }

    public bool Saved { get; private set; }

    private static double Clamp(double v, double lo, double hi) => double.IsNaN(v) ? lo : Math.Clamp(Math.Round(v), lo, hi);

    public void Save()
    {
        var s = _mgr.Settings;
        s.ConnectionsPerDownload = (int)ConnectionsPerDownload;
        s.MaxConcurrentDownloads = (int)MaxConcurrentDownloads;
        s.MaxRetries = (int)MaxRetries;
        s.SpeedLimiterEnabled = SpeedLimiterEnabled;
        s.SpeedLimitKBps = (long)SpeedLimitKBps;
        s.ShowProgressWindow = ShowProgressWindow;
        s.ShowCompleteDialog = ShowCompleteDialog;
        if (!string.IsNullOrWhiteSpace(DownloadRoot)) s.DownloadRoot = DownloadRoot.Trim();
        s.UserAgent = UserAgent.Trim();
        s.CloseToTray = CloseToTray;
        s.MonitorClipboard = MonitorClipboard;
        s.ShowNotifications = ShowNotifications;
        s.CaptureEnabled = CaptureEnabled;
        var types = Core.Integration.CaptureRules.SplitTypes(CaptureTypes);
        s.CaptureTypes = types.Count > 0 ? string.Join(' ', types) : Core.Integration.CaptureRules.DefaultTypes;
        s.CaptureExcludeSites = CaptureExcludeSites.Trim();
        s.CaptureMinKB = (int)CaptureMinKB;
        s.TorrentSeedRatio = TorrentSeedRatio;
        s.TorrentUploadLimitKBps = (long)TorrentUploadLimitKBps;
        s.CaptureVideoButton = CaptureVideoButton;
        ThemeChanged = !string.Equals(s.Theme, Themes[ThemeIndex], StringComparison.OrdinalIgnoreCase);
        s.Theme = Themes[ThemeIndex];
        if (_shell is not null)
        {
            try
            {
                // Only what changed: the registry is shared with the installer and maybe another copy of SwiftGet.
                if (StartWithWindows != _startedWithWindows) _shell.StartWithWindows = StartWithWindows;
                if (OpensTorrents != _openedTorrents) _shell.OpensTorrents = OpensTorrents;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                ShellError = "Windows did not allow the change: " + e.Message;
            }
        }
        foreach (var f in Folders)
        {
            if (string.IsNullOrWhiteSpace(f.Folder)) s.CategoryFolders.Remove(f.Category);
            else s.CategoryFolders[f.Category] = f.Folder.Trim();
        }
        _mgr.ApplySettings();
        try { _mgr.SaveSettings(); } catch (IOException) { }
        Saved = true;
    }
}
