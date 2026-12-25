using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class SchedulerDialog : DialogPage
{
    private readonly DialogService _dialogs;

    public SchedulerDialog(SchedulerViewModel vm, DialogService dialogs)
    {
        Vm = vm;
        _dialogs = dialogs;
        InitializeComponent();
        WhenDoneBox.ItemsSource = vm.WhenDoneNames;
        WhenDoneBox.SelectedIndex = vm.WhenDoneIndex;
        QueueList.SelectedItem = vm.SelectedQueue;
        vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnVmChanged;
    }

    public SchedulerViewModel Vm { get; }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SchedulerViewModel.SelectedQueue) && !Equals(QueueList.SelectedItem, Vm.SelectedQueue))
            QueueList.SelectedItem = Vm.SelectedQueue;
        if (e.PropertyName == nameof(SchedulerViewModel.WhenDoneIndex)) WhenDoneBox.SelectedIndex = Vm.WhenDoneIndex;
    }

    private void WhenDoneBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (WhenDoneBox.SelectedIndex >= 0) Vm.WhenDoneIndex = WhenDoneBox.SelectedIndex;
    }

    private async void BrowseOpen_Click(object sender, RoutedEventArgs e)
    {
        if (await _dialogs.PickAnyFileAsync() is { Length: > 0 } path) Vm.OpenWhenDone = path;
    }

    private void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueList.SelectedItem is QueueOption q && !Equals(q, Vm.SelectedQueue)) Vm.SelectedQueue = q;
    }
}
