using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

/// <summary>Icon glyphs (Segoe Fluent Icons) and colours, so the window stays free of logic.</summary>
public static class Glyphs
{
    public const string Download = "\uE896", Upload = "\uE898", Clock = "\uE823", Warning = "\uE7BA", Error = "\uEA39",
        Check = "\uE73E", Pause = "\uE769", Play = "\uE768", Stop = "\uE71A", Delete = "\uE74D", Settings = "\uE713",
        Calendar = "\uE787", Add = "\uE710", Sync = "\uE895", Folder = "\uE8B7", Document = "\uE8A5", Page = "\uE7C3",
        Audio = "\uE8D6", Video = "\uE714", Zip = "\uE7B8", App = "\uECAA", Link = "\uE71B", Torrent = "\uE968";

    public static (string Glyph, string Color) ForCategory(string category) => category switch
    {
        Categories.Programs => (App, "#6B4FBB"),
        Categories.Compressed => (Zip, "#B7862A"),
        Categories.Documents => (Document, "#2B6CB0"),
        Categories.Music => (Audio, "#D9622B"),
        Categories.Video => (Video, "#C42B1C"),
        _ => (Page, "#5F6B7A"),
    };
}

public enum StatusTone { Normal, Active, Warning, Error }

/// <summary>One line of the download list.</summary>
public sealed class DownloadRowViewModel : ObservableObject
{
    private readonly TimeProvider _time;

    public DownloadRowViewModel(DownloadItem item, TimeProvider? time = null)
    {
        Item = item;
        _time = time ?? TimeProvider.System;
        Refresh();
    }

    public DownloadItem Item { get; }
    public string Id => Item.Id;
    /// <summary>The status at the last <see cref="Refresh"/>, to notice changes such as "just failed".</summary>
    public DownloadStatus Status { get; private set; }

    private string _fileName = "", _sizeText = "", _statusText = "", _timeLeft = "", _rate = "", _lastTry = "",
        _description = "", _qGlyph = "", _qColor = "", _iconGlyph = "", _iconColor = "", _tooltip = "";
    private double _progress;
    private StatusTone _tone;
    private bool _isActive, _isFinished, _showProgress;

    public string FileName { get => _fileName; private set => Set(ref _fileName, value); }
    public string SizeText { get => _sizeText; private set => Set(ref _sizeText, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string TimeLeftText { get => _timeLeft; private set => Set(ref _timeLeft, value); }
    public string RateText { get => _rate; private set => Set(ref _rate, value); }
    public string LastTryText { get => _lastTry; private set => Set(ref _lastTry, value); }
    public string DescriptionText { get => _description; private set => Set(ref _description, value); }
    public string QGlyph { get => _qGlyph; private set => Set(ref _qGlyph, value); }
    public string QColor { get => _qColor; private set => Set(ref _qColor, value); }
    public string IconGlyph { get => _iconGlyph; private set => Set(ref _iconGlyph, value); }
    public string IconColor { get => _iconColor; private set => Set(ref _iconColor, value); }
    public string ToolTip { get => _tooltip; private set => Set(ref _tooltip, value); }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    /// <summary>Show the small bar in the Status cell (running or partly downloaded).</summary>
    public bool ShowProgress { get => _showProgress; private set => Set(ref _showProgress, value); }
    public StatusTone Tone { get => _tone; private set => Set(ref _tone, value); }
    public bool IsActive { get => _isActive; private set => Set(ref _isActive, value); }
    public bool IsFinished { get => _isFinished; private set => Set(ref _isFinished, value); }

    public bool CanResume => !Item.IsFinished && !Item.IsActive && Item.Status != DownloadStatus.Queued;
    public bool CanStop => Item.IsActive || Item.Seeding || Item.Status is DownloadStatus.Queued or DownloadStatus.Retrying;

    /// <summary>Re-reads the download; only changed values notify the list.</summary>
    public void Refresh()
    {
        var it = Item;
        var status = it.Status;
        Status = status;
        long total = it.TotalBytes, done = it.DownloadedBytes;
        double progress = it.Progress;

        FileName = string.IsNullOrEmpty(it.FileName) ? (FileNames.FromUrl(new Uri(it.Url)) ?? it.Url) : it.FileName;
        SizeText = total >= 0 ? Format.Size(total) : done > 0 ? Format.Size(done) : "";
        Progress = progress;
        IsActive = it.IsActive;
        IsFinished = it.IsFinished;

        string partial = total > 0 && done > 0 ? Format.Percent(progress) : "";
        (StatusText, Tone) = status switch
        {
            DownloadStatus.Connecting => ("Connecting...", StatusTone.Active),
            DownloadStatus.Downloading => (total > 0 ? Format.Percent(progress) : Format.Size(done), StatusTone.Active),
            DownloadStatus.Verifying => ("Verifying...", StatusTone.Active),
            DownloadStatus.Merging => ("Merging...", StatusTone.Active),
            DownloadStatus.Queued => ("Queued", StatusTone.Normal),
            DownloadStatus.Retrying => (RetryText(it), StatusTone.Warning),
            DownloadStatus.Error => ("Error", StatusTone.Error),
            DownloadStatus.Complete => ("Complete", StatusTone.Normal),
            _ => (partial.Length > 0 ? partial : "Stopped", StatusTone.Normal),
        };
        ShowProgress = status is DownloadStatus.Downloading or DownloadStatus.Connecting && total > 0
                       || status == DownloadStatus.Stopped && partial.Length > 0;

        if (status == DownloadStatus.Complete && it.Seeding)
        {
            // A finished torrent that still uploads to others.
            StatusText = "Seeding";
            Tone = StatusTone.Active;
        }
        TimeLeftText = status == DownloadStatus.Downloading ? Format.TimeLeft(it.SecondsLeft) : "";
        RateText = it.IsActive ? Format.Rate(it.Speed)
                 : it.Seeding && it.UploadSpeed > 0 ? "\u2191 " + Format.Rate(it.UploadSpeed) : "";
        LastTryText = Format.ShortDate(it.LastTryAt ?? it.AddedAt);
        DescriptionText = !string.IsNullOrWhiteSpace(it.Description) ? it.Description
                        : status is DownloadStatus.Error or DownloadStatus.Retrying ? it.Error ?? "" : "";

        (QGlyph, QColor) = status switch
        {
            DownloadStatus.Connecting or DownloadStatus.Downloading or DownloadStatus.Verifying or DownloadStatus.Merging => (Glyphs.Download, "#1E8E3E"),
            DownloadStatus.Retrying => (Glyphs.Warning, "#C27C00"),
            DownloadStatus.Error => (Glyphs.Error, "#C42B1C"),
            DownloadStatus.Queued => (Glyphs.Clock, "#0067C0"),
            DownloadStatus.Complete when it.Seeding => (Glyphs.Upload, "#7B4FC9"),
            _ => ("", "#000000"),
        };
        (IconGlyph, IconColor) = Glyphs.ForCategory(it.Category);
        ToolTip = it.Error is { Length: > 0 } err && status is DownloadStatus.Error or DownloadStatus.Retrying
            ? $"{FileName}\n{err}" : FileName;
        Raise(nameof(CanResume));
        Raise(nameof(CanStop));
    }

    private string RetryText(DownloadItem it)
    {
        if (it.NextRetryAt is not { } at) return "Retrying";
        var s = (at - _time.GetLocalNow()).TotalSeconds;
        return s <= 1 ? "Retrying..." : $"Retry in {Math.Ceiling(s):0} sec";
    }

    /// <summary>The value a column sorts by.</summary>
    public IComparable SortKey(string column) => column switch
    {
        ColumnLayout.Name => FileName.ToLowerInvariant(),
        ColumnLayout.Queue => (int)Item.Status,
        ColumnLayout.Size => Item.TotalBytes,
        ColumnLayout.Status => Item.Status == DownloadStatus.Complete ? 2.0 : Item.Progress,
        ColumnLayout.TimeLeft => Item.SecondsLeft ?? double.MaxValue,
        ColumnLayout.Rate => Item.Speed,
        ColumnLayout.LastTry => (Item.LastTryAt ?? Item.AddedAt).UtcTicks,
        ColumnLayout.Description => DescriptionText.ToLowerInvariant(),
        _ => Item.AddedAt.UtcTicks,
    };
}
