using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Integration;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Presentation;

/// <summary>
/// The main window: category tree, download list, toolbar and menu commands, status bar.
/// All members are used on the UI thread; engine events are moved there through <see cref="IUiDispatcher"/>.
/// </summary>
public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly DownloadManager _mgr;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly IShellService _shell;
    private readonly TimeProvider _time;
    private readonly Dictionary<string, DownloadRowViewModel> _rows = new();
    private readonly HashSet<DownloadRowViewModel> _visible = new();
    private readonly HashSet<string> _dirty = new();
    private readonly object _dirtyLock = new();
    private bool _flushPosted;
    private List<DownloadRowViewModel> _selection = new();
    private CategoryNodeViewModel _selectedNode;
    private string _statusText = "", _speedText = "", _limiterText = "";
    private string _sortColumn;
    private bool _sortDescending;

    public MainViewModel(DownloadManager mgr, IUiDispatcher ui, IDialogService dialogs, IShellService shell, TimeProvider? time = null)
    {
        _mgr = mgr;
        _ui = ui;
        _dialogs = dialogs;
        _shell = shell;
        _time = time ?? TimeProvider.System;

        foreach (var n in CategoryNodeViewModel.BuildTree(mgr.Queues)) Tree.Add(n);
        _selectedNode = Tree[0];
        Columns.Load(mgr.Settings.ColumnWidths);
        Columns.LoadArrangement(mgr.Settings.ColumnOrder, mgr.Settings.HiddenColumns);
        _sortColumn = mgr.Settings.SortColumn ?? "";
        _sortDescending = mgr.Settings.SortDescending;
        UpdateSortGlyphs();
        foreach (var item in mgr.Items) _rows[item.Id] = new DownloadRowViewModel(item, _time);
        Rebuild();

        void Err(Exception e) => _ = _dialogs.ShowMessageAsync("SwiftGet", e.Message);
        AddUrlCommand = new AsyncCommand(AddUrlAsync, null, Err);
        ResumeCommand = new RelayCommand(Resume, () => _selection.Any(r => r.CanResume));
        StopCommand = new RelayCommand(Stop, () => _selection.Any(r => r.CanStop));
        StopAllCommand = new RelayCommand(_mgr.StopAll, () => _rows.Values.Any(r => r.CanStop));
        DeleteCommand = new AsyncCommand(DeleteAsync, () => _selection.Count > 0, Err);
        DeleteCompletedCommand = new AsyncCommand(() => _mgr.DeleteCompletedAsync(), () => _rows.Values.Any(r => r.IsFinished), Err);
        OptionsCommand = new AsyncCommand(OptionsAsync, null, Err);
        OpenDirectoryCommand = new AsyncCommand(() => OpenDirectoryAsync(""), null, Err);
        SchedulerCommand = new AsyncCommand(() => _dialogs.ShowSchedulerAsync(new SchedulerViewModel(_mgr)), null, Err);
        StartQueueCommand = new RelayCommand(() => _mgr.StartQueue(TargetQueueId), () => _mgr.GetQueue(TargetQueueId)?.Running == false);
        StopQueueCommand = new RelayCommand(() => _mgr.StopQueue(TargetQueueId), () => _mgr.GetQueue(TargetQueueId)?.Running == true);
        OpenFileCommand = new AsyncCommand(OpenFileAsync, () => _selection.Count == 1 && _selection[0].IsFinished, Err);
        OpenFolderCommand = new RelayCommand(OpenFolder, () => _selection.Count >= 1);
        CopyUrlCommand = new RelayCommand(() =>
        {
            var text = string.Join(Environment.NewLine, _selection.Select(r => r.Item.Url));
            _ownClipboardText = text.Trim();
            _shell.SetClipboardText(text);
        }, () => _selection.Count > 0);
        RedownloadCommand = new AsyncCommand(RedownloadAsync, () => _selection.Count > 0, Err);
        ShowProgressCommand = new RelayCommand(() => { if (_selection.Count == 1) _dialogs.ShowProgress(_selection[0]); },
            () => _selection.Count == 1);
        ToggleCategoriesCommand = new RelayCommand(() => ShowCategories = !ShowCategories);
        ToggleLimiterCommand = new RelayCommand(ToggleLimiter);
        TorrentCommand = new AsyncCommand(() => AddTorrentAsync(null), () => _mgr.TorrentEngine is not null, Err);
        PropertiesCommand = new AsyncCommand(PropertiesAsync, () => _selection.Count == 1, Err);
        BatchCommand = new AsyncCommand(BatchAsync, null, Err);
        ClipboardLinksCommand = new AsyncCommand(ClipboardLinksAsync, null, Err);
        VideoCommand = new AsyncCommand(() => AddVideoAsync(null), null, Err);

        _mgr.ItemAdded += OnItemAdded;
        _mgr.ItemRemoved += OnItemRemoved;
        _mgr.ItemChanged += OnItemChanged;
        _mgr.QueuesChanged += OnQueuesChanged;
        _mgr.Ticked += OnTicked;
        _mgr.DownloadCompleted += OnDownloadCompleted;
        _mgr.QueueFinished += OnQueueFinished;
        _mgr.DownloadFailed += OnDownloadFailed;
        UpdateStatus();
    }

    // ------------------------------------------------------------------ window, tray, notifications

    /// <summary>Toasts; set by the app (none in tests unless a test sets one).</summary>
    public INotificationService? Notifications { get; set; }

    /// <summary>The window should come to the front (a link arrived from the browser, the clipboard or a second launch).</summary>
    public event Action? ShowRequested;
    public void RequestShow() => ShowRequested?.Invoke();

    /// <summary>The app asks to quit (tray menu Exit, File > Exit).</summary>
    public event Action? ExitRequested;
    public void RequestExit() => ExitRequested?.Invoke();

    private string _trayText = "SwiftGet";
    /// <summary>Tooltip of the notification-area icon.</summary>
    public string TrayText { get => _trayText; private set => Set(ref _trayText, value); }

    /// <summary>Where the browser extension is shipped and whether the browsers know the native host (set by the app).</summary>
    public string ExtensionFolder { get; set; } = "";
    /// <summary>Start with Windows and file types (set by the app on Windows).</summary>
    public Core.Integration.WindowsShell? WindowsShell { get; set; }
    public string BrowserStatus { get; set; } = "";

    public bool CloseToTray => _mgr.Settings.CloseToTray;

    /// <summary>True the first time the window is closed to the tray, so the app can say SwiftGet keeps running.</summary>
    public bool TakeTrayHint()
    {
        if (_mgr.Settings.TrayHintShown) return false;
        _mgr.Settings.TrayHintShown = true;
        try { _mgr.SaveSettings(); } catch (IOException) { }
        return true;
    }

    private void Notify(string title, string text, string? path = null)
    {
        if (_mgr.Settings.ShowNotifications) Notifications?.Show(title, text, path);
    }

    private void OnQueueFinished(DownloadQueue queue) => _ui.Post(() =>
    {
        int done = _rows.Values.Count(r => r.Item.QueueId == queue.Id && r.IsFinished);
        Notify("Queue finished", $"\"{queue.Name}\" has no more files to download ({done} finished).");
        if (queue.DoneThisRun > 0) _ = QueueEndAsync(queue);
    });

    /// <summary>The Scheduler's "when the queue is done": opens a file, then exits, sleeps, hibernates or shuts down.</summary>
    private async Task QueueEndAsync(DownloadQueue queue)
    {
        if (queue.OpenWhenDone.Length > 0) _shell.OpenFile(queue.OpenWhenDone);
        if (queue.WhenDone == QueueEndAction.Nothing) return;
        var what = queue.WhenDone switch
        {
            QueueEndAction.ExitApp => "SwiftGet exits",
            QueueEndAction.Sleep => "This PC goes to sleep",
            QueueEndAction.Hibernate => "This PC hibernates",
            _ => "This PC shuts down",
        };
        if (!await _dialogs.CountdownAsync("Queue finished", $"\"{queue.Name}\" is done. {what} in {{0}} seconds.", 60)) return;
        if (queue.WhenDone != QueueEndAction.ExitApp) _shell.Power(queue.WhenDone);
        if (queue.WhenDone is QueueEndAction.ExitApp or QueueEndAction.ShutDown) RequestExit();
    }

    private void OnDownloadFailed(DownloadItem item) => _ui.Post(() =>
    {
        var name = string.IsNullOrEmpty(item.FileName) ? item.Url : item.FileName;
        Notify("Download failed", $"{name}\n{item.Error}");
    });

    // ------------------------------------------------------------------ links from outside

    private string? _ownClipboardText, _lastClipboardText;

    /// <summary>
    /// The clipboard changed (the app calls this). A copied link to a file of a captured type
    /// opens the Download File Info dialog, like the classic clipboard monitoring.
    /// </summary>
    public void OnClipboardText(string? text)
    {
        var t = text?.Trim();
        if (string.IsNullOrEmpty(t) || !_mgr.Settings.MonitorClipboard) return;
        if (t == _ownClipboardText || t == _lastClipboardText) return;
        _lastClipboardText = t;
        // The file types are the browser capture types; clipboard monitoring has its own on/off switch.
        var rules = CaptureRules.From(_mgr.Settings) with { Enabled = true };
        if (!rules.MatchesLink(t) || _mgr.FindByUrl(t) is not null) return;
        _ = AddAsync(t, null);
    }

    /// <summary>A download caught by the browser extension (or "Download with SwiftGet").</summary>
    public async Task AddFromBrowserAsync(string url, string? referrer, string? cookies, string? fileName, long fileSize, bool silent)
    {
        if (silent)
        {
            var item = _mgr.Add(new AddRequest
            {
                Url = url, Referrer = referrer, Cookies = cookies, FileName = fileName, TotalBytes = fileSize > 0 ? fileSize : -1,
            });
            EnsureRow(item);
            return;
        }
        await AddAsync(url, referrer, cookies, fileName, null, fileSize);
    }

    /// <summary>A command line: from this launch, or forwarded by a second SwiftGet.exe.</summary>
    public async Task RunCommandAsync(LaunchCommand cmd)
    {
        if (cmd.Problems.Count > 0)
        {
            RequestShow();
            await _dialogs.ShowMessageAsync("Command line", string.Join("\n", cmd.Problems));
        }
        foreach (var add in cmd.Adds)
        {
            if (cmd.Silent || cmd.Later)
            {
                try
                {
                    var item = _mgr.Add(new AddRequest
                    {
                        Url = add.Url, Directory = add.Directory, FileName = add.FileName,
                        Mode = cmd.Later ? AddMode.Later : AddMode.StartNow,
                    });
                    EnsureRow(item);
                }
                catch (ArgumentException e) { Notify("Could not add", $"{add.Url}: {e.Message}"); }
            }
            else
            {
                await AddAsync(add.Url, null, null, add.FileName, add.Directory);
            }
        }
        if (cmd.StartQueue) _mgr.StartQueue(DownloadQueue.MainId);
        if (!cmd.Minimized && !cmd.HasWork && cmd.Problems.Count == 0) RequestShow();
    }

    public DownloadManager Manager => _mgr;
    public ObservableCollection<CategoryNodeViewModel> Tree { get; } = new();
    public ObservableCollection<DownloadRowViewModel> Rows { get; } = new();
    public ColumnLayout Columns { get; } = new();
    public IReadOnlyList<DownloadRowViewModel> Selection => _selection;

    public AsyncCommand AddUrlCommand { get; }
    public RelayCommand ResumeCommand { get; }
    public RelayCommand StopCommand { get; }
    public RelayCommand StopAllCommand { get; }
    public AsyncCommand DeleteCommand { get; }
    public AsyncCommand DeleteCompletedCommand { get; }
    public AsyncCommand OptionsCommand { get; }
    public AsyncCommand OpenDirectoryCommand { get; }
    public AsyncCommand SchedulerCommand { get; }
    public RelayCommand StartQueueCommand { get; }
    public RelayCommand StopQueueCommand { get; }
    public AsyncCommand OpenFileCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CopyUrlCommand { get; }
    public AsyncCommand RedownloadCommand { get; }
    public RelayCommand ShowProgressCommand { get; }
    public RelayCommand ToggleCategoriesCommand { get; }
    public RelayCommand ToggleLimiterCommand { get; }
    public AsyncCommand TorrentCommand { get; }
    public AsyncCommand VideoCommand { get; }
    public AsyncCommand PropertiesCommand { get; }
    public AsyncCommand BatchCommand { get; }
    public AsyncCommand ClipboardLinksCommand { get; }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public string LimiterText { get => _limiterText; private set => Set(ref _limiterText, value); }

    public bool ShowCategories
    {
        get => _mgr.Settings.ShowCategoriesPane;
        set
        {
            if (_mgr.Settings.ShowCategoriesPane == value) return;
            _mgr.Settings.ShowCategoriesPane = value;
            Raise();
        }
    }

    public CategoryNodeViewModel SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (value is null || !Set(ref _selectedNode, value)) return;
            Rebuild();
            RefreshCommands();
        }
    }

    /// <summary>The queue the Start/Stop queue buttons act on: the selected queue node, else the main queue.</summary>
    public string TargetQueueId => SelectedNode.Kind == NodeKind.Queue && SelectedNode.QueueId is { } id ? id : DownloadQueue.MainId;
    public string TargetQueueName => _mgr.GetQueue(TargetQueueId)?.Name ?? "Main queue";

    public IReadOnlyList<DownloadQueue> Queues => _mgr.Queues;

    // ------------------------------------------------------------------ selection and sorting

    public void SetSelection(IEnumerable<DownloadRowViewModel> rows)
    {
        _selection = rows.ToList();
        Raise(nameof(Selection));
        RefreshCommands();
    }

    /// <summary>Double-click or Enter: open a finished file, otherwise show its progress window.</summary>
    public void Activate(DownloadRowViewModel row)
    {
        if (row.IsFinished) _ = OpenFileAsync(row);
        else _dialogs.ShowProgress(row);
    }

    public string SortColumn => _sortColumn;
    public bool SortDescending => _sortDescending;

    /// <summary>Header click: sort by that column; a second click reverses the order.</summary>
    public void SortBy(string column)
    {
        if (_sortColumn == column) _sortDescending = !_sortDescending;
        else { _sortColumn = column; _sortDescending = false; }
        _mgr.Settings.SortColumn = _sortColumn;
        _mgr.Settings.SortDescending = _sortDescending;
        UpdateSortGlyphs();
        Resort();
    }

    private void UpdateSortGlyphs()
    {
        foreach (var c in Columns.Columns)
            c.SortGlyph = c.Key == _sortColumn ? (_sortDescending ? "\u25BC" : "\u25B2") : "";
    }

    private int Compare(DownloadRowViewModel a, DownloadRowViewModel b)
    {
        int c = 0;
        if (_sortColumn.Length > 0)
        {
            c = Comparer<IComparable>.Default.Compare(a.SortKey(_sortColumn), b.SortKey(_sortColumn));
            if (_sortDescending) c = -c;
        }
        return c != 0 ? c : a.Item.AddedAt.CompareTo(b.Item.AddedAt);
    }

    private string _searchText = "";
    /// <summary>The search box: only downloads with these words in the name, address or description.</summary>
    public string SearchText
    {
        get => _searchText;
        set { if (Set(ref _searchText, value)) { Rebuild(); RefreshCommands(); } }
    }

    private bool IsShown(DownloadItem i) => _selectedNode.Matches(i)
        && _searchText.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w =>
            i.FileName.Contains(w, StringComparison.CurrentCultureIgnoreCase) || i.Description.Contains(w, StringComparison.CurrentCultureIgnoreCase)
            || i.Url.Contains(w, StringComparison.OrdinalIgnoreCase));

    private void Rebuild()
    {
        Rows.Clear();
        _visible.Clear();
        var list = _rows.Values.Where(r => IsShown(r.Item)).ToList();
        list.Sort(Compare);
        foreach (var r in list) { Rows.Add(r); _visible.Add(r); }
        _selection = _selection.Where(_visible.Contains).ToList();
        UpdateStatus();
    }

    /// <summary>Re-sorts in place with Move, so the selection in the list stays.</summary>
    private void Resort()
    {
        var sorted = Rows.ToList();
        sorted.Sort(Compare);
        for (int i = 0; i < sorted.Count; i++)
        {
            int cur = Rows.IndexOf(sorted[i]);
            if (cur != i) Rows.Move(cur, i);
        }
    }

    private void InsertSorted(DownloadRowViewModel row)
    {
        int i = 0;
        while (i < Rows.Count && Compare(Rows[i], row) <= 0) i++;
        Rows.Insert(i, row);
        _visible.Add(row);
    }

    // ------------------------------------------------------------------ engine events (any thread)

    private void OnItemAdded(DownloadItem item) => _ui.Post(() => EnsureRow(item));

    private DownloadRowViewModel EnsureRow(DownloadItem item)
    {
        if (_rows.TryGetValue(item.Id, out var row)) return row;
        row = new DownloadRowViewModel(item, _time);
        _rows[item.Id] = row;
        if (IsShown(item)) InsertSorted(row);
        UpdateStatus();
        RefreshCommands();
        return row;
    }

    private void OnItemRemoved(DownloadItem item) => _ui.Post(() =>
    {
        if (!_rows.Remove(item.Id, out var row)) return;
        if (_visible.Remove(row)) Rows.Remove(row);
        if (_selection.Remove(row)) Raise(nameof(Selection));
        UpdateStatus();
        RefreshCommands();
    });

    private void OnItemChanged(DownloadItem item)
    {
        lock (_dirtyLock)
        {
            _dirty.Add(item.Id);
            if (_flushPosted) return;
            _flushPosted = true;
        }
        _ui.Post(Flush);
    }

    /// <summary>Applies all changes since the last flush in one go (many events arrive per second).</summary>
    private void Flush()
    {
        string[] ids;
        lock (_dirtyLock)
        {
            ids = _dirty.ToArray();
            _dirty.Clear();
            _flushPosted = false;
        }
        foreach (var id in ids)
        {
            if (!_rows.TryGetValue(id, out var row)) continue;
            row.Refresh();
            bool want = IsShown(row.Item);
            bool shown = _visible.Contains(row);
            if (want && !shown) InsertSorted(row);
            else if (!want && shown) { _visible.Remove(row); Rows.Remove(row); }
        }
        UpdateStatus();
        RefreshCommands();
        ItemsRefreshed?.Invoke(ids);
    }

    /// <summary>After rows were refreshed (the progress windows listen to this).</summary>
    public event Action<IReadOnlyCollection<string>>? ItemsRefreshed;

    private void OnTicked() => _ui.Post(() =>
    {
        // Retry countdowns change every second without any engine event.
        foreach (var r in _rows.Values)
            if (r.Item.Status == DownloadStatus.Retrying) r.Refresh();
        UpdateStatus();
        Ticked?.Invoke();
    });

    /// <summary>Once a second, on the UI thread.</summary>
    public event Action? Ticked;

    private void OnQueuesChanged() => _ui.Post(() =>
    {
        var root = Tree.First(n => n.Kind == NodeKind.QueuesRoot);
        var queues = _mgr.Queues;
        foreach (var node in root.Children.ToList())
            if (queues.All(q => q.Id != node.QueueId))
            {
                if (SelectedNode == node) SelectedNode = Tree[0];
                root.Children.Remove(node);
            }
        for (int i = 0; i < queues.Count; i++)
        {
            var q = queues[i];
            var node = root.Children.FirstOrDefault(n => n.QueueId == q.Id);
            if (node is null) root.Children.Insert(Math.Min(i, root.Children.Count), CategoryNodeViewModel.ForQueue(q));
            else node.Name = q.Name;
        }
        Raise(nameof(Queues));
        Raise(nameof(TargetQueueName));
        RefreshCommands();
    });

    private void OnDownloadCompleted(DownloadItem item, bool startedByHand) => _ui.Post(() =>
    {
        var row = EnsureRow(item);
        if (item.OpenWhenDone) _shell.OpenFile(item.FullPath);
        if (item.OpenFolderWhenDone) _shell.ShowInFolder(item.FullPath);
        // Like the classic app: the "Download complete" window for files started by hand, not for queues;
        // otherwise a notification.
        if (startedByHand && _mgr.Settings.ShowCompleteDialog && !item.OpenWhenDone) _dialogs.ShowProgress(row);
        else Notify("Download complete", item.FileName, item.FullPath);
    });

    private void UpdateStatus()
    {
        int total = _rows.Count, active = 0, queued = 0;
        foreach (var r in _rows.Values)
        {
            if (r.Item.IsActive) active++;
            else if (r.Item.Status is DownloadStatus.Queued or DownloadStatus.Retrying) queued++;
        }
        var parts = new List<string> { total == 1 ? "1 item" : $"{total} items" };
        if (active > 0) parts.Add($"{active} downloading");
        if (queued > 0) parts.Add($"{queued} queued");
        if (Rows.Count != total) parts.Add($"{Rows.Count} shown");
        StatusText = string.Join(" · ", parts);
        SpeedText = _mgr.TotalSpeed > 0 ? "\u2193 " + Format.Rate(_mgr.TotalSpeed) : "";
        TrayText = active > 0 ? $"SwiftGet · {active} downloading" + (SpeedText.Length > 0 ? " · " + Format.Rate(_mgr.TotalSpeed) : "")
                 : queued > 0 ? $"SwiftGet · {queued} waiting" : "SwiftGet";
        var s = _mgr.Settings;
        LimiterText = s.SpeedLimiterEnabled ? $"Speed limiter: {s.SpeedLimitKBps} KB/sec" : "Speed limiter: off";
    }

    private void RefreshCommands()
    {
        ResumeCommand.Refresh();
        StopCommand.Refresh();
        StopAllCommand.Refresh();
        DeleteCommand.Refresh();
        DeleteCompletedCommand.Refresh();
        StartQueueCommand.Refresh();
        StopQueueCommand.Refresh();
        OpenFileCommand.Refresh();
        OpenFolderCommand.Refresh();
        CopyUrlCommand.Refresh();
        RedownloadCommand.Refresh();
        ShowProgressCommand.Refresh();
        PropertiesCommand.Refresh();
    }

    // ------------------------------------------------------------------ commands

    private static bool LooksLikeUrl(string? s)
        => s is not null && s.Length < 4096 && !s.Contains('\n')
           && Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps";

    /// <summary>Add URL: asks for the address (the clipboard's, if it holds one), then shows the file info dialog.</summary>
    public async Task AddUrlAsync()
    {
        string? clip = null;
        try { clip = await _shell.GetClipboardTextAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
        var suggest = LooksLikeUrl(clip) || (clip is not null && clip.Trim().StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            ? clip!.Trim() : null;
        var ask = await _dialogs.AskUrlAsync(suggest);
        if (ask is null) return;
        var url = ask.Url.Trim();
        if (ask is { RememberLogin: true, Login: { } login } && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0)
            _mgr.RememberLogin(u, login);
        await AddAsync(url, null, login: ask.Login);
    }

    /// <summary>
    /// Addresses whose dialog is open or waiting for its turn, with the File Info model once there is one. The same link
    /// often arrives twice (clipboard monitoring and Add URL, or the browser); it must not get a second dialog.
    /// </summary>
    private readonly Dictionary<string, AddDownloadViewModel?> _asking = new(StringComparer.Ordinal);

    /// <summary>Shows "Download File Info" for an address, once, however many times the address arrives meanwhile.</summary>
    public async Task AddAsync(string url, string? referrer, string? cookies = null, string? fileName = null,
        string? directory = null, long fileSize = -1, Login? login = null)
    {
        var key = DownloadManager.UrlKey(url);
        if (_asking.TryGetValue(key, out var open))
        {
            open?.Adopt(referrer, cookies);
            return;
        }
        _asking[key] = null;
        try { await AskAndAddAsync(key, url, referrer, cookies, fileName, directory, fileSize, login); }
        finally { _asking.Remove(key); }
    }

    private async Task AskAndAddAsync(string key, string url, string? referrer, string? cookies, string? fileName,
        string? directory, long fileSize, Login? login)
    {
        // Magnet links, .torrent files and .torrent addresses open "Add torrent".
        if (_mgr.TorrentEngine is not null && AddTorrentViewModel.IsTorrentSource(url) && fileName is null)
        {
            await AddTorrentAsync(url);
            return;
        }
        if (!LooksLikeUrl(url))
        {
            await _dialogs.ShowMessageAsync("Add URL", "That is not a valid http, https, ftp or ftps address"
                + (_mgr.TorrentEngine is not null ? ", magnet link or .torrent file." : "."));
            return;
        }
        // A folder address ("…/pub/" or an FTP folder) opens "Download a folder" instead.
        if (Core.Engine.DirectoryScanner.LooksLikeFolder(url) && fileName is null)
        {
            await OpenDirectoryAsync(url);
            return;
        }
        var vm = new AddDownloadViewModel(_mgr, url, referrer, cookies, fileName, directory, fileSize, login);
        _asking[key] = vm;
        var probe = vm.ProbeAsync();
        var mode = await _dialogs.ShowFileInfoAsync(vm);
        vm.CancelProbe();
        try { await probe; } catch (OperationCanceledException) { } // it may be about to start the download behind the window
        if (mode is null)
        {
            await vm.DiscardAsync();
            return;
        }
        var item = await vm.CommitAsync(mode.Value);
        var row = EnsureRow(item);
        // Already finished behind the window: its "Download complete" window is on the way.
        if (mode == AddMode.StartNow && _mgr.Settings.ShowProgressWindow && !item.IsFinished) _dialogs.ShowProgress(row);
    }

    /// <summary>
    /// "Download video": asks for the page (the clipboard's address if it holds one) unless given, reads its
    /// qualities with yt-dlp and adds the chosen one.
    /// </summary>
    public async Task AddVideoAsync(string? url, string? referrer = null, string? title = null)
    {
        if (url is null)
        {
            string? clip = null;
            try { clip = await _shell.GetClipboardTextAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
            url = (await _dialogs.AskUrlAsync(LooksLikeUrl(clip) ? clip!.Trim() : null))?.Url.Trim();
            if (url is null) return;
        }
        var vm = new AddVideoViewModel(_mgr, url, referrer, title);
        var load = vm.LoadAsync();
        var mode = await _dialogs.ShowVideoAsync(vm);
        vm.Cancel();
        if (mode is not null && vm.CanDownload)
        {
            var item = vm.Commit(mode.Value);
            var row = EnsureRow(item);
            if (mode == AddMode.StartNow && _mgr.Settings.ShowProgressWindow) _dialogs.ShowProgress(row);
        }
        try { await load; } catch (OperationCanceledException) { }
    }

    /// <summary>
    /// "Add torrent": from a magnet link or .torrent (given, in the clipboard, or picked in a file dialog), shows the
    /// files to choose and adds the torrent.
    /// </summary>
    public async Task AddTorrentAsync(string? source)
    {
        if (source is null)
        {
            string? clip = null;
            try { clip = await _shell.GetClipboardTextAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
            source = clip is not null && AddTorrentViewModel.IsTorrentSource(clip) ? clip.Trim() : "";
        }
        var vm = new AddTorrentViewModel(_mgr, source);
        var load = source.Length > 0 ? vm.LoadAsync() : Task.CompletedTask;
        var mode = await _dialogs.ShowTorrentAsync(vm);
        vm.Cancel();
        if (mode is not null && vm.CanDownload)
        {
            var item = vm.Commit(mode.Value);
            EnsureRow(item);
        }
        try { await load; } catch (OperationCanceledException) { }
    }

    /// <summary>The Browse button of "Add torrent".</summary>
    public async Task BrowseTorrentAsync(AddTorrentViewModel vm)
    {
        var path = await _dialogs.PickTorrentFileAsync();
        if (path is null) return;
        vm.Source = path;
        await vm.LoadAsync();
    }

    /// <summary>"Download a folder": scans an open directory and adds the ticked files to a queue.</summary>
    public async Task OpenDirectoryAsync(string url)
    {
        var vm = new OpenDirectoryViewModel(_mgr, url);
        if (url.Length > 0) _ = vm.ScanAsync();
        var start = await _dialogs.ShowOpenDirectoryAsync(vm);
        if (start is null) return;
        foreach (var item in vm.Commit(start.Value)) EnsureRow(item);
    }

    /// <summary>"Add batch download": numbered addresses, then the list of them to tick.</summary>
    public async Task BatchAsync()
    {
        string? clip = null;
        try { clip = await _shell.GetClipboardTextAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
        var vm = new BatchViewModel(LooksLikeUrl(clip) ? clip!.Trim() : null);
        if (await _dialogs.ShowBatchAsync(vm) && vm.CanAdd) await AddLinksAsync(vm.Links());
    }

    /// <summary>Every address in the copied text.</summary>
    public async Task ClipboardLinksAsync()
    {
        string? clip = null;
        try { clip = await _shell.GetClipboardTextAsync(); } catch (Exception e) when (e is not OutOfMemoryException) { }
        var links = Core.Engine.BatchPattern.LinksIn(clip ?? "");
        if (links.Count == 0) await _dialogs.ShowMessageAsync("Add from the clipboard", "There are no web or FTP addresses in the copied text.");
        else await AddLinksAsync(links);
    }

    /// <summary>Shows links with tick boxes and adds the ticked ones to a queue.</summary>
    public async Task AddLinksAsync(IReadOnlyList<string> links, string? page = null, string? cookies = null)
    {
        var vm = OpenDirectoryViewModel.ForLinks(_mgr, links, page, cookies, onlyFiles: page is not null);
        if (vm.TotalFound == 0)
        {
            await _dialogs.ShowMessageAsync("Download links", "There are no links to download.");
            return;
        }
        var start = await _dialogs.ShowOpenDirectoryAsync(vm);
        if (start is null) return;
        foreach (var item in vm.Commit(start.Value)) EnsureRow(item);
    }

    private async Task PropertiesAsync()
    {
        if (_selection.Count != 1) return;
        var row = _selection[0];
        var vm = new PropertiesViewModel(_mgr, row);
        while (await _dialogs.ShowPropertiesAsync(vm))
        {
            if (await vm.SaveAsync() is not { } problem) break;
            await _dialogs.ShowMessageAsync("Properties", problem); // then show it again with what was typed
        }
        row.Refresh();
    }

    private void Resume()
    {
        foreach (var r in _selection.Where(r => r.CanResume).ToList()) _mgr.Resume(r.Id);
    }

    private void Stop()
    {
        foreach (var r in _selection.Where(r => r.CanStop).ToList()) _mgr.Stop(r.Id);
    }

    private async Task DeleteAsync()
    {
        var rows = _selection.ToList();
        if (rows.Count == 0) return;
        var alsoFiles = await _dialogs.ConfirmDeleteAsync(rows.Count, rows.Any(r => r.IsFinished));
        if (alsoFiles is null) return;
        await _mgr.DeleteAsync(rows.Select(r => r.Id), alsoFiles.Value);
    }

    private async Task RedownloadAsync()
    {
        foreach (var r in _selection.ToList()) await _mgr.RedownloadAsync(r.Id);
    }

    private Task OpenFileAsync() => _selection.Count == 1 ? OpenFileAsync(_selection[0]) : Task.CompletedTask;

    private async Task OpenFileAsync(DownloadRowViewModel row)
    {
        if (!File.Exists(row.Item.FullPath))
        {
            await _dialogs.ShowMessageAsync("Open", $"The file \"{row.Item.FileName}\" is no longer in\n{row.Item.Directory}\n\nUse Redownload to get it again.");
            return;
        }
        _shell.OpenFile(row.Item.FullPath);
    }

    private void OpenFolder()
    {
        if (_selection.FirstOrDefault() is { } r)
            _shell.ShowInFolder(string.IsNullOrEmpty(r.Item.FileName) ? r.Item.Directory : r.Item.FullPath);
    }

    private async Task OptionsAsync()
    {
        var vm = new OptionsViewModel(_mgr, WindowsShell) { ExtensionFolder = ExtensionFolder, BrowserStatus = BrowserStatus };
        await _dialogs.ShowOptionsAsync(vm);
        if (!vm.Saved) return;
        UpdateStatus();
        if (vm.ShellError.Length > 0) await _dialogs.ShowMessageAsync("Options", vm.ShellError);
        else if (vm.ThemeChanged) await _dialogs.ShowMessageAsync("Options", "The new look applies the next time SwiftGet starts.");
    }

    private void ToggleLimiter()
    {
        _mgr.Settings.SpeedLimiterEnabled = !_mgr.Settings.SpeedLimiterEnabled;
        _mgr.ApplySettings();
        try { _mgr.SaveSettings(); } catch (IOException) { }
        UpdateStatus();
    }

    public void MoveSelectionToQueue(string queueId)
    {
        foreach (var r in _selection.ToList()) _mgr.MoveToQueue(r.Id, queueId);
    }

    public void SetDescription(DownloadRowViewModel row, string text) => _mgr.SetDescription(row.Id, text);

    /// <summary>Saves column widths and sorting. Call when the window closes.</summary>
    public void SaveLayout()
    {
        Columns.SaveTo(_mgr.Settings.ColumnWidths);
        _mgr.Settings.ColumnOrder = Columns.InOrder.Select(c => c.Key).ToList();
        _mgr.Settings.HiddenColumns = Columns.Columns.Where(c => !c.Visible).Select(c => c.Key).ToList();
        try { _mgr.SaveSettings(); } catch (IOException) { }
    }

    public void Dispose()
    {
        _mgr.ItemAdded -= OnItemAdded;
        _mgr.ItemRemoved -= OnItemRemoved;
        _mgr.ItemChanged -= OnItemChanged;
        _mgr.QueuesChanged -= OnQueuesChanged;
        _mgr.Ticked -= OnTicked;
        _mgr.DownloadCompleted -= OnDownloadCompleted;
        _mgr.QueueFinished -= OnQueueFinished;
        _mgr.DownloadFailed -= OnDownloadFailed;
    }
}
