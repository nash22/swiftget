using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class OptionsDialog : ContentDialog
{
    private readonly DialogService _dialogs;
    private readonly IShellService _shell;

    public OptionsDialog(OptionsViewModel vm, DialogService dialogs, IShellService shell)
    {
        Vm = vm;
        _dialogs = dialogs;
        _shell = shell;
        InitializeComponent();
    }

    public OptionsViewModel Vm { get; }

    private void ResetTypes_Click(object sender, RoutedEventArgs e) => Vm.ResetCaptureTypes();

    private void ShowExtension_Click(object sender, RoutedEventArgs e)
    {
        if (Vm.ExtensionFolder.Length > 0) _shell.ShowInFolder(Vm.ExtensionFolder);
    }

    private async void BrowseRoot_Click(object sender, RoutedEventArgs e)
    {
        var folder = await _dialogs.PickFolderAsync(Vm.DownloadRoot);
        if (!string.IsNullOrEmpty(folder)) Vm.DownloadRoot = folder;
    }
}
