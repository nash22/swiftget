using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

/// <summary>One line of the connections table.</summary>
public sealed class ConnectionRowViewModel : ObservableObject
{
    private string _downloaded = "", _info = "";
    public ConnectionRowViewModel(int number) => Number = number;
    public int Number { get; }
    public string Downloaded { get => _downloaded; set => Set(ref _downloaded, value); }
    public string Info { get => _info; set => Set(ref _info, value); }
}

/// <summary>A piece of the "start positions and progress by connections" bar, as fractions of the file (0..1).</summary>
public readonly record struct SegmentBlock(double Start, double Width, double DoneWidth, bool Active);

/// <summary>
/// The per-download window: status, speed limiter and completion options, the connections bar and table.
/// When the download finishes it turns into the "Download complete" window.
/// </summary>
public sealed class ProgressViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private readonly IShellService _shell;
    private readonly Dictionary<long, (long Done, long Ts)> _segSpeed = new();
    private readonly TimeProvider _time;

    private string _title = "", _statusText = "", _fileSize = "", _downloaded = "", _rate = "", _timeLeft = "",
        _resumable = "", _pauseText = "Pause";
    private double _progress;
    private bool _showDetails = true, _isComplete, _isFailed, _useLimiter;
    private double _limitKBps;
    private IReadOnlyList<SegmentBlock> _blocks = [];

    public ProgressViewModel(DownloadManager mgr, DownloadItem item, IShellService shell, TimeProvider? time = null)
    {
        _mgr = mgr;
        _shell = shell;
        _time = time ?? TimeProvider.System;
        Item = item;
        _useLimiter = item.SpeedLimit > 0;
        _limitKBps = item.SpeedLimit > 0 ? item.SpeedLimit / 1024.0 : 500;
        PauseCommand = new RelayCommand(TogglePause);
        CancelCommand = new RelayCommand(() => { _mgr.Stop(Item.Id); CloseRequested?.Invoke(); });
        ToggleDetailsCommand = new RelayCommand(() => ShowDetails = !ShowDetails);
        OpenCommand = new RelayCommand(() => { _shell.OpenFile(Item.FullPath); CloseRequested?.Invoke(); });
        OpenFolderCommand = new RelayCommand(() => { _shell.ShowInFolder(Item.FullPath); CloseRequested?.Invoke(); });
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke());
        Refresh();
    }

    public DownloadItem Item { get; }
    public string Url => Item.Url;
    private string _fullPath = "";
    /// <summary>Can change at the end, when a file of the same name already existed.</summary>
    public string FullPath { get => _fullPath; private set => Set(ref _fullPath, value); }

    /// <summary>The window asks to be closed (Cancel, Open, Close).</summary>
    public event Action? CloseRequested;

    public RelayCommand PauseCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ToggleDetailsCommand { get; }
    public RelayCommand OpenCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CloseCommand { get; }

    public ObservableCollection<ConnectionRowViewModel> Connections { get; } = new();

    public string Title { get => _title; private set => Set(ref _title, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string FileSizeText { get => _fileSize; private set => Set(ref _fileSize, value); }
    public string DownloadedText { get => _downloaded; private set => Set(ref _downloaded, value); }
    public string RateText { get => _rate; private set => Set(ref _rate, value); }
    public string TimeLeftText { get => _timeLeft; private set => Set(ref _timeLeft, value); }
    public string ResumableText { get => _resumable; private set => Set(ref _resumable, value); }
    public string PauseText { get => _pauseText; private set => Set(ref _pauseText, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public IReadOnlyList<SegmentBlock> Blocks { get => _blocks; private set => Set(ref _blocks, value); }

    public bool ShowDetails
    {
        get => _showDetails;
        set { if (Set(ref _showDetails, value)) Raise(nameof(DetailsButtonText)); }
    }
    public string DetailsButtonText => ShowDetails ? "<< Hide details" : "Show details >>";

    public bool IsComplete { get => _isComplete; private set => Set(ref _isComplete, value); }
    public bool IsFailed { get => _isFailed; private set => Set(ref _isFailed, value); }

    // ---- Speed limiter tab
    public bool UseLimiter
    {
        get => _useLimiter;
        set { if (Set(ref _useLimiter, value)) ApplyLimit(); }
    }
    public double LimitKBps
    {
        get => _limitKBps;
        set
        {
            var before = _limitKBps;
            SetNumber(ref _limitKBps, value, 1, 10_000_000); // an emptied box keeps the limit, it does not switch it off
            if (_limitKBps != before) ApplyLimit();
        }
    }

    private void ApplyLimit() => _mgr.SetSpeedLimit(Item.Id, UseLimiter ? (long)(LimitKBps * 1024) : 0);

    // ---- Options on completion tab
    public bool ShowCompleteDialog
    {
        get => _mgr.Settings.ShowCompleteDialog;
        set { _mgr.Settings.ShowCompleteDialog = value; Raise(); TrySaveSettings(); }
    }
    public bool OpenWhenDone
    {
        get => Item.OpenWhenDone;
        set { Item.OpenWhenDone = value; Raise(); }
    }
    public bool OpenFolderWhenDone
    {
        get => Item.OpenFolderWhenDone;
        set { Item.OpenFolderWhenDone = value; Raise(); }
    }

    private void TrySaveSettings() { try { _mgr.SaveSettings(); } catch (IOException) { } }

    private void TogglePause()
    {
        if (Item.IsActive || Item.Status is DownloadStatus.Queued or DownloadStatus.Retrying) _mgr.Stop(Item.Id);
        else if (!Item.IsFinished) _mgr.Resume(Item.Id);
    }

    /// <summary>Called on the UI thread whenever the download changes (and once a second while it runs).</summary>
    public void Refresh()
    {
        var it = Item;
        long total = it.TotalBytes, done = it.DownloadedBytes;
        double p = it.Progress;
        Progress = p;
        FullPath = it.FullPath;
        IsComplete = it.IsFinished;
        IsFailed = it.Status == DownloadStatus.Error;
        Title = it.IsFinished ? "Download complete"
              : total > 0 ? $"{p * 100:0}% {it.FileName}" : it.FileName;
        StatusText = it.Status switch
        {
            DownloadStatus.Connecting => "Connecting...",
            DownloadStatus.Downloading => it.ActiveConnections > 0 ? "Receiving data..." : "Connecting...",
            DownloadStatus.Verifying => "Checking the file...",
            DownloadStatus.Merging => "Joining video and audio...",
            DownloadStatus.Queued => "Waiting for a free slot",
            DownloadStatus.Retrying => $"{it.Error} – trying again " + (it.NextRetryAt is { } at
                                       ? $"in {Math.Max(1, Math.Ceiling((at - _time.GetLocalNow()).TotalSeconds)):0} sec" : "soon"),
            DownloadStatus.Error => it.Error ?? "Error",
            DownloadStatus.Complete => "Complete",
            _ => "Stopped",
        };
        FileSizeText = total >= 0 ? Format.Size(total) : "Unknown";
        DownloadedText = total > 0 ? $"{Format.Size(done)} ( {p * 100:0.00} % )" : Format.Size(done);
        RateText = it.IsActive ? Format.Rate(it.Speed) : "";
        TimeLeftText = Format.TimeLeft(it.SecondsLeft);
        ResumableText = it.TotalBytes < 0 && it.Segments.Count == 0 ? "Unknown" : it.Resumable ? "Yes" : "No";
        PauseText = it.IsActive || it.Status is DownloadStatus.Queued or DownloadStatus.Retrying ? "Pause" : "Resume";
        PauseCommand.Refresh();
        RefreshConnections();
    }

    private void RefreshConnections()
    {
        var segs = Item.SnapshotSegments();
        long total = Math.Max(1, Item.TotalBytes);
        var blocks = new List<SegmentBlock>(segs.Count);
        long now = _time.GetTimestamp();
        for (int i = 0; i < segs.Count; i++)
        {
            var s = segs[i];
            long end = s.End >= 0 ? s.End : Math.Max(s.Position, s.Start);
            double len = Math.Max(0, end - s.Start + 1);
            blocks.Add(new SegmentBlock((double)s.Start / total, len / total, (double)s.Done / total, s.Active));

            while (Connections.Count <= i) Connections.Add(new ConnectionRowViewModel(Connections.Count + 1));
            var row = Connections[i];
            row.Downloaded = Format.Size(s.Done);
            string speed = "";
            if (_segSpeed.TryGetValue(s.Start, out var prev))
            {
                var dt = _time.GetElapsedTime(prev.Ts, now).TotalSeconds;
                if (dt > 0.3 && s.Active) speed = Format.Rate((s.Done - prev.Done) / dt);
                if (dt > 0.3) _segSpeed[s.Start] = (s.Done, now);
            }
            else _segSpeed[s.Start] = (s.Done, now);
            row.Info = s.IsDone ? "Complete"
                     : s.Active ? (s.State.Length > 0 ? s.State : "Receiving data...") + (speed.Length > 0 && s.State.StartsWith("Receiving", StringComparison.Ordinal) ? " " + speed : "")
                     : s.State.Length > 0 ? s.State : "";
        }
        while (Connections.Count > segs.Count) Connections.RemoveAt(Connections.Count - 1);
        Blocks = blocks;
    }
}
