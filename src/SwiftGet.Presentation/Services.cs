namespace SwiftGet.Presentation;

/// <summary>Runs code on the UI thread. The engine raises its events on worker threads.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>What "Add URL" returns: the address and, when "Use a login" is ticked, the login.</summary>
public sealed record UrlRequest(string Url, Core.Models.Login? Login = null, bool RememberLogin = false);

/// <summary>What the view models ask of the window: dialogs, pickers and the shell.</summary>
public interface IDialogService
{
    /// <summary>"Enter new address to download". Null when cancelled.</summary>
    Task<UrlRequest?> AskUrlAsync(string? suggested);

    /// <summary>The "Download File Info" dialog. Returns the button pressed, or null when cancelled.</summary>
    Task<Core.AddMode?> ShowFileInfoAsync(AddDownloadViewModel vm);

    /// <summary>Asks before deleting. Null = cancel; otherwise whether to delete the files from disk too.</summary>
    Task<bool?> ConfirmDeleteAsync(int count, bool anyFinished);

    /// <summary>"Download a folder". True = Download now, false = Add to queue, null = cancelled.</summary>
    Task<bool?> ShowOpenDirectoryAsync(OpenDirectoryViewModel vm);

    /// <summary>"Add torrent". Returns the button pressed, or null when cancelled.</summary>
    Task<Core.AddMode?> ShowTorrentAsync(AddTorrentViewModel vm);

    /// <summary>Open-file picker for .torrent files; null when cancelled.</summary>
    Task<string?> PickTorrentFileAsync();

    /// <summary>"Download video". Returns the button pressed, or null when cancelled.</summary>
    Task<Core.AddMode?> ShowVideoAsync(AddVideoViewModel vm);

    /// <summary>The Properties window of a download. True when OK was pressed.</summary>
    Task<bool> ShowPropertiesAsync(PropertiesViewModel vm);

    /// <summary>"Add batch download": numbered addresses. True when OK was pressed.</summary>
    Task<bool> ShowBatchAsync(BatchViewModel vm);

    /// <summary>Counts down before something drastic (shutting down). True = time is up or "Now", false = cancelled.</summary>
    Task<bool> CountdownAsync(string title, string text, int seconds);

    Task ShowOptionsAsync(OptionsViewModel vm);
    Task ShowSchedulerAsync(SchedulerViewModel vm);

    /// <summary>Opens (or brings forward) the progress window of a download.</summary>
    void ShowProgress(DownloadRowViewModel row);

    Task ShowMessageAsync(string title, string text);

    /// <summary>Save As picker; returns the full path or null.</summary>
    Task<string?> PickSaveAsAsync(string folder, string fileName);
    Task<string?> PickFolderAsync(string folder);
}

public interface IShellService
{
    void OpenFile(string path);
    /// <summary>Opens Explorer with the file selected (or the folder, if the file is gone).</summary>
    void ShowInFolder(string path);
    Task<string?> GetClipboardTextAsync();
    void SetClipboardText(string text);
    /// <summary>Sleep, hibernate or shut down (a queue's "when done").</summary>
    void Power(Core.Models.QueueEndAction action);
}

/// <summary>Windows notifications (toasts). The text is plain; <c>path</c> adds "Open" and "Open folder" buttons.</summary>
public interface INotificationService
{
    void Show(string title, string text, string? path = null);
}
