using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using SwiftGet.App.Controls;
using Windows.Graphics;
using Windows.System;

namespace SwiftGet.App.Services;

/// <summary>
/// A dialog as a window of its own, like the classic download managers have them: it can be moved anywhere, several can be
/// open, and one opened by the browser does not need the main window. It is as large as its content, also when that changes.
/// </summary>
internal sealed partial class DialogWindow : Window
{
    private readonly DialogPage _page;
    private readonly MainWindow _main;
    private readonly bool _modal;
    private readonly int _cascade;
    private readonly StackPanel _content = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly TaskCompletionSource<ContentDialogResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Button? _primary, _secondary, _close;
    private ContentDialogResult _result = ContentDialogResult.None;
    private bool _placed, _closed;

    /// <param name="modal">The main window waits until this one is closed (Options, Delete…).</param>
    /// <param name="cascade">How many dialogs are open already: each opens a little lower and to the right.</param>
    public DialogWindow(DialogPage page, MainWindow main, bool modal, int cascade)
    {
        _page = page;
        _main = main;
        _modal = modal && main.IsShown;
        _cascade = cascade;
        Title = page.Title;

        _primary = MakeButton(page.PrimaryButtonText, ContentDialogButton.Primary, ContentDialogResult.Primary);
        _secondary = MakeButton(page.SecondaryButtonText, ContentDialogButton.Secondary, ContentDialogResult.Secondary);
        _close = MakeButton(page.CloseButtonText, ContentDialogButton.Close, ContentDialogResult.None);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in new[] { _primary, _secondary, _close })
            if (b is not null) row.Children.Add(b);

        _content.Children.Add(new Border { Padding = new Thickness(18, 16, 18, 16), Child = page });
        _content.Children.Add(new Border
        {
            Padding = new Thickness(18, 12, 18, 12),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = UiBrushes.Themed("#E0E0E0", "#3A3A3A"),
            Background = UiBrushes.Themed("#F3F3F3", "#272727"),
            Child = row,
        });
        var root = new Grid { Background = UiBrushes.Themed("#FFFFFF", "#202020") };
        // Scrolls only on a screen that is too small for the dialog; the scroll area also lets the content take its own size.
        root.Children.Add(new ScrollViewer
        {
            Content = _content,
            HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        root.KeyDown += OnKeyDown;
        Content = root;

        AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "SwiftGet.ico"));
        WindowChrome.ApplyTheme(AppWindow);
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = !_modal;
        }
        if (_modal) MakeModal();

        page.ButtonsChanged += UpdateButtons;
        UpdateButtons();
        _content.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(Fit); // not in the middle of a layout pass
        page.Loaded += (_, _) =>
        {
            Fit();
            page.XamlRoot.Changed += (_, _) => Fit(); // moved to a screen with another scale
            // Without a focused control, Enter and Esc would do nothing.
            if (FocusManager.FindFirstFocusableElement(page) is not Control first || !first.Focus(FocusState.Programmatic))
                DefaultButton?.Focus(FocusState.Programmatic);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            page.ButtonsChanged -= UpdateButtons;
            page.RaiseClosed();
            if (_modal) _main.Activate(); // otherwise Windows may put another program in front
            _done.TrySetResult(_result);
        };
    }

    private Button? DefaultButton => _page.DefaultButton switch
    {
        ContentDialogButton.Primary => _primary,
        ContentDialogButton.Secondary => _secondary,
        _ => _close,
    };

    public Task<ContentDialogResult> Result => _done.Task;

    /// <summary>Stays above other windows (the countdown before shutting down).</summary>
    public void StayOnTop()
    {
        if (AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = true;
    }

    public void Open()
    {
        // The real size is known once the content is laid out; start near it, so the window does not jump.
        double scale = GetDpiForWindow(Win32Interop.GetWindowFromWindowId(_main.AppWindow.Id)) / 96.0;
        double width = (_page.Content as FrameworkElement)?.Width ?? double.NaN;
        Place((int)(((double.IsNaN(width) ? 400 : width) + 36) * scale), (int)(260 * scale), scale);
        Activate();
        SetForegroundWindow(Win32Interop.GetWindowFromWindowId(AppWindow.Id));
    }

    /// <summary>Closes the window as if this button had been pressed.</summary>
    public void Press(ContentDialogResult result)
    {
        if (_closed) return;
        if (result == ContentDialogResult.Primary && _primary is { IsEnabled: false }) return;
        if (result == ContentDialogResult.Secondary && _secondary is { IsEnabled: false }) return;
        NumberEntry.Commit(_page);
        _result = result;
        Close();
    }

    private Button? MakeButton(string text, ContentDialogButton which, ContentDialogResult result)
    {
        if (text.Length == 0) return null;
        var b = new Button { Content = text, MinWidth = 110 };
        if (_page.DefaultButton == which && Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style)) b.Style = (Style)style;
        b.Click += (_, _) => Press(result);
        return b;
    }

    private void UpdateButtons()
    {
        if (_primary is not null) _primary.IsEnabled = _page.IsPrimaryButtonEnabled;
        if (_secondary is not null) _secondary.IsEnabled = _page.IsSecondaryButtonEnabled;
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == VirtualKey.Enter)
        {
            // Enter in a box with several lines is a new line, and on a button it presses that button.
            if (e.OriginalSource is TextBox { AcceptsReturn: true } || (e.OriginalSource is ButtonBase && e.OriginalSource is not ToggleButton)) return;
            e.Handled = true;
            Press(_page.DefaultButton switch
            {
                ContentDialogButton.Primary => ContentDialogResult.Primary,
                ContentDialogButton.Secondary => ContentDialogResult.Secondary,
                _ => ContentDialogResult.None,
            });
        }
    }

    /// <summary>Makes the window as large as its content, or as the screen allows.</summary>
    private void Fit()
    {
        if (_closed || _page.XamlRoot is not { } root || _content.ActualWidth <= 0 || _content.ActualHeight <= 0) return;
        double scale = root.RasterizationScale;
        Place((int)Math.Ceiling(_content.ActualWidth * scale), (int)Math.Ceiling(_content.ActualHeight * scale), scale);
        _placed = true; // from now on it stays where the user puts it
    }

    private void Place(int w, int h, double scale)
    {
        bool overMain = _main.IsShown;
        var area = DisplayArea.GetFromWindowId(_placed || !overMain ? AppWindow.Id : _main.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int frameW = AppWindow.Size.Width - AppWindow.ClientSize.Width, frameH = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        w = Math.Min(w, area.Width - frameW);
        h = Math.Min(h, area.Height - frameH);
        if (AppWindow.ClientSize.Width != w || AppWindow.ClientSize.Height != h) AppWindow.ResizeClient(new SizeInt32(w, h));
        int fullW = w + frameW, fullH = h + frameH;

        int x = AppWindow.Position.X, y = AppWindow.Position.Y;
        if (!_placed)
        {
            var mid = overMain
                ? new RectInt32(_main.AppWindow.Position.X, _main.AppWindow.Position.Y, _main.AppWindow.Size.Width, _main.AppWindow.Size.Height)
                : area;
            int step = (int)(28 * scale) * (_cascade % 8);
            x = mid.X + (mid.Width - fullW) / 2 + step;
            y = mid.Y + (mid.Height - fullH) / 2 + step;
            x = Math.Clamp(x, area.X, Math.Max(area.X, area.X + area.Width - fullW));
            y = Math.Clamp(y, area.Y, Math.Max(area.Y, area.Y + area.Height - fullH));
        }
        else if (h > _lastHeight && y + fullH > area.Y + area.Height)
        {
            y = Math.Max(area.Y, area.Y + area.Height - fullH); // it grew: keep the buttons on the screen
        }
        _lastHeight = h;
        if (x != AppWindow.Position.X || y != AppWindow.Position.Y) AppWindow.Move(new PointInt32(x, y));
    }

    private int _lastHeight;

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);

    private void MakeModal()
    {
        try
        {
            const int GWLP_HWNDPARENT = -8;
            SetWindowLongPtr(Win32Interop.GetWindowFromWindowId(AppWindow.Id), GWLP_HWNDPARENT, Win32Interop.GetWindowFromWindowId(_main.AppWindow.Id));
            if (AppWindow.Presenter is OverlappedPresenter p) p.IsModal = true;
        }
        catch (Exception e) when (e is COMException or InvalidOperationException or ArgumentException)
        {
            CrashLog.Write(e); // it is then a plain window; everything still works
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hwnd);
}
