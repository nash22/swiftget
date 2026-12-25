using Microsoft.UI.Xaml;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class PropertiesDialog : DialogPage
{
    private readonly DialogService _dialogs;

    public PropertiesDialog(PropertiesViewModel vm, DialogService dialogs)
    {
        Vm = vm;
        _dialogs = dialogs;
        InitializeComponent();
    }

    public PropertiesViewModel Vm { get; }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var path = await _dialogs.PickSaveAsAsync(Vm.Folder, Vm.FileName);
        if (!string.IsNullOrEmpty(path)) Vm.SaveAs = path;
    }
}
