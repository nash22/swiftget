using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;

namespace SwiftGet.App.Services;

/// <summary>Bits of Windows that WinUI does not cover: a dark title bar, and telling Explorer about file types.</summary>
internal static partial class WindowChrome
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int SHCNE_ASSOCCHANGED = 0x08000000;

    /// <summary>Makes the system title bar dark in the dark theme (Windows 10 20H1 and later; ignored elsewhere).</summary>
    public static void ApplyTheme(AppWindow window)
    {
        if (!Controls.UiBrushes.Dark) return;
        try
        {
            int on = 1;
            _ = DwmSetWindowAttribute(Win32Interop.GetWindowFromWindowId(window.Id), DWMWA_USE_IMMERSIVE_DARK_MODE, ref on, sizeof(int));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    /// <summary>Explorer re-reads file types and icons (after .torrent or magnet: changed).</summary>
    public static void FileTypesChanged()
    {
        try { SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
