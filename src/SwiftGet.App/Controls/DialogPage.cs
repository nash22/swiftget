using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SwiftGet.App.Controls;

/// <summary>
/// The content of a dialog window, with the texts of its buttons. <see cref="Services.DialogWindow"/> shows it in a window of
/// its own, which can be moved anywhere on the screen. The property names are those of WinUI's ContentDialog.
/// </summary>
public partial class DialogPage : UserControl
{
    public string Title { get; set; } = "";
    public string PrimaryButtonText { get; set; } = "";
    public string SecondaryButtonText { get; set; } = "";
    public string CloseButtonText { get; set; } = "";
    /// <summary>The button Enter presses.</summary>
    public ContentDialogButton DefaultButton { get; set; } = ContentDialogButton.Primary;

    public static readonly DependencyProperty IsPrimaryButtonEnabledProperty = DependencyProperty.Register(
        nameof(IsPrimaryButtonEnabled), typeof(bool), typeof(DialogPage), new PropertyMetadata(true, OnButtonsChanged));
    public static readonly DependencyProperty IsSecondaryButtonEnabledProperty = DependencyProperty.Register(
        nameof(IsSecondaryButtonEnabled), typeof(bool), typeof(DialogPage), new PropertyMetadata(true, OnButtonsChanged));

    public bool IsPrimaryButtonEnabled
    {
        get => (bool)GetValue(IsPrimaryButtonEnabledProperty);
        set => SetValue(IsPrimaryButtonEnabledProperty, value);
    }

    public bool IsSecondaryButtonEnabled
    {
        get => (bool)GetValue(IsSecondaryButtonEnabledProperty);
        set => SetValue(IsSecondaryButtonEnabledProperty, value);
    }

    private static void OnButtonsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((DialogPage)d).ButtonsChanged?.Invoke();

    /// <summary>A button was switched on or off.</summary>
    public event Action? ButtonsChanged;

    /// <summary>The window has closed, by a button or its X.</summary>
    public event EventHandler? Closed;
    internal void RaiseClosed() => Closed?.Invoke(this, EventArgs.Empty);
}
