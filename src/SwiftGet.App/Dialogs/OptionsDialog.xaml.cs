using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class OptionsDialog : DialogPage
{
    private readonly DialogService _dialogs;
    private readonly IShellService _shell;

    public OptionsDialog(OptionsViewModel vm, DialogService dialogs, IShellService shell)
    {
        Vm = vm;
        _dialogs = dialogs;
        _shell = shell;
        InitializeComponent();
        // Set here, not bound: a bound SelectedIndex can arrive before the items and come back as "nothing selected".
        ThemeBox.ItemsSource = vm.ThemeNames;
        ThemeBox.SelectedIndex = vm.ThemeIndex;
        SectionList.SelectedIndex = 0;
    }

    private void SectionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        FrameworkElement[] pages = [DownloadsPage, FoldersPage, BrowserPage, LoginsPage, MediaPage, GeneralPage];
        for (int i = 0; i < pages.Length; i++)
            pages[i].Visibility = i == SectionList.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeBox.SelectedIndex >= 0) Vm.ThemeIndex = ThemeBox.SelectedIndex;
    }

    private void RemoveLogin_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is SiteLoginRow row) Vm.Logins.Remove(row);
    }

    private async void BrowseCategory_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CategoryFolderViewModel row) return;
        var folder = await _dialogs.PickFolderAsync(row.Folder.Length > 0 ? row.Folder : row.DefaultFolder);
        if (!string.IsNullOrEmpty(folder)) row.Folder = folder;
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
