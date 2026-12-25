using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class OpenDirectoryDialog : DialogPage
{
    private readonly DialogService _dialogs;

    public OpenDirectoryDialog(OpenDirectoryViewModel vm, DialogService dialogs)
    {
        Vm = vm;
        _dialogs = dialogs;
        InitializeComponent();
        Title = vm.WindowTitle;
        QueueBox.SelectedItem = vm.Queue;
        // Closing the dialog stops a scan that is still running.
        Closed += (_, _) => vm.StopCommand.Execute(null);
    }

    public OpenDirectoryViewModel Vm { get; }

    private void QueueBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueBox.SelectedItem is QueueOption q) Vm.Queue = q;
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var folder = await _dialogs.PickFolderAsync(Vm.SaveFolder);
        if (!string.IsNullOrEmpty(folder)) Vm.SaveFolder = folder;
    }
}
