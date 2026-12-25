using SwiftGet.App.Controls;
using SwiftGet.Presentation;

namespace SwiftGet.App.Dialogs;

public sealed partial class BatchDialog : DialogPage
{
    public BatchDialog(BatchViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
    }

    public BatchViewModel Vm { get; }
}
