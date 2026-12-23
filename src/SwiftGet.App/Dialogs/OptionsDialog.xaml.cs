using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class OptionsDialog : ContentDialog
{
    private readonly DialogService _dialogs;

    public OptionsDialog(OptionsViewModel vm, DialogService dialogs)
    {
        Vm = vm;
        _dialogs = dialogs;
        InitializeComponent();
    }

    public OptionsViewModel Vm { get; }

    private async void BrowseRoot_Click(object sender, RoutedEventArgs e)
    {
        var folder = await _dialogs.PickFolderAsync(Vm.DownloadRoot);
        if (!string.IsNullOrEmpty(folder)) Vm.DownloadRoot = folder;
    }
}
