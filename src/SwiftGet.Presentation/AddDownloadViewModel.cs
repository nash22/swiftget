using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

public sealed record QueueOption(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// The "Download File Info" dialog: where to save, which category and queue, and a description.
/// The server is asked for the name and size while the dialog is open.
/// </summary>
public sealed class AddDownloadViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private readonly CancellationTokenSource _cts = new();
    private bool _userChoseName;
    private string _url, _category, _saveAs, _description = "", _sizeText = "", _infoText = "Getting file information...",
        _duplicateText = "";
    private bool _rememberPath, _isProbing;
    private QueueOption _queue;
    private long _total = -1;

    /// <param name="fileName">A name already known (from the browser or the command line); kept instead of the server's.</param>
    /// <param name="directory">A folder given on the command line; kept when the category changes.</param>
    public AddDownloadViewModel(DownloadManager mgr, string url, string? referrer = null, string? cookies = null,
        string? fileName = null, string? directory = null, long fileSize = -1, Login? login = null)
    {
        _mgr = mgr;
        Login = login;
        _url = url.Trim();
        Referrer = string.IsNullOrWhiteSpace(referrer) ? null : referrer;
        Cookies = string.IsNullOrWhiteSpace(cookies) ? null : cookies;
        _fixedFolder = string.IsNullOrWhiteSpace(directory) ? null : directory.Trim();
        var guess = !string.IsNullOrWhiteSpace(fileName) ? FileNames.Sanitize(fileName)
                  : Uri.TryCreate(_url, UriKind.Absolute, out var u) ? FileNames.FromUrl(u) ?? "download" : "download";
        _userChoseName = !string.IsNullOrWhiteSpace(fileName);
        _category = Categories.Detect(guess);
        _saveAs = Path.Combine(_fixedFolder ?? mgr.Settings.FolderFor(_category), guess);
        if (fileSize > 0)
        {
            _total = fileSize;
            _sizeText = Format.Size(fileSize);
        }
        CategoryNames = [Categories.General, .. Categories.All];
        Queues = mgr.Queues.Select(q => new QueueOption(q.Id, q.Name)).ToList();
        _queue = Queues.FirstOrDefault(q => q.Id == DownloadQueue.MainId) ?? Queues[0];
        if (mgr.FindByUrl(_url) is { } dup)
            _duplicateText = $"This address is already in the list as \"{dup.FileName}\" ({StatusWord(dup.Status)}).";
    }

    private readonly string? _fixedFolder;
    public Login? Login { get; }
    public string? Cookies { get; private set; }
    public string? Referrer { get; private set; }
    public IReadOnlyList<string> CategoryNames { get; }
    public IReadOnlyList<QueueOption> Queues { get; }

    public string Url
    {
        get => _url;
        set { if (Set(ref _url, value.Trim())) Raise(nameof(CanDownload)); }
    }

    public string Category
    {
        get => _category;
        set
        {
            if (!Set(ref _category, value)) return;
            // Like the classic dialog: changing the category moves the file to that category's folder
            // (unless a folder was given on the command line).
            SaveAs = Path.Combine(_fixedFolder ?? _mgr.Settings.FolderFor(value), FileName);
            Raise(nameof(RememberLabel));
        }
    }

    /// <summary>The full path the file is saved as.</summary>
    public string SaveAs
    {
        get => _saveAs;
        set
        {
            if (Set(ref _saveAs, value))
            {
                Raise(nameof(FileName));
                Raise(nameof(CanDownload));
            }
        }
    }

    /// <summary>Set by the "…" button; from then on the server's file name no longer replaces it.</summary>
    public void ChooseSaveAs(string path)
    {
        _userChoseName = true;
        SaveAs = path;
    }

    public string FileName => Path.GetFileName(SaveAs);
    public string Folder => Path.GetDirectoryName(SaveAs) ?? "";

    public bool RememberPath { get => _rememberPath; set => Set(ref _rememberPath, value); }
    public string RememberLabel => $"Remember this path for \"{Category}\" category";
    public string Description { get => _description; set => Set(ref _description, value); }
    public QueueOption Queue { get => _queue; set => Set(ref _queue, value); }

    public string SizeText { get => _sizeText; private set => Set(ref _sizeText, value); }
    public string InfoText { get => _infoText; private set => Set(ref _infoText, value); }
    public bool IsProbing { get => _isProbing; private set => Set(ref _isProbing, value); }
    public string DuplicateText { get => _duplicateText; private set => Set(ref _duplicateText, value); }
    public bool HasDuplicate => DuplicateText.Length > 0;
    public long TotalBytes => _total;
    public (string Glyph, string Color) Icon => Glyphs.ForCategory(Category);

    public bool CanDownload => Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps"
                               && FileNames.Sanitize(FileName, "") is { Length: > 0 } && Folder.Length > 0;

    /// <summary>Asks the server for the file's name and size. Failures only change the info line.</summary>
    public async Task ProbeAsync()
    {
        IsProbing = true;
        try
        {
            var p = await _mgr.ProbeAsync(Url, Referrer, Cookies, _cts.Token, Login);
            _total = p.TotalBytes;
            SizeText = p.TotalBytes >= 0 ? Format.Size(p.TotalBytes) : "Unknown size";
            int conns = p.Resumable ? _mgr.Settings.ConnectionsClamped : 1;
            InfoText = p.Resumable
                ? $"resumable · {conns} connection{(conns == 1 ? "" : "s")}"
                : "not resumable · 1 connection";
            if (!_userChoseName)
            {
                var cat = Categories.Detect(p.FileName);
                _category = cat;
                Raise(nameof(Category));
                Raise(nameof(RememberLabel));
                SaveAs = Path.Combine(_fixedFolder ?? _mgr.Settings.FolderFor(cat), p.FileName);
                Raise(nameof(Icon));
            }
            StartPreview(p);
        }
        catch (OperationCanceledException) { }
        catch (DownloadException e)
        {
            InfoText = e.Message;
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            InfoText = DownloadException.From(e).Message;
        }
        finally
        {
            IsProbing = false;
        }
    }

    public void CancelProbe() => _cts.Cancel();

    // ---- downloading while the window is open (Options › Downloads)

    private DownloadItem? _preview;
    private string _previewSaveAs = "";

    /// <summary>The download running behind this window, if there is one.</summary>
    public DownloadItem? Preview => _preview;

    private void StartPreview(ProbeResult p)
    {
        if (_preview is not null || _cts.IsCancellationRequested || !_mgr.Settings.DownloadWhileInfo || HasDuplicate) return;
        if (p.TotalBytes <= 0 || !CanDownload || !Path.IsPathFullyQualified(SaveAs)) return;
        // A web page where a file was expected is an expired link or a login page: nothing to fetch ahead.
        if (p.ContentType is "text/html" && Path.GetExtension(FileName) is not (".htm" or ".html")) return;
        _previewSaveAs = SaveAs;
        _preview = _mgr.Add(Request(AddMode.StartNow) with { Hidden = true });
        InfoText += " · already downloading";
    }

    /// <summary>The window was cancelled: throws away what was fetched ahead.</summary>
    public async Task DiscardAsync()
    {
        CancelProbe();
        if (_preview is not { } p) return;
        _preview = null;
        await _mgr.DeleteAsync([p.Id], deleteFiles: true);
    }

    /// <summary>Adds the download, or puts the one already running behind the window in the list with the chosen name and folder.</summary>
    public async Task<DownloadItem> CommitAsync(AddMode mode)
    {
        if (_preview is not { } p) return Commit(mode);
        if (DownloadManager.UrlKey(p.Url) != DownloadManager.UrlKey(Url))
        {
            await DiscardAsync(); // the address was edited: that is another file
            return Commit(mode);
        }
        CancelProbe();
        RememberFolder();
        bool moved = SaveAs != _previewSaveAs;
        try
        {
            await _mgr.UpdateAsync(p.Id, new ItemChanges
            {
                FileName = moved ? FileName : null, Directory = moved ? Folder : null, Description = Description,
                Category = Category, QueueId = Queue.Id, Referrer = Referrer,
            });
        }
        catch (IOException)
        {
            // Cannot be moved there; a normal download says what is wrong with the folder.
            await DiscardAsync();
            return Commit(mode);
        }
        await _mgr.RevealAsync(p.Id, mode);
        _preview = null;
        return p;
    }

    /// <summary>
    /// The same link arrived again while this dialog is open or waiting, usually from the clipboard first and the browser
    /// second. The browser also knows the page and the cookies, which a site with a login needs: keep them.
    /// </summary>
    public void Adopt(string? referrer, string? cookies)
    {
        bool more = Cookies is null && !string.IsNullOrWhiteSpace(cookies);
        if (Referrer is null && !string.IsNullOrWhiteSpace(referrer)) Referrer = referrer;
        if (!more) return;
        Cookies = cookies;
        // Without its cookies the site may have answered with a login page or an error: ask again.
        if (!_cts.IsCancellationRequested) _ = ProbeAsync();
    }

    /// <summary>Adds the download. Remembers the folder for the category when asked.</summary>
    public DownloadItem Commit(AddMode mode)
    {
        CancelProbe();
        RememberFolder();
        return _mgr.Add(Request(mode));
    }

    private void RememberFolder()
    {
        if (!RememberPath) return;
        _mgr.Settings.CategoryFolders[Category] = Folder;
        try { _mgr.SaveSettings(); } catch (IOException) { }
    }

    private AddRequest Request(AddMode mode) => new()
    {
        Url = Url,
        FileName = FileName,
        Directory = Folder,
        Category = Category,
        Description = Description,
        QueueId = Queue.Id,
        Referrer = Referrer,
        Cookies = Cookies,
        Login = Login,
        TotalBytes = _total,
        Mode = mode,
    };

    private static string StatusWord(DownloadStatus s) => s switch
    {
        DownloadStatus.Complete => "complete",
        DownloadStatus.Error => "failed",
        DownloadStatus.Stopped => "stopped",
        _ => "in progress",
    };
}
