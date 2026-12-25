using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class FileInfoDialog : ContentDialog
{
    private readonly DialogService _dialogs;

    public FileInfoDialog(AddDownloadViewModel vm, DialogService dialogs)
    {
        Vm = vm;
        _dialogs = dialogs;
        InitializeComponent();
        CategoryBox.SelectedItem = vm.Category;
        QueueBox.SelectedItem = vm.Queue;
        UpdateIcon();
        vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnVmChanged;
    }

    public AddDownloadViewModel Vm { get; }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AddDownloadViewModel.Category) or nameof(AddDownloadViewModel.Icon))
        {
            if (!Equals(CategoryBox.SelectedItem, Vm.Category)) CategoryBox.SelectedItem = Vm.Category;
            UpdateIcon();
        }
    }

    private void UpdateIcon()
    {
        var (glyph, color) = Vm.Icon;
        FileIcon.Glyph = glyph;
        FileIcon.Foreground = UiBrushes.Icon(color);
    }

    private void CategoryBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryBox.SelectedItem is string c && c != Vm.Category) Vm.Category = c;
    }

    private void QueueBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueBox.SelectedItem is QueueOption q) Vm.Queue = q;
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var path = await _dialogs.PickSaveAsAsync(Vm.Folder, Vm.FileName);
        if (!string.IsNullOrEmpty(path)) Vm.ChooseSaveAs(path);
    }
}
