using System.Collections.ObjectModel;
using SwiftGet.Core;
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
    private bool _limiterOn, _showProgress, _showComplete;
    private string _root, _userAgent;

    public OptionsViewModel(DownloadManager mgr)
    {
        _mgr = mgr;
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
