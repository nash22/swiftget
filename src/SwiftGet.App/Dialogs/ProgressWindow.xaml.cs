using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using SwiftGet.Presentation;
using Windows.Graphics;

namespace SwiftGet.App.Dialogs;

/// <summary>The per-download window. It becomes the "Download complete" window when the file is done.</summary>
public sealed partial class ProgressWindow : Window
{
    private readonly MainViewModel? _main;

    public ProgressWindow(ProgressViewModel vm, MainViewModel? main)
    {
        Vm = vm;
        _main = main;
        InitializeComponent();

        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SwiftGet.ico"));
        Services.WindowChrome.ApplyTheme(AppWindow);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsResizable = false;
        }
        Title = vm.Title;
        FitSize();
        UpdateBars();

        vm.PropertyChanged += OnVmChanged;
        vm.CloseRequested += Close;
        if (main is not null)
        {
            main.ItemsRefreshed += OnItemsRefreshed;
            main.Ticked += Refresh;
        }
        Closed += (_, _) =>
        {
            vm.PropertyChanged -= OnVmChanged;
            vm.CloseRequested -= Close;
            if (main is not null)
            {
                main.ItemsRefreshed -= OnItemsRefreshed;
                main.Ticked -= Refresh;
            }
        };
    }

    public ProgressViewModel Vm { get; }

    public void Refresh() => Vm.Refresh();

    private void OnItemsRefreshed(IReadOnlyCollection<string> ids)
    {
        if (ids.Contains(Vm.Item.Id)) Vm.Refresh();
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ProgressViewModel.Title):
                Title = Vm.Title;
                break;
            case nameof(ProgressViewModel.Blocks):
            case nameof(ProgressViewModel.Progress):
                UpdateBars();
                break;
            case nameof(ProgressViewModel.ShowDetails):
            case nameof(ProgressViewModel.IsComplete):
                FitSize();
                break;
        }
    }

    private void UpdateBars()
    {
        SegmentsBar.Blocks = Vm.Blocks;
        OverallBar.Blocks = [new SegmentBlock(0, 1, Vm.Progress, false)];
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    private void FitSize()
    {
        double scale = GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;
        double height = Vm.IsComplete ? 330 : Vm.ShowDetails ? 640 : 380;
        AppWindow.Resize(new SizeInt32((int)(600 * scale), (int)(height * scale)));
    }

    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Close();
    }
}
