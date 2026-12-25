using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

public sealed class TorrentFileRow : ObservableObject
{
    private bool _selected = true;

    public TorrentFileRow(TorrentFileInfo file)
    {
        File = file;
        var name = file.Path.Replace('\\', '/');
        (IconGlyph, IconColor) = Glyphs.ForCategory(Categories.Detect(name));
        SizeText = Format.Size(file.Size);
    }

    public TorrentFileInfo File { get; }
    public string FilePath => File.Path;
    public string SizeText { get; }
    public string IconGlyph { get; }
    public string IconColor { get; }
    public bool Selected { get => _selected; set { if (Set(ref _selected, value)) Changed?.Invoke(); } }
    internal event Action? Changed;
}

/// <summary>"Add torrent": a magnet link, .torrent file or its address; then which files, where, and how long to seed.</summary>
public sealed class AddTorrentViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private CancellationTokenSource? _cts;
    private TorrentMetadata? _meta;
    private string _source, _status = "Paste a magnet link or a .torrent address, or choose a .torrent file, then Read.",
        _name = "", _folder, _selectionText = "";
    private bool _isLoading;
    private double _seedRatio;
    private QueueOption _queue;

    public AddTorrentViewModel(DownloadManager mgr, string source = "")
    {
        _mgr = mgr;
        _source = source.Trim();
        _name = NameFromMagnet(_source);
        _folder = mgr.Settings.DownloadRoot;
        _seedRatio = mgr.Settings.TorrentSeedRatio;
        Queues = mgr.Queues.Select(q => new QueueOption(q.Id, q.Name)).ToList();
        _queue = Queues.FirstOrDefault(q => q.Id == DownloadQueue.MainId) ?? Queues[0];
        LoadCommand = new AsyncCommand(LoadAsync, () => !IsLoading && Source.Length > 0);
        SelectAllCommand = new RelayCommand(() => SetAll(true));
        SelectNoneCommand = new RelayCommand(() => SetAll(false));
        if (mgr.TorrentEngine is null) _status = "Torrent support is not available in this build.";
    }

    public string Source
    {
        get => _source;
        set
        {
            if (!Set(ref _source, value.Trim())) return;
            _cts?.Cancel();
            // Another link: the files shown belong to the old one, so they must not be downloaded for this one.
            if (_meta is not null)
            {
                Clear();
                StatusText = "Press Read to see the files of this torrent.";
            }
            Name = NameFromMagnet(_source);
            LoadCommand.Refresh();
        }
    }

    private void Clear()
    {
        foreach (var f in Files) f.Changed -= UpdateSelection;
        Files.Clear();
        _meta = null;
        UpdateSelection();
    }

    /// <summary>The name a magnet link carries (dn=), shown until the torrent itself has been read.</summary>
    public static string NameFromMagnet(string link)
    {
        if (!link.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return "";
        var dn = link[8..].Split('&').FirstOrDefault(p => p.StartsWith("dn=", StringComparison.OrdinalIgnoreCase));
        return dn is null ? "" : Uri.UnescapeDataString(dn[3..].Replace('+', ' ')).Trim();
    }
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string StatusText { get => _status; private set => Set(ref _status, value); }
    public bool IsLoading
    {
        get => _isLoading;
        private set { if (Set(ref _isLoading, value)) { LoadCommand.Refresh(); Raise(nameof(CanDownload)); } }
    }
    public ObservableCollection<TorrentFileRow> Files { get; } = new();
    public string Folder { get => _folder; set { if (Set(ref _folder, value)) Raise(nameof(CanDownload)); } }
    /// <summary>Seed until uploaded = this × size; 0 = stop when done.</summary>
    public double SeedRatio { get => _seedRatio; set => SetNumber(ref _seedRatio, value, 0, 100, 1); }
    public IReadOnlyList<QueueOption> Queues { get; }
    public QueueOption Queue { get => _queue; set => Set(ref _queue, value); }
    public string SelectionText { get => _selectionText; private set => Set(ref _selectionText, value); }
    public bool CanDownload => !IsLoading && _meta is not null && Files.Any(f => f.Selected) && Folder.Trim().Length > 0;

    public AsyncCommand LoadCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }

    public static bool IsTorrentSource(string s)
    {
        var t = s.Trim();
        return t.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)
               || t.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase)
               || (Uri.TryCreate(t, UriKind.Absolute, out var u) && u.AbsolutePath.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase));
    }

    public async Task LoadAsync()
    {
        if (_mgr.TorrentEngine is not { } engine) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsLoading = true;
        StatusText = Source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)
            ? "Asking peers for the list of files (this can take a minute)..." : "Reading the torrent...";
        Clear();
        try
        {
            var meta = await engine.ReadAsync(Source, cts.Token);
            cts.Token.ThrowIfCancellationRequested(); // the link changed meanwhile
            _meta = meta;
            Name = _meta.Name;
            foreach (var f in _meta.Files)
            {
                var row = new TorrentFileRow(f);
                row.Changed += UpdateSelection;
                Files.Add(row);
            }
            StatusText = $"{_meta.Files.Count} file{(_meta.Files.Count == 1 ? "" : "s")}, {Format.Size(_meta.TotalSize)}";
        }
        catch (OperationCanceledException) { if (cts == _cts) StatusText = "Stopped. Press Read to try again."; }
        catch (Exception) when (cts != _cts) { } // a newer read has taken over
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            StatusText = e is DownloadException d ? d.Message : "Could not read the torrent: " + e.Message;
        }
        finally
        {
            if (cts == _cts) IsLoading = false;
        }
        UpdateSelection();
    }

    public void Cancel() => _cts?.Cancel();

    private void SetAll(bool on)
    {
        foreach (var f in Files) f.Selected = on;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var chosen = Files.Where(f => f.Selected).ToList();
        SelectionText = Files.Count == 0 ? "" : $"{chosen.Count} of {Files.Count} files, {Format.Size(chosen.Sum(f => f.File.Size))}";
        Raise(nameof(CanDownload));
    }

    public DownloadItem Commit(AddMode mode)
    {
        if (_meta is null) throw new InvalidOperationException("Read the torrent first");
        var chosen = Files.Where(f => f.Selected).Select(f => f.File.Index).ToList();
        var biggest = Files.Where(f => f.Selected).OrderByDescending(f => f.File.Size).FirstOrDefault();
        return _mgr.Add(new AddRequest
        {
            // The saved .torrent copy: no need to ask peers for the file list again.
            Url = new Uri(_meta.CachedTorrentPath).AbsoluteUri,
            Kind = DownloadKind.Torrent,
            FileName = FileNames.Sanitize(_meta.Name, "torrent"),
            Directory = Folder.Trim(),
            Category = biggest is null ? Categories.General : Categories.Detect(biggest.FilePath),
            Description = Source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) ? "" : System.IO.Path.GetFileName(Source),
            TorrentFiles = chosen.Count == Files.Count ? null : chosen,
            SeedRatio = SeedRatio,
            TotalBytes = Files.Where(f => f.Selected).Sum(f => f.File.Size),
            QueueId = Queue.Id,
            Mode = mode,
        });
    }
}
