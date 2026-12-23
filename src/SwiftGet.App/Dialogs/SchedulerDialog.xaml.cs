using System.ComponentModel;
using Microsoft.UI.Xaml.Controls;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class SchedulerDialog : ContentDialog
{
    public SchedulerDialog(SchedulerViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        QueueList.SelectedItem = vm.SelectedQueue;
        vm.PropertyChanged += OnVmChanged;
        Closed += (_, _) => vm.PropertyChanged -= OnVmChanged;
    }

    public SchedulerViewModel Vm { get; }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SchedulerViewModel.SelectedQueue) && !Equals(QueueList.SelectedItem, Vm.SelectedQueue))
            QueueList.SelectedItem = Vm.SelectedQueue;
    }

    private void QueueList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QueueList.SelectedItem is QueueOption q && !Equals(q, Vm.SelectedQueue)) Vm.SelectedQueue = q;
    }
}
