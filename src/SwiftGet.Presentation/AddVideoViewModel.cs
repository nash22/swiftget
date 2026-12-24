using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

public sealed class VideoChoiceRow(VideoChoice choice)
{
    public VideoChoice Choice { get; } = choice;
    public string Label => Choice.Label;
    public string SizeText => Choice.Size > 0 ? "about " + Format.Size(Choice.Size) : "";
    public override string ToString() => SizeText.Length > 0 ? $"{Label} · {SizeText}" : Label;
}

/// <summary>"Download video": reads what the page offers through yt-dlp, then quality, name, folder and queue.</summary>
public sealed class AddVideoViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private readonly CancellationTokenSource _cts = new();
    private VideoInfo? _info;
    private string _url, _title = "", _status = "Reading the page...", _fileName = "", _folder, _description = "";
    private bool _isLoading;
    private VideoChoiceRow? _choice;
    private QueueOption _queue;

    public AddVideoViewModel(DownloadManager mgr, string url, string? referrer = null, string? pageTitle = null)
    {
        _mgr = mgr;
        _url = url.Trim();
        Referrer = referrer;
        _title = pageTitle ?? "";
        _folder = mgr.Settings.FolderFor(Categories.Video);
        Queues = mgr.Queues.Select(q => new QueueOption(q.Id, q.Name)).ToList();
        _queue = Queues.FirstOrDefault(q => q.Id == DownloadQueue.MainId) ?? Queues[0];
        if (!mgr.VideoTools.Available)
            _status = "yt-dlp was not found. It belongs in the Tools folder next to SwiftGet.exe.";
    }

    public string? Referrer { get; }
    public string Url { get => _url; set => Set(ref _url, value.Trim()); }
    public string Title { get => _title; private set => Set(ref _title, value); }
    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public bool IsLoading { get => _isLoading; private set { if (Set(ref _isLoading, value)) Raise(nameof(CanDownload)); } }
    public ObservableCollection<VideoChoiceRow> Choices { get; } = new();
    public IReadOnlyList<QueueOption> Queues { get; }
    public QueueOption Queue { get => _queue; set => Set(ref _queue, value); }
    public string Description { get => _description; set => Set(ref _description, value); }

    public VideoChoiceRow? Choice
    {
        get => _choice;
        set
        {
            if (!Set(ref _choice, value) || value is null) return;
            // Audio goes to the Music folder as .m4a; video to the Video folder as .mp4.
            var audio = value.Choice.AudioOnly;
            var stem = Path.GetFileNameWithoutExtension(FileName.Length > 0 ? FileName : FileNames.Sanitize(Title, "video"));
            FileName = stem + (audio ? ".m4a" : ".mp4");
            Folder = _mgr.Settings.FolderFor(audio ? Categories.Music : Categories.Video);
            Raise(nameof(CanDownload));
        }
    }

    public string FileName { get => _fileName; set { if (Set(ref _fileName, value)) Raise(nameof(CanDownload)); } }
    public string Folder { get => _folder; set { if (Set(ref _folder, value)) Raise(nameof(CanDownload)); } }

    public bool CanDownload => !IsLoading && Choice is not null && FileNames.Sanitize(FileName, "").Length > 0 && Folder.Trim().Length > 0;

    public async Task LoadAsync()
    {
        if (!_mgr.VideoTools.Available) return;
        IsLoading = true;
        StatusText = "Reading the page...";
        try
        {
            _info = await _mgr.ProbeVideoAsync(Url, Referrer, _cts.Token);
            Title = _info.Title;
            FileName = FileNames.Sanitize(_info.Title, "video") + ".mp4";
            Choices.Clear();
            foreach (var c in _info.Choices) Choices.Add(new VideoChoiceRow(c));
            Choice = Choices.FirstOrDefault();
            var len = _info.Duration is { } d ? " · " + (d >= 3600 ? TimeSpan.FromSeconds(d).ToString(@"h\:mm\:ss") : TimeSpan.FromSeconds(d).ToString(@"m\:ss")) : "";
            StatusText = $"{_info.Site}{len}";
        }
        catch (OperationCanceledException) { }
        catch (DownloadException e)
        {
            StatusText = e.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    public void Cancel() => _cts.Cancel();

    public DownloadItem Commit(AddMode mode)
    {
        _cts.Cancel();
        var audio = Choice?.Choice.AudioOnly == true;
        return _mgr.Add(new AddRequest
        {
            Url = _info?.PageUrl ?? Url,
            Kind = DownloadKind.Video,
            VideoFormat = Choice?.Choice.Selector,
            FileName = FileName,
            Directory = Folder.Trim(),
            Category = audio ? Categories.Music : Categories.Video,
            Description = Description.Length > 0 ? Description : Title,
            Referrer = Referrer,
            TotalBytes = Choice?.Choice.Size ?? -1,
            QueueId = Queue.Id,
            Mode = mode,
        });
    }
}
