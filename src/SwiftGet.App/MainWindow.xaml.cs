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
using SwiftGet.Core.Integration;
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
    private TrayIcon? _tray;
    private ToastNotifier? _toasts;
    private AppPipeServer? _pipe;
    private LocalApiServer? _api;

    /// <param name="test">For the window test: no tray icon, browsers, clipboard or API, so it does not meddle with a SwiftGet in use.</param>
    public MainWindow(DownloadManager mgr, LaunchCommand startup, bool test = false)
    {
        _mgr = mgr;
        _dialogs = new DialogService(this, mgr, _shell);
        Vm = new MainViewModel(mgr, new WinUiDispatcher(this.DispatcherQueue), _dialogs, _shell);
        _dialogs.Attach(Vm);
        CellsPanel.Layout = Vm.Columns;

        InitializeComponent();

        Title = "SwiftGet";
        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SwiftGet.ico"));
        WindowChrome.ApplyTheme(AppWindow);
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

        if (test) return;
        StartIntegration();
        if (startup.HasWork || startup.Problems.Count > 0)
            DispatcherQueue.TryEnqueue(() => _ = Vm.RunCommandAsync(startup));
    }

    // ------------------------------------------------------------------ tray, clipboard, browsers, notifications

    private void StartIntegration()
    {
        var icon = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SwiftGet.ico");
        try
        {
            _tray = new TrayIcon(icon, Vm.TrayText);
            _tray.Clicked += ShowAndActivate;
            _tray.Menu = BuildTrayMenu;
            _tray.ClipboardChanged += () => Vm.OnClipboardText(_tray!.ReadClipboardText());
            Vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.TrayText)) _tray?.SetTip(Vm.TrayText); };
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }

        _toasts = new ToastNotifier(_shell, DispatcherQueue, ShowAndActivate, (title, text) => _tray?.ShowBalloon(title, text));
        Vm.Notifications = _toasts;
        Vm.ShowRequested += ShowAndActivate;
        Vm.ExitRequested += () => _ = ShutdownAsync();

        // The browser extension and second launches reach this SwiftGet through its pipe.
        var integration = new IntegrationHandler(Vm, _mgr, new WinUiDispatcher(DispatcherQueue));
        _pipe = new AppPipeServer(integration.HandleAsync);
        _pipe.Start();

        // Scripts, swiftget-cli and AI assistants (swiftget-cli mcp) use the local API: 127.0.0.1 only, with the token in api.json.
        try
        {
            _api = new LocalApiServer(integration.CreateApi(), _mgr.Store.DataDir);
            _api.Start();
        }
        catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(e);
            _api = null;
        }

        RegisterBrowsers();

        // Options › General: Start with Windows, and .torrent files and magnet links (per user, like the installer).
        var exe = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "SwiftGet.exe");
        Vm.WindowsShell = new WindowsShell(new WindowsUserRegistry(), exe) { Changed = WindowChrome.FileTypesChanged };
    }

    /// <summary>
    /// Tells Chrome, Edge, Brave, Vivaldi, Opera and Firefox where SwiftGet's native host is (this SwiftGet.exe),
    /// every start, so moving or updating SwiftGet keeps the extension working. Per user; no administrator rights.
    /// </summary>
    private void RegisterBrowsers()
    {
        Vm.ExtensionFolder = System.IO.Path.Combine(AppContext.BaseDirectory, "Extension");
        try
        {
            var exe = Environment.ProcessPath ?? System.IO.Path.Combine(AppContext.BaseDirectory, "SwiftGet.exe");
            var manifests = HostRegistration.WriteManifests(System.IO.Path.Combine(_mgr.Store.DataDir, "nmhost"), exe);
            var browsers = HostRegistration.RegisterWindows(manifests);
            Vm.BrowserStatus = $"SwiftGet is registered with {string.Join(", ", browsers)} (Brave, Vivaldi and Opera use Chrome's entry).";
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            Vm.BrowserStatus = "SwiftGet could not register with the browsers: " + e.Message;
        }
    }

    private IReadOnlyList<TrayMenuItem> BuildTrayMenu() =>
    [
        new("Open SwiftGet", ShowAndActivate, IsDefault: true),
        new("Add URL...", () => Vm.AddUrlCommand.Execute(null)),
        TrayMenuItem.Separator,
        new($"Start queue ({Vm.TargetQueueName})", () => Vm.StartQueueCommand.Execute(null), Enabled: Vm.StartQueueCommand.CanExecute(null)),
        new("Stop all downloads", () => Vm.StopAllCommand.Execute(null), Enabled: Vm.StopAllCommand.CanExecute(null)),
        TrayMenuItem.Separator,
        new("Speed limiter", () => Vm.ToggleLimiterCommand.Execute(null), Checked: _mgr.Settings.SpeedLimiterEnabled),
        new("Watch the clipboard for links", ToggleClipboard, Checked: _mgr.Settings.MonitorClipboard),
        TrayMenuItem.Separator,
        new("Exit", () => _ = ShutdownAsync()),
    ];

    private void ToggleClipboard()
    {
        _mgr.Settings.MonitorClipboard = !_mgr.Settings.MonitorClipboard;
        try { _mgr.SaveSettings(); } catch (IOException) { }
    }

    public MainViewModel Vm { get; }
    internal DialogService Dialogs => _dialogs;

    // ------------------------------------------------------------------ window

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    private double Scale => GetDpiForWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;

    private void SizeAndCenter(int width, int height)
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int w = Math.Min((int)(width * Scale), area.Width);
        int h = Math.Min((int)(height * Scale), area.Height);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            // Below this the toolbar and list are of no use.
            p.PreferredMinimumWidth = Math.Min((int)(640 * Scale), area.Width);
            p.PreferredMinimumHeight = Math.Min((int)(420 * Scale), area.Height);
        }
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    /// <summary>On the screen: not hidden in the tray, and not minimized.</summary>
    internal bool IsShown => AppWindow.IsVisible && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    /// <summary>Shows the window (also when it is hidden in the tray) and brings it to the front.</summary>
    public void ShowAndActivate()
    {
        if (_closing) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        SetForegroundWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);

    /// <summary>The window's X: hide in the tray (downloads go on), or quit when that option is off.</summary>
    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_readyToExit) return;
        args.Cancel = true;
        if (Vm.CloseToTray && _tray is not null && !_closing)
        {
            Vm.SaveLayout();
            AppWindow.Hide();
            if (Vm.TakeTrayHint())
                _toasts?.Show("SwiftGet is still running",
                    "Downloads continue in the background. Click the SwiftGet icon in the notification area to open it, or right-click it to exit.");
            return;
        }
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
            _dialogs.CloseAllWindows();
            AppWindow.Hide();
            if (_pipe is not null) await _pipe.DisposeAsync();
            if (_api is not null) await _api.DisposeAsync();
            _tray?.Dispose();
            _toasts?.Dispose();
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
                BorderBrush = UiBrushes.Themed("#E3E3E3", "#3A3A3A"),
                BorderThickness = new Thickness(0, 0, 1, 0),
            };
            ToolTipService.SetToolTip(cell, "Click to sort; drag the edge to resize");
            cell.Children.Add(text);
            cell.Children.Add(new ColumnResizeGrip { Column = col });
            var key = col.Key;
            cell.Tapped += (_, _) => Vm.SortBy(key);
            cell.PointerEntered += (_, _) => cell.Background = UiBrushes.Themed("#E5F3FF", "#1D2E3F");
            cell.PointerExited += (_, _) => cell.Background = transparent;
            var menu = new MenuFlyout();
            FillHeaderMenu(menu, col); // an empty menu would not open
            menu.Opening += (_, _) => FillHeaderMenu(menu, col);
            cell.ContextFlyout = menu;
            HeaderPanel.Children.Add(cell);
        }
    }

    /// <summary>Right-click on a column header: which columns to show, and moving this one.</summary>
    private void FillHeaderMenu(MenuFlyout menu, ListColumn col)
    {
        menu.Items.Clear();
        foreach (var c in Vm.Columns.InOrder)
        {
            var item = new ToggleMenuFlyoutItem { Text = c.Header == "Q" ? "Q (queue state)" : c.Header, IsChecked = c.Visible, IsEnabled = ColumnLayout.CanHide(c) };
            item.Click += (_, _) => c.Visible = item.IsChecked;
            menu.Items.Add(item);
        }
        void Add(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        Add($"Move \"{col.Header}\" left", () => Vm.Columns.Move(col, -1));
        Add($"Move \"{col.Header}\" right", () => Vm.Columns.Move(col, 1));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Reset the columns", Vm.Columns.Reset);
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
            case Windows.System.VirtualKey.Enter when Vm.Selection.Count == 1 && !e.KeyStatus.IsMenuKeyDown: // Alt+Enter: Properties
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

    private void Find()
    {
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    private void Find_Click(object sender, RoutedEventArgs e) => Find();

    private void Find_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Find();
        args.Handled = true;
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape) return;
        Vm.SearchText = "";
        List.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private void Properties_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        Vm.PropertiesCommand.Execute(null);
        args.Handled = true;
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => _ = ShutdownAsync();

    private void DataFolder_Click(object sender, RoutedEventArgs e) => _shell.ShowInFolder(_mgr.Store.DataDir);

    private async void About_Click(object sender, RoutedEventArgs e) => await ShowAboutAsync();

    internal Task ShowAboutAsync()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "";
        return _dialogs.ShowMessageAsync("About SwiftGet",
            $"SwiftGet {version}\nA download manager for Windows.\n\nData folder:\n{_mgr.Store.DataDir}");
    }
}
