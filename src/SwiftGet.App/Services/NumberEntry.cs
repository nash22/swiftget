using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace SwiftGet.App.Services;

/// <summary>
/// A NumberBox takes over what was typed only when it loses the focus. Enter presses the dialog's OK while the box still has
/// the focus, so the number just typed would be lost; this takes it over first.
/// </summary>
internal static class NumberEntry
{
    public static void Commit(ContentDialog dialog)
    {
        if (dialog.XamlRoot is not { } root || FocusManager.GetFocusedElement(root) is not TextBox box) return;
        for (DependencyObject? d = box; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is not NumberBox number) continue;
            if (double.TryParse(box.Text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var v))
                number.Value = Math.Clamp(v, number.Minimum, number.Maximum);
            return;
        }
    }
}
