using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;

namespace SwiftGet.Presentation;

public sealed class CategoryFolderViewModel(string category, string folder, string defaultFolder) : ObservableObject
{
    private string _folder = folder, _default = defaultFolder;
    /// <summary>Where files of this category go while <see cref="Folder"/> is empty (shown greyed in the box).</summary>
    public string DefaultFolder { get => _default; set => Set(ref _default, value); }
    public string Category { get; } = category;
    public string Folder { get => _folder; set => Set(ref _folder, value); }
}

/// <summary>One row of Options › Site logins.</summary>
public sealed class SiteLoginRow(SiteLogin? saved = null) : ObservableObject
{
    private readonly string _savedPassword = Core.Storage.Secret.Reveal(saved?.Password);
    private string _site = saved?.Site ?? "", _user = saved?.User ?? "", _password = Core.Storage.Secret.Reveal(saved?.Password);
    public string Site { get => _site; set => Set(ref _site, value); }
    public string User { get => _user; set => Set(ref _user, value); }
    public string Password { get => _password; set => Set(ref _password, value); }

    /// <summary>Null when the row is not filled in. A password that was not touched stays as it was saved.</summary>
    public SiteLogin? ToLogin() => SiteLogin.Normalize(Site).Length == 0 || User.Trim().Length == 0 ? null : new SiteLogin
    {
        Site = SiteLogin.Normalize(Site), User = User.Trim(),
        Password = saved is not null && Password == _savedPassword ? saved.Password : Core.Storage.Secret.Protect(Password),
    };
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
        _whileInfo = s.DownloadWhileInfo;
        foreach (var l in s.SiteLogins) Logins.Add(new SiteLoginRow(l));
        AddLoginCommand = new RelayCommand(() => Logins.Add(new SiteLoginRow()));
        var tools = mgr.VideoTools;
        VideoStatus = tools.Available
            ? "Video pages: yt-dlp found" + (tools.Ffmpeg is null ? " (ffmpeg missing: only single-file qualities)." : ", ffmpeg found.")
            : "Video pages: yt-dlp not found (it belongs in the Tools folder next to SwiftGet.exe).";
        TorrentStatus = mgr.TorrentEngine is null ? "Torrents: not available in this build." : "Torrents: ready.";
        foreach (var c in Categories.All.Prepend(Categories.General))
            Folders.Add(new CategoryFolderViewModel(c, s.CategoryFolders.TryGetValue(c, out var f) ? f : "", DefaultFolder(c)));
    }

    public double ConnectionsPerDownload { get => _connections; set => SetNumber(ref _connections, value, 1, 32); }
    public double MaxConcurrentDownloads { get => _maxConcurrent; set => SetNumber(ref _maxConcurrent, value, 1, 20); }
    private bool _whileInfo;
    /// <summary>Download already while the File Info window is open.</summary>
    public bool DownloadWhileInfo { get => _whileInfo; set => Set(ref _whileInfo, value); }

    public ObservableCollection<SiteLoginRow> Logins { get; } = new();
    public RelayCommand AddLoginCommand { get; }

    public double MaxRetries { get => _maxRetries; set => SetNumber(ref _maxRetries, value, 0, 100); }
    public bool SpeedLimiterEnabled { get => _limiterOn; set => Set(ref _limiterOn, value); }
    public double SpeedLimitKBps { get => _limitKBps; set => SetNumber(ref _limitKBps, value, 1, 10_000_000); }
    public bool ShowProgressWindow { get => _showProgress; set => Set(ref _showProgress, value); }
    public bool ShowCompleteDialog { get => _showComplete; set => Set(ref _showComplete, value); }
    public string DownloadRoot
    {
        get => _root;
        set
        {
            if (!Set(ref _root, value)) return;
            foreach (var f in Folders) f.DefaultFolder = DefaultFolder(f.Category);
        }
    }

    private string DefaultFolder(string category) => category == Categories.General ? _root : Path.Combine(_root, category);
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
    /// <summary>What could not be changed and why, after Save (empty when all went well).</summary>
    public string ShellError { get; private set; } = "";

    // ---- Browser integration
    public bool CaptureEnabled { get => _capture; set => Set(ref _capture, value); }
    /// <summary>File types SwiftGet takes over from the browser and the clipboard, separated by spaces.</summary>
    public string CaptureTypes { get => _captureTypes; set => Set(ref _captureTypes, value); }
    public string CaptureExcludeSites { get => _excludeSites; set => Set(ref _excludeSites, value); }
    public double CaptureMinKB { get => _minKB; set => SetNumber(ref _minKB, value, 0, 10_000_000); }
    public void ResetCaptureTypes() => CaptureTypes = Core.Integration.CaptureRules.DefaultTypes;

    /// <summary>Shown in the Browser section: where the extension is and whether the browsers can find SwiftGet.</summary>
    public string ExtensionFolder { get; init; } = "";
    public string BrowserStatus { get; init; } = "";

    // ---- Torrents and videos
    public double TorrentSeedRatio { get => _seedRatio; set => SetNumber(ref _seedRatio, value, 0, 100, 1); }
    public double TorrentUploadLimitKBps { get => _uploadKB; set => SetNumber(ref _uploadKB, value, 0, 10_000_000); }
    public bool CaptureVideoButton { get => _videoButton; set => Set(ref _videoButton, value); }
    public string VideoStatus { get; }
    public string TorrentStatus { get; }

    public bool Saved { get; private set; }

    public void Save()
    {
        var s = _mgr.Settings;
        s.ConnectionsPerDownload = (int)ConnectionsPerDownload;
        s.MaxConcurrentDownloads = (int)MaxConcurrentDownloads;
        s.MaxRetries = (int)MaxRetries;
        s.SpeedLimiterEnabled = SpeedLimiterEnabled;
        s.SpeedLimitKBps = (long)SpeedLimitKBps;
        s.DownloadWhileInfo = DownloadWhileInfo;
        s.SiteLogins = Logins.Select(l => l.ToLogin()).OfType<SiteLogin>().ToList();
        s.ShowProgressWindow = ShowProgressWindow;
        s.ShowCompleteDialog = ShowCompleteDialog;
        if (IsFolder(DownloadRoot)) s.DownloadRoot = DownloadRoot.Trim();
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
                AddError("Windows did not allow the change: " + e.Message);
            }
        }
        foreach (var f in Folders)
        {
            if (string.IsNullOrWhiteSpace(f.Folder)) s.CategoryFolders.Remove(f.Category);
            else if (IsFolder(f.Folder)) s.CategoryFolders[f.Category] = f.Folder.Trim();
        }
        _mgr.ApplySettings();
        try { _mgr.SaveSettings(); } catch (IOException) { }
        Saved = true;
    }

    /// <summary>A usable folder is a full path (C:\Downloads); anything else keeps the old folder and is reported.</summary>
    private bool IsFolder(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Path.IsPathFullyQualified(path.Trim())) return true;
        AddError($"\"{path.Trim()}\" is not a full folder path (like C:\\Downloads), so that folder was not changed.");
        return false;
    }

    private void AddError(string text) => ShellError = ShellError.Length == 0 ? text : ShellError + "\n" + text;
}
