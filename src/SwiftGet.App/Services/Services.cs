using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SwiftGet.App.Dialogs;
using SwiftGet.Core;
using SwiftGet.Presentation;
using Windows.ApplicationModel.DataTransfer;

namespace SwiftGet.App.Services;

public sealed class WinUiDispatcher(DispatcherQueue queue) : IUiDispatcher
{
    public void Post(Action action) => queue.TryEnqueue(() => action());
}

public sealed class ShellService : IShellService
{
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

/// <summary>Dialogs shown over the main window. Only one ContentDialog can be open at a time, so they are queued.</summary>
public sealed class DialogService(MainWindow window, DownloadManager manager, IShellService shell) : IDialogService
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly Dictionary<string, ProgressWindow> _progressWindows = new();
    private MainViewModel? _main;

    public void Attach(MainViewModel main) => _main = main;

    /// <summary>
    /// The window's XAML root. After a start in the tray the window has never been shown, so its content loads only
    /// once it is shown; wait for that (dialogs cannot open on a window that has not loaded).
    /// </summary>
    private async Task<XamlRoot> RootAsync()
    {
        var content = (FrameworkElement)window.Content;
        if (content.XamlRoot is null || !content.IsLoaded)
        {
            var loaded = new TaskCompletionSource();
            RoutedEventHandler? handler = null;
            handler = (_, _) => { content.Loaded -= handler; loaded.TrySetResult(); };
            content.Loaded += handler;
            window.ShowAndActivate();
            await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        return content.XamlRoot!;
    }

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _oneAtATime.WaitAsync();
        try
        {
            dialog.XamlRoot = await RootAsync();
            dialog.RequestedTheme = Controls.UiBrushes.Dark ? ElementTheme.Dark : ElementTheme.Light;
            dialog.PrimaryButtonClick += (d, _) => NumberEntry.Commit(d);
            dialog.SecondaryButtonClick += (d, _) => NumberEntry.Commit(d);
            dialog.CloseButtonClick += (d, _) => NumberEntry.Commit(d);
            dialog.Opened += (_, _) => DialogDrag.Attach(dialog); // the user can move it
            return await dialog.ShowAsync();
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    public async Task<string?> AskUrlAsync(string? suggested)
    {
        var box = new TextBox
        {
            Text = suggested ?? "",
            PlaceholderText = "https://",
            Width = 460,
            IsSpellCheckEnabled = false,
        };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        var dialog = new ContentDialog
        {
            Title = "Enter new address to download",
            Content = new StackPanel
            {
                Spacing = 6,
                Children = { new TextBlock { Text = "Address:", FontSize = 12.5 }, box },
            },
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        // Enter in the box presses the default button (OK).
        var result = await ShowAsync(dialog);
        return result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null;
    }

    public async Task<AddMode?> ShowFileInfoAsync(AddDownloadViewModel vm)
    {
        var dialog = new FileInfoDialog(vm, this);
        var result = await ShowAsync(dialog);
        return result switch
        {
            ContentDialogResult.Primary => AddMode.StartNow,
            ContentDialogResult.Secondary => AddMode.Later,
            _ => null,
        };
    }

    public async Task<bool?> ConfirmDeleteAsync(int count, bool anyFinished)
    {
        var also = new CheckBox { Content = "Also delete the downloaded files from disk", IsChecked = false };
        var panel = new StackPanel { Spacing = 10 };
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
        var dialog = new ContentDialog
        {
            Title = "Delete",
            Content = panel,
            PrimaryButtonText = "Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var result = await ShowAsync(dialog);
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
        return result switch
        {
            ContentDialogResult.Primary => AddMode.StartNow,
            ContentDialogResult.Secondary => AddMode.Later,
            _ => null,
        };
    }

    public async Task<AddMode?> ShowTorrentAsync(AddTorrentViewModel vm)
    {
        var result = await ShowAsync(new AddTorrentDialog(vm, this, v => _main?.BrowseTorrentAsync(v) ?? Task.CompletedTask));
        return result switch
        {
            ContentDialogResult.Primary => AddMode.StartNow,
            ContentDialogResult.Secondary => AddMode.Later,
            _ => null,
        };
    }

    public async Task<string?> PickTorrentFileAsync()
    {
        var picker = new FileOpenPicker(window.AppWindow.Id);
        picker.FileTypeFilter.Add(".torrent");
        var result = await picker.PickSingleFileAsync();
        return result?.Path;
    }

    public async Task ShowOptionsAsync(OptionsViewModel vm)
    {
        var dialog = new OptionsDialog(vm, this, shell);
        if (await ShowAsync(dialog) == ContentDialogResult.Primary) vm.Save();
    }

    public async Task ShowSchedulerAsync(SchedulerViewModel vm)
    {
        var dialog = new SchedulerDialog(vm);
        await ShowAsync(dialog);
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

    public void CloseAllProgressWindows()
    {
        foreach (var w in _progressWindows.Values.ToList()) w.Close();
    }

    public async Task ShowMessageAsync(string title, string text)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
        };
        await ShowAsync(dialog);
    }

    /// <summary>A one-line text question; null when cancelled.</summary>
    public async Task<string?> AskTextAsync(string title, string initial)
    {
        var box = new TextBox { Text = initial, Width = 420, AcceptsReturn = false };
        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = "OK",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? box.Text : null;
    }

    public async Task<string?> PickSaveAsAsync(string folder, string fileName)
    {
        var picker = new FileSavePicker(window.AppWindow.Id)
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
        var picker = new FolderPicker(window.AppWindow.Id);
        if (Directory.Exists(folder)) picker.SuggestedFolder = folder;
        var result = await picker.PickSingleFolderAsync();
        return result?.Path;
    }
}
