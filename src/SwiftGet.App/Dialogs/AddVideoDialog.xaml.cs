using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class AddVideoDialog : DialogPage
{
    private readonly DialogService _dialogs;

    public AddVideoDialog(AddVideoViewModel vm, DialogService dialogs)
    {
        Vm = vm;
        _dialogs = dialogs;
        InitializeComponent();
        QueueBox.SelectedItem = vm.Queue;
        ChoiceBox.SelectedItem = vm.Choice;
        vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnVmChanged;
    }

    public AddVideoViewModel Vm { get; }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AddVideoViewModel.Choice) && !ReferenceEquals(ChoiceBox.SelectedItem, Vm.Choice))
            ChoiceBox.SelectedItem = Vm.Choice;
    }

    private void ChoiceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChoiceBox.SelectedItem is VideoChoiceRow c && !ReferenceEquals(c, Vm.Choice)) Vm.Choice = c;
    }

    private void QueueBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueBox.SelectedItem is QueueOption q) Vm.Queue = q;
    }

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var folder = await _dialogs.PickFolderAsync(Vm.Folder);
        if (!string.IsNullOrEmpty(folder)) Vm.Folder = folder;
    }
}
