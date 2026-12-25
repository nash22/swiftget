using SwiftGet.Core;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

/// <summary>"Properties": what is known about a download, and what can still be changed (address, login, name, folder…).</summary>
public sealed class PropertiesViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private string _url, _referrer, _saveAs, _description, _user, _password;

    public PropertiesViewModel(DownloadManager mgr, DownloadRowViewModel row)
    {
        _mgr = mgr;
        Item = row.Item;
        _url = Item.Url;
        _referrer = Item.Referrer ?? "";
        _saveAs = Item.FullPath;
        _description = Item.Description;
        _user = Item.User ?? "";
        _password = Secret.Reveal(Item.Password);
        StatusText = row.StatusText + (Item.Error is { Length: > 0 } e ? $": {e}" : "");
        SizeText = Item.TotalBytes >= 0 ? $"{Format.Size(Item.TotalBytes)} ({Item.TotalBytes:N0} bytes)" : "Unknown";
        DownloadedText = Format.Size(Item.DownloadedBytes);
        AddedText = Item.AddedAt.LocalDateTime.ToString("g");
        ResumeText = Item.IsFinished ? "" : Item.Resumable ? "Yes" : "No";
        (IconGlyph, IconColor) = Glyphs.ForCategory(Item.Category);
    }

    public DownloadItem Item { get; }
    public string Name => string.IsNullOrEmpty(Item.FileName) ? Item.Url : Item.FileName;
    public string StatusText { get; }
    public string SizeText { get; }
    public string DownloadedText { get; }
    public string AddedText { get; }
    public string ResumeText { get; }
    public string IconGlyph { get; }
    public string IconColor { get; }

    /// <summary>Torrents and videos have no plain address or login to change.</summary>
    public bool IsPlainFile => Item.Kind == DownloadKind.File;
    public bool CanMove => Item.Kind == DownloadKind.File || (Item.Kind == DownloadKind.Video && Item.IsFinished);
    public bool ReadOnlyAddress => !IsPlainFile;
    public bool ReadOnlyPath => !CanMove;

    public string Url { get => _url; set { if (Set(ref _url, value.Trim())) Raise(nameof(CanSave)); } }
    public string Referrer { get => _referrer; set => Set(ref _referrer, value.Trim()); }
    public string SaveAs { get => _saveAs; set { if (Set(ref _saveAs, value)) Raise(nameof(CanSave)); } }
    public string Description { get => _description; set => Set(ref _description, value); }
    public string User { get => _user; set => Set(ref _user, value.Trim()); }
    public string Password { get => _password; set => Set(ref _password, value); }

    public string Folder => Path.GetDirectoryName(SaveAs) ?? "";
    public string FileName => Path.GetFileName(SaveAs);

    public bool CanSave => (!IsPlainFile || (Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps"))
                           && (!CanMove || (Path.IsPathFullyQualified(SaveAs) && Folder.Length > 0));

    /// <summary>Applies the changes. Returns what went wrong, or null.</summary>
    public async Task<string?> SaveAsync()
    {
        bool moved = CanMove && SaveAs != Item.FullPath;
        try
        {
            await _mgr.UpdateAsync(Item.Id, new ItemChanges
            {
                Url = IsPlainFile ? Url : null,
                Referrer = IsPlainFile ? Referrer : null,
                Login = IsPlainFile ? new Login(User, Password) : null,
                FileName = moved && FileName.Length > 0 ? FileName : null,
                Directory = moved ? Folder : null,
                Description = Description,
            });
            return null;
        }
        catch (Exception e) when (e is IOException or ArgumentException) { return e.Message; }
    }
}
