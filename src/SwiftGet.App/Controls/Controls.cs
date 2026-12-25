using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;
using SwiftGet.Presentation;
using Windows.Foundation;
using Windows.UI;

namespace SwiftGet.App.Controls;

/// <summary>Brushes from "#RRGGBB" strings, cached. UI thread only.</summary>
public static class UiBrushes
{
    private static readonly Dictionary<string, SolidColorBrush> Cache = new();

    /// <summary>The dark theme is on (set once at start, before any window).</summary>
    public static bool Dark { get; set; }

    /// <summary>A colour for the current theme, for things drawn in code (XAML uses the Classic* theme brushes).</summary>
    public static SolidColorBrush Themed(string light, string dark) => Get(Dark ? dark : light);

    public static Color ParseColor(string hex)
    {
        var h = hex.TrimStart('#');
        byte a = 255;
        if (h.Length == 8) { a = Convert.ToByte(h[..2], 16); h = h[2..]; }
        if (h.Length != 6) return Colors.Black;
        return ColorHelper.FromArgb(a, Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16));
    }

    public static SolidColorBrush Get(string hex)
    {
        if (string.IsNullOrEmpty(hex)) hex = "#000000";
        if (!Cache.TryGetValue(hex, out var b)) Cache[hex] = b = new SolidColorBrush(ParseColor(hex));
        return b;
    }

    /// <summary>An icon colour chosen for a white list; in the dark theme a lighter shade of it, so it stays visible.</summary>
    public static SolidColorBrush Icon(string hex)
    {
        if (!Dark || string.IsNullOrEmpty(hex)) return Get(hex);
        var c = ParseColor(hex);
        static byte Lift(byte v) => (byte)(v + (255 - v) * 0.35);
        return Get($"#{Lift(c.R):X2}{Lift(c.G):X2}{Lift(c.B):X2}");
    }

    public static SolidColorBrush Tone(StatusTone tone) => tone switch
    {
        StatusTone.Warning => Themed("#8A5300", "#F7C548"),
        StatusTone.Error => Themed("#C42B1C", "#FF99A4"),
        _ => Themed("#1A1A1A", "#E8E8E8"),
    };

    public static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    public static Visibility Hide(bool on) => on ? Visibility.Collapsed : Visibility.Visible;
    public static double Percent(double fraction) => fraction * 100;
}

/// <summary>
/// A classic toolbar icon: a coloured disc with a soft gloss and a white line glyph.
/// <see cref="Glyph"/> is path data in a 32 x 32 box (the same data as the design canvas).
/// </summary>
public sealed partial class ToolIcon : Grid
{
    private string _glyph = "";
    private string _fill = "";

    public ToolIcon()
    {
        Width = 32;
        Height = 32;
    }

    public string Glyph { get => _glyph; set { _glyph = value; Build(); } }
    public string Fill { get => _fill; set { _fill = value; Build(); } }

    private void Build()
    {
        Children.Clear();
        if (_fill.Length == 0 || _glyph.Length == 0) return;
        Children.Add(new Ellipse { Width = 28, Height = 28, Fill = UiBrushes.Get(_fill) });
        var gloss = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1), Opacity = 0.35 };
        gloss.GradientStops.Add(new GradientStop { Color = Colors.White, Offset = 0 });
        gloss.GradientStops.Add(new GradientStop { Color = ColorHelper.FromArgb(0, 255, 255, 255), Offset = 0.55 });
        Children.Add(new Ellipse { Width = 28, Height = 28, Fill = gloss });
        // Path markup is easiest to turn into geometry through the XAML parser.
        var path = (ShapePath)XamlReader.Load(
            "<Path xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' " +
            $"Data='{_glyph}' Stroke='White' StrokeThickness='2.6' StrokeStartLineCap='Round' " +
            "StrokeEndLineCap='Round' StrokeLineJoin='Round' Width='32' Height='32' />");
        Children.Add(path);
    }
}

/// <summary>
/// Lays out the cells of a list row (or the header) side by side, using the shared column widths,
/// so resizing a column header resizes that column in every row.
/// </summary>
public sealed partial class CellsPanel : Panel
{
    /// <summary>Set once by the main window before the list is created.</summary>
    public static ColumnLayout? Layout { get; set; }

    public CellsPanel()
    {
        Loaded += (_, _) => { if (Layout is { } l) l.WidthsChanged += OnWidthsChanged; InvalidateMeasure(); };
        Unloaded += (_, _) => { if (Layout is { } l) l.WidthsChanged -= OnWidthsChanged; };
    }

    private void OnWidthsChanged()
    {
        InvalidateMeasure();
        InvalidateArrange(); // a new order changes no size
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = 0, width = 0;
        for (int i = 0; i < Children.Count; i++)
        {
            double w = WidthOf(i);
            Children[i].Measure(new Size(w, availableSize.Height));
            height = Math.Max(height, Children[i].DesiredSize.Height);
            width += w;
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Layout is not { } layout) return finalSize;
        double x = 0;
        // The cells are in the order of layout.Columns; the user's order says where each one goes.
        foreach (var column in layout.InOrder)
        {
            int i = IndexOf(layout, column);
            if (i < 0 || i >= Children.Count) continue;
            double w = column.ShownWidth;
            Children[i].Arrange(new Rect(w > 0 ? x : -20000, 0, w, finalSize.Height)); // hidden: out of sight
            x += w;
        }
        return finalSize;
    }

    private static double WidthOf(int i) => Layout is { } l && i < l.Columns.Count ? l.Columns[i].ShownWidth : 0;

    private static int IndexOf(ColumnLayout layout, ListColumn column)
    {
        for (int i = 0; i < layout.Columns.Count; i++)
            if (ReferenceEquals(layout.Columns[i], column)) return i;
        return -1;
    }
}

/// <summary>The thin strip at the right edge of a column header; drag it to change the column's width.</summary>
public sealed partial class ColumnResizeGrip : Grid
{
    private double _startX, _startWidth;
    private bool _dragging;

    public ColumnResizeGrip()
    {
        Width = 6;
        Background = new SolidColorBrush(Colors.Transparent);
        HorizontalAlignment = HorizontalAlignment.Right;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerPressed += OnPressed;
        PointerMoved += OnMoved;
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) => _dragging = false;
        Tapped += (_, e) => e.Handled = true;
        DoubleTapped += (_, e) =>
        {
            if (Column is { } c) c.Width = c.DefaultWidth;
            e.Handled = true;
        };
    }

    public ListColumn? Column { get; set; }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (Column is null) return;
        _dragging = CapturePointer(e.Pointer);
        _startX = e.GetCurrentPoint(null).Position.X;
        _startWidth = Column.Width;
        e.Handled = true;
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging || Column is null) return;
        Column.Width = _startWidth + e.GetCurrentPoint(null).Position.X - _startX;
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragging = false;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }
}

/// <summary>The vertical bar between the Categories pane and the list; drag it to resize the pane.</summary>
public sealed partial class PaneSplitter : Grid
{
    private double _startX, _startWidth;
    private bool _dragging;

    public PaneSplitter()
    {
        Width = 5;
        Background = new SolidColorBrush(Colors.Transparent);
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        PointerPressed += (_, e) =>
        {
            if (Target is null) return;
            _dragging = CapturePointer(e.Pointer);
            _startX = e.GetCurrentPoint(null).Position.X;
            _startWidth = Target.Width.Value;
            e.Handled = true;
        };
        PointerMoved += (_, e) =>
        {
            if (!_dragging || Target is null) return;
            var w = Math.Clamp(_startWidth + e.GetCurrentPoint(null).Position.X - _startX, 140, 520);
            Target.Width = new GridLength(w);
            e.Handled = true;
        };
        PointerReleased += (_, e) => { _dragging = false; ReleasePointerCapture(e.Pointer); };
        PointerCaptureLost += (_, _) => _dragging = false;
    }

    public ColumnDefinition? Target { get; set; }
}

/// <summary>"Start positions and download progress by connections": one bar, one block per part of the file.</summary>
public sealed partial class SegmentBar : Grid
{
    private readonly Canvas _canvas = new();
    private IReadOnlyList<SegmentBlock> _blocks = [];

    public SegmentBar()
    {
        Height = 18;
        BorderBrush = UiBrushes.Themed("#BFBFBF", "#5A5A5A");
        BorderThickness = new Thickness(1);
        Background = UiBrushes.Themed("#F2F2F2", "#2B2B2B");
        Children.Add(_canvas);
        SizeChanged += (_, _) => Redraw();
    }

    public IReadOnlyList<SegmentBlock> Blocks
    {
        get => _blocks;
        set { _blocks = value ?? []; Redraw(); }
    }

    private void Redraw()
    {
        _canvas.Children.Clear();
        double w = ActualWidth - 2, h = ActualHeight - 2;
        if (w <= 0 || h <= 0) return;
        foreach (var b in _blocks)
        {
            double x = b.Start * w, done = b.DoneWidth * w;
            bool finished = b.DoneWidth >= b.Width - 1e-9;
            if (done > 0.5)
            {
                var r = new Rectangle { Width = done, Height = h, Fill = UiBrushes.Get(finished ? "#3FA34D" : "#1E7BD6") };
                Canvas.SetLeft(r, x);
                _canvas.Children.Add(r);
            }
            // A thin mark where each part starts.
            var mark = new Rectangle { Width = 1, Height = h, Fill = b.Active ? UiBrushes.Themed("#0B4F8A", "#99D1FF") : UiBrushes.Themed("#FFFFFF", "#1F1F1F") };
            Canvas.SetLeft(mark, x);
            _canvas.Children.Add(mark);
        }
    }
}

/// <summary>Dims a toolbar button's coloured icon when the command is unavailable.</summary>
public static class ToolbarDimming
{
    public static void Attach(Panel toolbar)
    {
        foreach (var child in toolbar.Children)
        {
            if (child is not Button b) continue;
            void Apply() { if (b.Content is UIElement c) c.Opacity = b.IsEnabled ? 1.0 : 0.38; }
            b.IsEnabledChanged += (_, _) => Apply();
            Apply();
        }
    }
}
