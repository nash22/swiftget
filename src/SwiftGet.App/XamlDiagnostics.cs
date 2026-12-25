using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;

namespace SwiftGet.App;

/// <summary>
/// When a window's XAML fails to load, WinUI only says "XAML parsing failed". This loads the window's parts one by
/// one (custom controls, styles, theme brushes, resource blocks) and reports which of them fails, and why.
/// </summary>
internal static class XamlDiagnostics
{
    private const string Ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' "
                            + "xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' xmlns:c='using:SwiftGet.App.Controls'";

    private static readonly string[] Brushes = ["ClassicAccentButtonBrush", "ClassicBorderBrush", "ClassicColumnLineBrush", "ClassicDisabledTextBrush", "ClassicHeaderLineBrush", "ClassicHoverBrush", "ClassicLinkBrush", "ClassicListHeaderBrush", "ClassicPaneHeaderBrush", "ClassicPanelBrush", "ClassicPressedBrush", "ClassicRowLineBrush", "ClassicSelectionBorderBrush", "ClassicSelectionBrush", "ClassicSelectionHoverBrush", "ClassicSelectionPressedBrush", "ClassicStatusTextBrush", "ClassicSubTextBrush", "ClassicTextBrush", "ClassicToolHoverBorderBrush", "ClassicToolHoverBrush", "ClassicToolPressedBorderBrush", "ClassicToolbarBrush", "ClassicTopLineBrush", "ClassicWarningTextBrush", "ClassicWindowBrush"];

    private static IEnumerable<(string Name, string Xaml)> Checks()
    {
        yield return ("custom control ToolIcon", $"<c:ToolIcon {Ns} Fill='#1E7BD6' Glyph='M16 9v14M9 16h14' />");
        yield return ("custom control CellsPanel", $"<c:CellsPanel {Ns} Height='25' />");
        yield return ("custom control PaneSplitter", $"<c:PaneSplitter {Ns} HorizontalAlignment='Right' />");
        yield return ("style ToolbarButtonStyle", $"<Button {Ns} Style='{{StaticResource ToolbarButtonStyle}}' />");
        yield return ("style ToolbarSeparatorStyle", $"<Border {Ns} Style='{{StaticResource ToolbarSeparatorStyle}}' />");
        yield return ("style CellTextStyle", $"<TextBlock {Ns} Style='{{StaticResource CellTextStyle}}' />");
        yield return ("style FieldLabelStyle", $"<TextBlock {Ns} Style='{{StaticResource FieldLabelStyle}}' />");
        yield return ("style ClassicRowStyle", $"<ListViewItem {Ns} Style='{{StaticResource ClassicRowStyle}}' />");
        yield return ("style DefaultListViewItemStyle", $"<ListViewItem {Ns} Style='{{StaticResource DefaultListViewItemStyle}}' />");
        foreach (var b in Brushes)
            yield return ("brush " + b, $"<Grid {Ns} Background='{{ThemeResource {b}}}' />");
        yield return ("menu bar height resource", $"<MenuBar {Ns}><MenuBar.Resources><x:Double x:Key='MenuBarHeight'>30</x:Double></MenuBar.Resources></MenuBar>");
        yield return ("theme dictionaries in a control", $"<TreeView {Ns}><TreeView.Resources><ResourceDictionary><ResourceDictionary.ThemeDictionaries>"
            + "<ResourceDictionary x:Key='Light'><SolidColorBrush x:Key='TreeViewItemBackgroundSelected' Color='#CCE8FF' /></ResourceDictionary>"
            + "<ResourceDictionary x:Key='Default'><SolidColorBrush x:Key='TreeViewItemBackgroundSelected' Color='#CCE8FF' /></ResourceDictionary>"
            + "<ResourceDictionary x:Key='Dark'><SolidColorBrush x:Key='TreeViewItemBackgroundSelected' Color='#0F3A5F' /></ResourceDictionary>"
            + "</ResourceDictionary.ThemeDictionaries></ResourceDictionary></TreeView.Resources></TreeView>");
        yield return ("tree item", $"<TreeViewItem {Ns} MinHeight='24' Height='24' Padding='0' Margin='0' CornerRadius='0' FontSize='12.5' />");
        yield return ("menu item accelerator text", $"<MenuFlyoutItem {Ns} Text='Open' KeyboardAcceleratorTextOverride='Enter' />");
    }

    /// <summary>Runs every check; returns the failures (empty when all load).</summary>
    public static List<string> Run(Action<string> log)
    {
        var failed = new List<string>();
        foreach (var (name, xaml) in Checks())
        {
            log("check " + name); // the last one in the log is the culprit if WinUI crashes the process
            try
            {
                var o = XamlReader.Load(xaml);
                // Styles and theme brushes are applied when the element is measured.
                if (o is UIElement e) e.Measure(new Windows.Foundation.Size(100, 100));
                log("ok    " + name);
            }
            catch (Exception ex)
            {
                failed.Add($"{name}: {ex.Message.Trim()}");
                log($"FAIL  {name}: {ex}");
            }
        }
        foreach (var key in new[] { "ToolbarButtonStyle", "ClassicRowStyle", "CellTextStyle" })
        {
            bool found = Application.Current.Resources.TryGetValue(key, out _);
            log($"{(found ? "ok  " : "FAIL")}  resource {key} {(found ? "found" : "NOT FOUND")}");
            if (!found) failed.Add($"resource {key} not found");
        }
        return failed;
    }
}
