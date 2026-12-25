using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace SwiftGet.App.Services;

/// <summary>
/// Lets the user move a dialog: drag its title or any empty part of it. WinUI's ContentDialog is fixed in the middle of
/// the window; this moves the visible box ("BackgroundElement" in its template) inside the window.
/// </summary>
internal sealed class DialogDrag
{
    private const double StartDistance = 4, KeepVisible = 120, KeepTitle = 48;

    private readonly ContentDialog _dialog;
    private readonly FrameworkElement _box;
    private double _x, _y, _startX, _startY, _fromX, _fromY;
    private bool _pressed, _moving;

    private DialogDrag(ContentDialog dialog, FrameworkElement box)
    {
        _dialog = dialog;
        _box = box;
    }

    /// <summary>Call once the dialog has opened (its template exists only then).</summary>
    public static void Attach(ContentDialog dialog)
    {
        if (Find(dialog, "BackgroundElement") is not { } box) return; // another template: the dialog just stays put
        var drag = new DialogDrag(dialog, box);
        // Also for handled events: the scroll area around the content marks presses as handled.
        box.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(drag.OnPressed), true);
        box.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(drag.OnMoved), true);
        box.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(drag.OnReleased), true);
        box.PointerCaptureLost += (_, _) => drag._pressed = drag._moving = false;
        // A smaller main window must not leave the dialog out of reach.
        var root = dialog.XamlRoot;
        void OnRootChanged(XamlRoot s, XamlRootChangedEventArgs e) => drag.MoveTo(drag._x, drag._y);
        root.Changed += OnRootChanged;
        dialog.Closed += (_, _) => root.Changed -= OnRootChanged;
    }

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(null);
        _moving = false;
        _pressed = p.Properties.IsLeftButtonPressed && IsEmptyPart(e.OriginalSource as DependencyObject);
        _startX = p.Position.X;
        _startY = p.Position.Y;
        (_fromX, _fromY) = (_x, _y);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed) return;
        var p = e.GetCurrentPoint(null);
        if (!p.Properties.IsLeftButtonPressed)
        {
            _pressed = _moving = false; // released outside the dialog before the drag began
            return;
        }
        double dx = p.Position.X - _startX, dy = p.Position.Y - _startY;
        if (!_moving)
        {
            if (Math.Abs(dx) < StartDistance && Math.Abs(dy) < StartDistance) return;
            _moving = _box.CapturePointer(e.Pointer);
            if (!_moving) return;
        }
        MoveTo(_fromX + dx, _fromY + dy);
        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        bool moved = _moving;
        _pressed = _moving = false;
        if (!moved) return;
        _box.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    /// <summary>Moves the box this far from the middle, keeping its title within the window.</summary>
    private void MoveTo(double x, double y)
    {
        if (_dialog.XamlRoot is not { } root) return;
        double sideX = Math.Max(0, (root.Size.Width - _box.ActualWidth) / 2), sideY = Math.Max(0, (root.Size.Height - _box.ActualHeight) / 2);
        double maxX = Math.Max(0, sideX + _box.ActualWidth - KeepVisible);
        _x = Math.Clamp(x, -maxX, maxX);
        _y = Math.Clamp(y, -sideY, Math.Max(0, sideY + _box.ActualHeight - KeepTitle));
        // Translation, not RenderTransform: the dialog's opening animation uses that one. Z holds its shadow.
        _box.Translation = new Vector3((float)_x, (float)_y, _box.Translation.Z);
    }

    /// <summary>True on the title, labels and gaps; false on anything the mouse is for (boxes, buttons, lists, scroll bars).</summary>
    private bool IsEmptyPart(DependencyObject? d)
    {
        for (; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (ReferenceEquals(d, _box)) return true;
            if (d is TextBlock { IsTextSelectionEnabled: true }) return false;
            if (d is Control && d is not ScrollViewer && d.GetType() != typeof(ContentControl)) return false;
        }
        return false;
    }

    private static FrameworkElement? Find(DependencyObject parent, string name)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(parent); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement f && f.Name == name) return f;
            if (Find(child, name) is { } found) return found;
        }
        return null;
    }
}
