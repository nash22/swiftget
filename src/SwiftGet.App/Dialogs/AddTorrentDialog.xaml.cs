using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class AddTorrentDialog : DialogPage
{
    private readonly DialogService _dialogs;
    private readonly Func<AddTorrentViewModel, Task> _browse;

    public AddTorrentDialog(AddTorrentViewModel vm, DialogService dialogs, Func<AddTorrentViewModel, Task> browse)
    {
        Vm = vm;
        _dialogs = dialogs;
        _browse = browse;
        InitializeComponent();
        QueueBox.SelectedItem = vm.Queue;
    }

    public AddTorrentViewModel Vm { get; }

    private void QueueBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueBox.SelectedItem is QueueOption q) Vm.Queue = q;
    }

    private async void Browse_Click(object sender, RoutedEventArgs e) => await _browse(Vm);

    private async void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = await _dialogs.PickFolderAsync(Vm.Folder);
        if (!string.IsNullOrEmpty(folder)) Vm.Folder = folder;
    }
}
