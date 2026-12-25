using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SwiftGet.App.Controls;
using SwiftGet.App.Dialogs;
using SwiftGet.Core;
using SwiftGet.Presentation;
using Windows.ApplicationModel.DataTransfer;

namespace SwiftGet.App.Services;

public sealed class WinUiDispatcher(DispatcherQueue queue) : IUiDispatcher
{
    public void Post(Action action) => queue.TryEnqueue(() => action());
}

public sealed partial class ShellService : IShellService
{
    public void Power(Core.Models.QueueEndAction action)
    {
        try
        {
            var shutdown = System.IO.Path.Combine(Environment.SystemDirectory, "shutdown.exe");
            switch (action)
            {
                case Core.Models.QueueEndAction.Sleep:
                    SetSuspendState(false, false, false);
                    break;
                case Core.Models.QueueEndAction.Hibernate:
                    Process.Start(new ProcessStartInfo(shutdown, "/h") { CreateNoWindow = true, UseShellExecute = false });
                    break;
                case Core.Models.QueueEndAction.ShutDown:
                    // 15 seconds, so SwiftGet can save and exit first. Windows still asks about unsaved work in other programs.
                    Process.Start(new ProcessStartInfo(shutdown, "/s /t 15") { CreateNoWindow = true, UseShellExecute = false });
                    break;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { CrashLog.Write(e); }
    }

    [System.Runtime.InteropServices.LibraryImport("powrprof.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)]
    private static partial bool SetSuspendState([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool hibernate,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool force,
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.U1)] bool wakeupEventsDisabled);

    public void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException) { }
    }

    public void ShowInFolder(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else
            {
                var dir = Directory.Exists(path) ? path : System.IO.Path.GetDirectoryName(path);
                if (dir is not null && Directory.Exists(dir)) Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    public async Task<string?> GetClipboardTextAsync()
    {
        var content = Clipboard.GetContent();
        return content.Contains(StandardDataFormats.Text) ? await content.GetTextAsync() : null;
    }

    public void SetClipboardText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}

/// <summary>The dialogs, each in a window of its own (<see cref="DialogWindow"/>), and the file pickers.</summary>
public sealed class DialogService(MainWindow window, DownloadManager manager, IShellService shell) : IDialogService
{
    private readonly Dictionary<string, ProgressWindow> _progressWindows = new();
    private readonly List<DialogWindow> _open = new();
    private DialogWindow? _lastActive;
    private MainViewModel? _main;

    public void Attach(MainViewModel main) => _main = main;

    /// <summary>Every open dialog and progress window (for the window test).</summary>
    internal IEnumerable<Window> Windows => _open.Concat<Window>(_progressWindows.Values);

    private Task<ContentDialogResult> ShowAsync(DialogPage page, bool modal = false) => OpenWindow(page, modal).Result;

    private DialogWindow OpenWindow(DialogPage page, bool modal)
    {
        var w = new DialogWindow(page, window, modal, _open.Count);
        _open.Add(w);
        w.Activated += (_, e) => { if (e.WindowActivationState != WindowActivationState.Deactivated) _lastActive = w; };
        w.Closed += (_, _) =>
        {
            _open.Remove(w);
            if (_lastActive == w) _lastActive = null;
        };
        w.Open();
        return w;
    }

    /// <summary>File pickers open over the dialog that asked for them.</summary>
    private Microsoft.UI.WindowId PickerOwner => _lastActive is { } d && _open.Contains(d) ? d.AppWindow.Id : window.AppWindow.Id;

    private static AddMode? ToMode(ContentDialogResult r) => r switch
    {
        ContentDialogResult.Primary => AddMode.StartNow,
        ContentDialogResult.Secondary => AddMode.Later,
        _ => null,
    };

    public async Task<UrlRequest?> AskUrlAsync(string? suggested)
    {
        var box = new TextBox { Text = suggested ?? "", PlaceholderText = "https://", IsSpellCheckEnabled = false };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        var user = new TextBox { Header = "User name", IsSpellCheckEnabled = false };
        var password = new PasswordBox { Header = "Password" };
        var remember = new CheckBox { Content = "Remember for this site" };
        var fields = new Grid { ColumnSpacing = 10, RowSpacing = 6, Visibility = Visibility.Collapsed };
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.ColumnDefinitions.Add(new ColumnDefinition());
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(password, 1);
        Grid.SetRow(remember, 1);
        Grid.SetColumnSpan(remember, 2);
        fields.Children.Add(user);
        fields.Children.Add(password);
        fields.Children.Add(remember);
        var use = new CheckBox { Content = "Use a login" };
        use.Checked += (_, _) => fields.Visibility = Visibility.Visible;
        use.Unchecked += (_, _) => fields.Visibility = Visibility.Collapsed;
        var page = new DialogPage
        {
            Title = "Enter new address to download",
            Content = new StackPanel { Spacing = 8, Width = 560, Children = { new TextBlock { Text = "Address" }, box, use, fields } },
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
        };
        if (await ShowAsync(page) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(box.Text)) return null;
        var login = use.IsChecked == true && !string.IsNullOrWhiteSpace(user.Text) ? new Core.Models.Login(user.Text.Trim(), password.Password) : null;
        return new UrlRequest(box.Text.Trim(), login, login is not null && remember.IsChecked == true);
    }

    public async Task<bool> ShowPropertiesAsync(PropertiesViewModel vm)
        => await ShowAsync(new PropertiesDialog(vm, this), modal: true) == ContentDialogResult.Primary;

    public async Task<bool> ShowBatchAsync(BatchViewModel vm) => await ShowAsync(new BatchDialog(vm)) == ContentDialogResult.Primary;

    public async Task<bool> CountdownAsync(string title, string text, int seconds)
    {
        var line = new TextBlock { Text = text.Replace("{0}", seconds.ToString()), TextWrapping = TextWrapping.Wrap, Width = 400 };
        var w = OpenWindow(new DialogPage
        {
            Title = title, Content = line, PrimaryButtonText = "Now", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        }, modal: false);
        w.StayOnTop();
        var timer = window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            line.Text = text.Replace("{0}", Math.Max(0, --seconds).ToString());
            if (seconds > 0) return;
            timer.Stop();
            w.Press(ContentDialogResult.Primary);
        };
        timer.Start();
        var result = await w.Result;
        timer.Stop();
        return result == ContentDialogResult.Primary;
    }

    public async Task<AddMode?> ShowFileInfoAsync(AddDownloadViewModel vm)
    {
        var dialog = new FileInfoDialog(vm, this);
        var result = await ShowAsync(dialog);
        return ToMode(result);
    }

    public async Task<bool?> ConfirmDeleteAsync(int count, bool anyFinished)
    {
        var also = new CheckBox { Content = "Also delete the downloaded files from disk", IsChecked = false };
        var panel = new StackPanel { Spacing = 10, Width = 400 };
        panel.Children.Add(new TextBlock
        {
            Text = count == 1 ? "Remove this download from the list?" : $"Remove these {count} downloads from the list?",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Unfinished parts are deleted.",
            Foreground = Controls.UiBrushes.Themed("#5C5C5C", "#ABABAB"),
            FontSize = 12.5,
        });
        if (anyFinished) panel.Children.Add(also);
        var dialog = new DialogPage
        {
            Title = "Delete",
            Content = panel,
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
        };
        var result = await ShowAsync(dialog, modal: true);
        if (result != ContentDialogResult.Primary) return null;
        return anyFinished && also.IsChecked == true;
    }

    public async Task<bool?> ShowOpenDirectoryAsync(OpenDirectoryViewModel vm)
    {
        var result = await ShowAsync(new OpenDirectoryDialog(vm, this));
        return result switch
        {
            ContentDialogResult.Primary => true,
            ContentDialogResult.Secondary => false,
            _ => null,
        };
    }

    public async Task<AddMode?> ShowVideoAsync(AddVideoViewModel vm)
    {
        var result = await ShowAsync(new AddVideoDialog(vm, this));
        return ToMode(result);
    }

    public async Task<AddMode?> ShowTorrentAsync(AddTorrentViewModel vm)
    {
        var result = await ShowAsync(new AddTorrentDialog(vm, this, v => _main?.BrowseTorrentAsync(v) ?? Task.CompletedTask));
        return ToMode(result);
    }

    public async Task<string?> PickTorrentFileAsync()
    {
        var picker = new FileOpenPicker(PickerOwner);
        picker.FileTypeFilter.Add(".torrent");
        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    /// <summary>Any file or program (a queue's "open when done"); null when cancelled.</summary>
    public async Task<string?> PickAnyFileAsync()
    {
        var picker = new FileOpenPicker(PickerOwner);
        picker.FileTypeFilter.Add("*");
        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    public async Task ShowOptionsAsync(OptionsViewModel vm)
    {
        var dialog = new OptionsDialog(vm, this, shell);
        if (await ShowAsync(dialog, modal: true) == ContentDialogResult.Primary) vm.Save();
    }

    public async Task ShowSchedulerAsync(SchedulerViewModel vm)
    {
        await ShowAsync(new SchedulerDialog(vm, this), modal: true);
        vm.Save();
    }

    public void ShowProgress(DownloadRowViewModel row)
    {
        if (_progressWindows.TryGetValue(row.Id, out var open))
        {
            open.Refresh();
            open.Activate();
            return;
        }
        var w = new ProgressWindow(new ProgressViewModel(manager, row.Item, shell), _main);
        _progressWindows[row.Id] = w;
        w.Closed += (_, _) => _progressWindows.Remove(row.Id);
        w.Activate();
    }

    public void CloseAllWindows()
    {
        foreach (var w in _progressWindows.Values.ToList()) w.Close();
        foreach (var w in _open.ToList()) w.Close();
    }

    public async Task ShowMessageAsync(string title, string text)
    {
        var dialog = new DialogPage
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MinWidth = 280, MaxWidth = 520 },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await ShowAsync(dialog, modal: true);
    }

    /// <summary>A one-line text question; null when cancelled.</summary>
    public async Task<string?> AskTextAsync(string title, string initial)
    {
        var box = new TextBox { Text = initial, Width = 420, AcceptsReturn = false };
        var dialog = new DialogPage { Title = title, Content = box, PrimaryButtonText = "OK", CloseButtonText = "Cancel" };
        return await ShowAsync(dialog, modal: true) == ContentDialogResult.Primary ? box.Text : null;
    }

    public async Task<string?> PickSaveAsAsync(string folder, string fileName)
    {
        var picker = new FileSavePicker(PickerOwner)
        {
            SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(fileName),
            CommitButtonText = "Save",
        };
        if (Directory.Exists(folder)) picker.SuggestedFolder = folder;
        var ext = System.IO.Path.GetExtension(fileName);
        if (ext.Length > 1)
        {
            picker.FileTypeChoices.Add(ext.TrimStart('.').ToUpperInvariant() + " file", new List<string> { ext });
            picker.DefaultFileExtension = ext;
        }
        else
        {
            picker.FileTypeChoices.Add("File", new List<string> { "." });
        }
        var result = await picker.PickSaveFileAsync();
        return result?.Path;
    }

    public async Task<string?> PickFolderAsync(string folder)
    {
        var picker = new FolderPicker(PickerOwner);
        if (Directory.Exists(folder)) picker.SuggestedFolder = folder;
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }
}
