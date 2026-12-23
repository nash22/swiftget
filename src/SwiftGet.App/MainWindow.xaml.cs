using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SwiftGet.App.Controls;
using SwiftGet.App.Services;
using SwiftGet.Core;
using SwiftGet.Presentation;
using Windows.Graphics;

namespace SwiftGet.App;

public sealed partial class MainWindow : Window
{
    private readonly DownloadManager _mgr;
    private readonly DialogService _dialogs;
    private readonly ShellService _shell = new();
    private double _paneWidth = 236;
    private bool _closing, _readyToExit;

    public MainWindow(DownloadManager mgr)
    {
        _mgr = mgr;
        _dialogs = new DialogService(this, mgr, _shell);
        Vm = new MainViewModel(mgr, new WinUiDispatcher(this.DispatcherQueue), _dialogs, _shell);
        _dialogs.Attach(Vm);
        CellsPanel.Layout = Vm.Columns;

        InitializeComponent();

        Title = "SwiftGet";
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SwiftGet.ico"));
        SizeAndCenter(1280, 800);

        BuildHeader();
        Splitter.Target = CategoriesColumn;
        ToolbarDimming.Attach(Toolbar);
        ApplyCategoriesVisibility();

        Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.ShowCategories)) ApplyCategoriesVisibility();
            else if (e.PropertyName == nameof(MainViewModel.SelectedNode) && !ReferenceEquals(Tree.SelectedItem, Vm.SelectedNode))
                Tree.SelectedItem = Vm.SelectedNode;
        };
        Root.Loaded += (_, _) =>
        {
            Tree.SelectedItem = Vm.SelectedNode;
            UpdateListWidth();
        };
        ListScroller.SizeChanged += (_, _) => UpdateListWidth();
        Vm.Columns.WidthsChanged += UpdateListWidth;
        AppWindow.Closing += OnClosing;
    }

    public MainViewModel Vm { get; }

    // ------------------------------------------------------------------ window

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    private double Scale => GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;

    private void SizeAndCenter(int width, int height)
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(width * Scale), area.Width);
        int h = Math.Min((int)(height * Scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    public void ShowAndActivate()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
    }

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_readyToExit) return;
        args.Cancel = true;
        _ = ShutdownAsync();
    }

    /// <summary>Saves the layout, stops the transfers (they continue next time from where they were) and exits.</summary>
    private async Task ShutdownAsync()
    {
        if (_closing) return;
        _closing = true;
        try
        {
            Vm.SaveLayout();
            _dialogs.CloseAllProgressWindows();
            Vm.Dispose();
            await _mgr.DisposeAsync();
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
        _readyToExit = true;
        Application.Current.Exit();
    }

    // ------------------------------------------------------------------ list header

    private void BuildHeader()
    {
        var transparent = new SolidColorBrush(Colors.Transparent);
        foreach (var col in Vm.Columns.Columns)
        {
            var text = new TextBlock
            {
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                HorizontalAlignment = col.Align switch
                {
                    CellAlign.Right => HorizontalAlignment.Right,
                    CellAlign.Center => HorizontalAlignment.Center,
                    _ => HorizontalAlignment.Left,
                },
            };
            void UpdateText() => text.Text = col.SortGlyph.Length > 0 ? $"{col.Header} {col.SortGlyph}" : col.Header;
            col.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ListColumn.SortGlyph)) UpdateText(); };
            UpdateText();

            var cell = new Grid
            {
                Background = transparent,
                BorderBrush = UiBrushes.Get("#E3E3E3"),
                BorderThickness = new Thickness(0, 0, 1, 0),
            };
            ToolTipService.SetToolTip(cell, "Click to sort; drag the edge to resize");
            cell.Children.Add(text);
            cell.Children.Add(new ColumnResizeGrip { Column = col });
            var key = col.Key;
            cell.Tapped += (_, _) => Vm.SortBy(key);
            cell.PointerEntered += (_, _) => cell.Background = UiBrushes.Get("#E5F3FF");
            cell.PointerExited += (_, _) => cell.Background = transparent;
            HeaderPanel.Children.Add(cell);
        }
    }

    /// <summary>The list fills the visible width, and scrolls sideways when the columns are wider than that.</summary>
    private void UpdateListWidth()
    {
        var viewport = ListScroller.ViewportWidth > 0 ? ListScroller.ViewportWidth : ListScroller.ActualWidth;
        ListHost.Width = Math.Max(viewport, Vm.Columns.TotalWidth);
    }

    private void ApplyCategoriesVisibility()
    {
        bool show = Vm.ShowCategories;
        if (!show && CategoriesColumn.Width.Value > 0) _paneWidth = CategoriesColumn.Width.Value;
        CategoriesColumn.Width = new GridLength(show ? _paneWidth : 0);
        CategoriesPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Splitter.Visibility = CategoriesPane.Visibility;
    }

    // ------------------------------------------------------------------ events

    private void Tree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is CategoryNodeViewModel node) Vm.SelectedNode = node;
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => Vm.SetSelection(List.SelectedItems.OfType<DownloadRowViewModel>());

    private static DownloadRowViewModel? RowFrom(object source)
        => (source as FrameworkElement)?.DataContext as DownloadRowViewModel;

    private void List_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (RowFrom(e.OriginalSource) is { } row) Vm.Activate(row);
    }

    /// <summary>Right-click selects the row under the pointer first, like Explorer.</summary>
    private void List_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (RowFrom(e.OriginalSource) is { } row && !List.SelectedItems.Contains(row)) List.SelectedItem = row;
    }

    private void List_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Delete:
                Vm.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Enter when Vm.Selection.Count == 1:
                Vm.Activate(Vm.Selection[0]);
                e.Handled = true;
                break;
        }
    }

    private void RowMenu_Opening(object sender, object e)
    {
        MoveToQueueMenu.Items.Clear();
        foreach (var q in Vm.Queues)
        {
            var id = q.Id;
            var item = new MenuFlyoutItem { Text = q.Name };
            item.Click += (_, _) => Vm.MoveSelectionToQueue(id);
            MoveToQueueMenu.Items.Add(item);
        }
        MoveToQueueMenu.IsEnabled = Vm.Selection.Count > 0;
    }

    private async void EditDescription_Click(object sender, RoutedEventArgs e)
    {
        if (Vm.Selection.Count != 1) return;
        var row = Vm.Selection[0];
        var text = await _dialogs.AskTextAsync("Description", row.Item.Description);
        if (text is not null) Vm.SetDescription(row, text);
    }

    private void AddUrl_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Vm.AddUrlCommand.Execute(null);
        args.Handled = true;
    }

    private void Limiter_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Vm.ToggleLimiterCommand.Execute(null);
        args.Handled = true;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => _ = ShutdownAsync();

    private void DataFolder_Click(object sender, RoutedEventArgs e) => _shell.ShowInFolder(_mgr.Store.DataDir);

    private async void About_Click(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";
        await _dialogs.ShowMessageAsync("About SwiftGet",
            $"SwiftGet {version}\nA download manager for Windows.\n\nData folder:\n{_mgr.Store.DataDir}");
    }
}
