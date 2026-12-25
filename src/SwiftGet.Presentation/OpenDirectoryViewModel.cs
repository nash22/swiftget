using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

/// <summary>A file found in the folder, with its tick box.</summary>
public sealed class RemoteFileRow : ObservableObject
{
    private bool _selected = true;

    public RemoteFileRow(RemoteFile file)
    {
        File = file;
        Category = Categories.Detect(file.Name);
        (IconGlyph, IconColor) = Glyphs.ForCategory(Category);
        SizeText = file.Size >= 0 ? Format.Size(file.Size) : "";
        Extension = CaptureRules.ExtensionOf(file.Name);
    }

    public RemoteFile File { get; }
    public string RelativePath => File.RelativePath;
    public string Name => File.Name;
    public string Folder => File.Folder;
    public string Category { get; }
    public string Extension { get; }
    public string SizeText { get; }
    public string IconGlyph { get; }
    public string IconColor { get; }

    public bool Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) SelectionChanged?.Invoke(); }
    }

    internal event Action? SelectionChanged;
}

/// <summary>A file-type filter tick box (one per category, plus "Other").</summary>
public sealed class TypeFilterViewModel(string name, string glyph, string color) : ObservableObject
{
    private bool _on = true;
    public string Name { get; } = name;
    public string Glyph { get; } = glyph;
    public string Color { get; } = color;
    public bool On { get => _on; set { if (Set(ref _on, value)) Changed?.Invoke(); } }
    internal event Action? Changed;
}

/// <summary>
/// "Download a folder": scans an open directory (web folder listing or FTP folder), shows its files with tick
/// boxes and filters, and adds the chosen ones to a queue, keeping the folder structure if wanted.
/// </summary>
public sealed class OpenDirectoryViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private readonly List<RemoteFileRow> _all = new();
    private CancellationTokenSource? _scan;
    private string _url, _status = "Enter the address of a folder listing (\"Index of /…\") or an FTP folder, then Scan.",
        _nameFilter = "", _extensions = "", _saveFolder = "", _selectionText = "";
    private double _depth = 3;
    private bool _isScanning, _keepStructure = true;
    private QueueOption _queue;

    public OpenDirectoryViewModel(DownloadManager mgr, string url = "")
    {
        _mgr = mgr;
        _url = url.Trim();
        Queues = mgr.Queues.Select(q => new QueueOption(q.Id, q.Name)).ToList();
        _queue = Queues.FirstOrDefault(q => q.Id == DownloadQueue.MainId) ?? Queues[0];
        foreach (var c in Categories.All)
        {
            var (g, col) = Glyphs.ForCategory(c);
            TypeFilters.Add(new TypeFilterViewModel(c, g, col));
        }
        var (og, oc) = Glyphs.ForCategory(Categories.General);
        TypeFilters.Add(new TypeFilterViewModel("Other", og, oc));
        foreach (var f in TypeFilters) f.Changed += ApplyFilter;
        _saveFolder = SuggestFolder(_url);
        ScanCommand = new AsyncCommand(ScanAsync, () => !IsScanning && Uri.TryCreate(Url, UriKind.Absolute, out _));
        StopCommand = new RelayCommand(() => _scan?.Cancel(), () => IsScanning);
        SelectAllCommand = new RelayCommand(() => SetAll(true));
        SelectNoneCommand = new RelayCommand(() => SetAll(false));
    }

    private string? _page, _cookies;

    /// <summary>
    /// The same window for links that are already known: all links of a web page, a numbered batch, or a pasted list.
    /// </summary>
    /// <param name="page">The page they are on: sent as the referrer. Its cookies go only to links on the same site.</param>
    /// <param name="onlyFiles">Start with links to web pages unticked by the "Other" box (a page has many of those).</param>
    public static OpenDirectoryViewModel ForLinks(DownloadManager mgr, IEnumerable<string> links, string? page = null,
        string? cookies = null, bool onlyFiles = false)
    {
        var vm = new OpenDirectoryViewModel(mgr)
        {
            IsLinkList = true, _page = page, _cookies = cookies, _keepStructure = false, _useCategoryFolders = true,
            _saveFolder = mgr.Settings.DownloadRoot,
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "ftp" or "ftps")) continue;
            var clean = u.Fragment.Length > 0 ? u.AbsoluteUri[..^u.Fragment.Length] : u.AbsoluteUri;
            if (!seen.Add(clean)) continue;
            var name = FileNames.FromUrl(u);
            if (string.IsNullOrEmpty(name)) name = u.Host + u.PathAndQuery.TrimEnd('/').Replace('/', '\u2215'); // looks like a slash, is not a folder
            var row = new RemoteFileRow(new RemoteFile(clean, name, -1, null));
            row.SelectionChanged += vm.UpdateSelection;
            vm._all.Add(row);
        }
        if (onlyFiles && vm._all.Any(r => r.Category != Categories.General)) vm.TypeFilters.First(t => t.Name == "Other").On = false;
        else vm.ApplyFilter();
        vm.StatusText = page is null ? $"{vm._all.Count} addresses" : $"{vm._all.Count} links on {page}";
        return vm;
    }

    public bool IsLinkList { get; private init; }
    public bool IsFolderScan => !IsLinkList;
    public string WindowTitle => IsLinkList ? "Download links" : "Download a folder";

    private bool _useCategoryFolders;
    /// <summary>Link lists: videos to the Video folder, documents to Documents… instead of all into one folder.</summary>
    public bool UseCategoryFolders
    {
        get => _useCategoryFolders;
        set { if (Set(ref _useCategoryFolders, value)) { Raise(nameof(CanPickFolder)); Raise(nameof(CanDownload)); } }
    }
    public bool CanPickFolder => !UseCategoryFolders;

    public string Url
    {
        get => _url;
        set
        {
            if (!Set(ref _url, value.Trim())) return;
            ScanCommand.Refresh();
            if (_all.Count == 0) SaveFolder = SuggestFolder(_url);
        }
    }

    /// <summary>How many levels of sub-folders to follow (0 = only this folder).</summary>
    public double Depth { get => _depth; set => SetNumber(ref _depth, value, 0, 10); }

    public bool IsScanning
    {
        get => _isScanning;
        private set { if (Set(ref _isScanning, value)) { ScanCommand.Refresh(); StopCommand.Refresh(); Raise(nameof(CanDownload)); } }
    }

    public string StatusText { get => _status; private set => Set(ref _status, value); }

    /// <summary>The files that pass the filters (the list shows these).</summary>
    public ObservableCollection<RemoteFileRow> Files { get; } = new();
    public ObservableCollection<TypeFilterViewModel> TypeFilters { get; } = new();
    public int TotalFound => _all.Count;

    /// <summary>Only names containing this text.</summary>
    public string NameFilter { get => _nameFilter; set { if (Set(ref _nameFilter, value)) ApplyFilter(); } }
    /// <summary>Only these extensions (space separated), on top of the type boxes; empty = any.</summary>
    public string Extensions { get => _extensions; set { if (Set(ref _extensions, value)) ApplyFilter(); } }

    public bool KeepStructure { get => _keepStructure; set => Set(ref _keepStructure, value); }
    public string SaveFolder { get => _saveFolder; set { if (Set(ref _saveFolder, value)) Raise(nameof(CanDownload)); } }
    public IReadOnlyList<QueueOption> Queues { get; }
    public QueueOption Queue { get => _queue; set => Set(ref _queue, value); }

    public string SelectionText { get => _selectionText; private set => Set(ref _selectionText, value); }
    public IEnumerable<RemoteFileRow> Chosen => Files.Where(f => f.Selected);
    public bool CanDownload => !IsScanning && (UseCategoryFolders || SaveFolder.Trim().Length > 0) && Chosen.Any();

    public AsyncCommand ScanCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand SelectAllCommand { get; }
    public RelayCommand SelectNoneCommand { get; }

    /// <summary>The download folder plus the listed folder's name, e.g. Downloads\ubuntu-releases.</summary>
    private string SuggestFolder(string url)
    {
        string name = "Folder";
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
        {
            var segs = u.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            name = segs.Length > 0 ? Uri.UnescapeDataString(segs[^1]) : u.Host;
        }
        return Path.Combine(_mgr.Settings.DownloadRoot, FileNames.Sanitize(name, "Folder"));
    }

    public async Task ScanAsync()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var root) || root.Scheme is not ("http" or "https" or "ftp" or "ftps"))
        {
            StatusText = "That is not an http, https, ftp or ftps address.";
            return;
        }
        _scan = new CancellationTokenSource();
        IsScanning = true;
        StatusText = "Reading the folder...";
        foreach (var r in _all) r.SelectionChanged -= UpdateSelection;
        _all.Clear();
        Files.Clear();
        try
        {
            var progress = new Progress<ScanProgress>(p =>
                StatusText = $"Reading folder {p.Folders} ({p.Files} files so far): {Uri.UnescapeDataString(p.Current)}");
            var result = await _mgr.ScanFolderAsync(root, new ScanOptions { MaxDepth = (int)Depth }, progress, _scan.Token);
            foreach (var f in result.Files)
            {
                var row = new RemoteFileRow(f);
                row.SelectionChanged += UpdateSelection;
                _all.Add(row);
            }
            if (_all.Count == 0)
                StatusText = result.Errors.Count > 0 ? result.Errors[0]
                           : "No files found. Is this a folder listing page?";
            else
                StatusText = $"Found {_all.Count} file{(_all.Count == 1 ? "" : "s")} in {result.Folders} folder{(result.Folders == 1 ? "" : "s")}"
                             + (result.Truncated ? " (stopped at the depth or size limit; raise Sub-folders to see more)" : "")
                             + (result.Errors.Count > 0 ? $". {result.Errors.Count} folder(s) could not be read." : ".");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan stopped.";
        }
        finally
        {
            IsScanning = false;
            _scan.Dispose();
            _scan = null;
        }
        ApplyFilter();
        Raise(nameof(TotalFound));
    }

    private void ApplyFilter()
    {
        var on = TypeFilters.Where(t => t.On).Select(t => t.Name == "Other" ? Categories.General : t.Name).ToHashSet();
        var exts = CaptureRules.SplitTypes(Extensions);
        var text = NameFilter.Trim();
        Files.Clear();
        foreach (var r in _all)
        {
            if (!on.Contains(r.Category)) continue;
            if (exts.Count > 0 && !exts.Any(e => e.EndsWith('*') ? r.Extension.StartsWith(e[..^1], StringComparison.Ordinal) : r.Extension == e)) continue;
            if (text.Length > 0 && !r.RelativePath.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
            Files.Add(r);
        }
        UpdateSelection();
    }

    private void SetAll(bool on)
    {
        foreach (var r in Files) r.Selected = on;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var chosen = Chosen.ToList();
        long known = chosen.Where(f => f.File.Size > 0).Sum(f => f.File.Size);
        bool allKnown = chosen.All(f => f.File.Size >= 0);
        SelectionText = chosen.Count == 0 ? (Files.Count > 0 ? "Nothing ticked" : "")
            : $"{chosen.Count} of {Files.Count} files ticked" + (known > 0 ? $", {(allKnown ? "" : "at least ")}{Format.Size(known)}" : "");
        Raise(nameof(CanDownload));
    }

    /// <summary>
    /// Adds the ticked files to the chosen queue. With <paramref name="startNow"/> the queue starts, so they download
    /// a few at a time (the queue's and the Options limits), not all at once.
    /// </summary>
    public IReadOnlyList<DownloadItem> Commit(bool startNow)
    {
        var added = new List<DownloadItem>();
        var root = SaveFolder.Trim();
        var site = _page is not null && Uri.TryCreate(_page, UriKind.Absolute, out var pu) ? pu.Host : null;
        foreach (var r in Chosen.ToList())
        {
            if (IsLinkList)
            {
                added.Add(_mgr.Add(new AddRequest
                {
                    Url = r.File.Url,
                    FileName = r.Extension.Length > 0 ? r.Name : null, // otherwise the server's name
                    Directory = UseCategoryFolders ? null : root,
                    QueueId = Queue.Id,
                    Referrer = _page,
                    Cookies = site is not null && new Uri(r.File.Url).Host == site ? _cookies : null,
                    Mode = AddMode.Later,
                }));
                continue;
            }
            var dir = KeepStructure && r.Folder.Length > 0
                ? Path.Combine([root, .. r.Folder.Split('/').Select(s => FileNames.Sanitize(s, "_"))])
                : root;
            added.Add(_mgr.Add(new AddRequest
            {
                Url = r.File.Url,
                FileName = r.Name,
                Directory = dir,
                QueueId = Queue.Id,
                TotalBytes = r.File.Size,
                Mode = AddMode.Later,
            }));
        }
        if (startNow && added.Count > 0) _mgr.StartQueue(Queue.Id);
        return added;
    }
}
