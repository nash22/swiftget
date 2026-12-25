using System.Runtime.InteropServices;

namespace SwiftGet.App.Services;

/// <summary>A picture of one of SwiftGet's own windows, frame included.</summary>
internal sealed partial record WindowPicture(byte[] Pixels, int Width, int Height)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
    }

    /// <param name="fromScreen">Copies that part of the screen: open menus are windows of their own and only show this way.</param>
    public static WindowPicture? Take(IntPtr hwnd, bool fromScreen)
    {
        const int DWMWA_EXTENDED_FRAME_BOUNDS = 9, PW_RENDERFULLCONTENT = 2;
        const uint SRCCOPY_CAPTUREBLT = 0x40CC0020;
        if (!GetWindowRect(hwnd, out var window)) return null;
        // Windows 10 and 11 have an invisible border around a window; only what is seen goes into the picture.
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var seen, Marshal.SizeOf<RECT>()) != 0) seen = window;
        int fullW = window.Right - window.Left, fullH = window.Bottom - window.Top, w = seen.Right - seen.Left, h = seen.Bottom - seen.Top;
        int dx = seen.Left - window.Left, dy = seen.Top - window.Top;
        if (w <= 0 || h <= 0 || dx < 0 || dy < 0 || dx + w > fullW || dy + h > fullH) return null;

        IntPtr screen = GetDC(IntPtr.Zero), dc = CreateCompatibleDC(screen), bitmap = IntPtr.Zero, before = IntPtr.Zero;
        try
        {
            var info = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = fullW, Height = -fullH, Planes = 1, BitCount = 32 };
            bitmap = CreateDIBSection(screen, in info, 0, out var bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) return null;
            before = SelectObject(dc, bitmap);
            bool ok = fromScreen
                ? BitBlt(dc, 0, 0, fullW, fullH, screen, window.Left, window.Top, SRCCOPY_CAPTUREBLT)
                : PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT);
            if (!ok) return null;
            _ = GdiFlush();
            var pixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
                Marshal.Copy(bits + ((dy + y) * fullW + dx) * 4, pixels, y * w * 4, w * 4);
            return new WindowPicture(pixels, w, h);
        }
        finally
        {
            if (before != IntPtr.Zero) SelectObject(dc, before);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            DeleteDC(dc);
            _ = ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetDC(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(IntPtr hwnd, IntPtr dc);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateCompatibleDC(IntPtr dc);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr CreateDIBSection(IntPtr dc, in BITMAPINFOHEADER info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial IntPtr SelectObject(IntPtr dc, IntPtr obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(IntPtr dest, int x, int y, int w, int h, IntPtr source, int sx, int sy, uint rop);

    [LibraryImport("gdi32.dll")]
    private static partial int GdiFlush();

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(IntPtr obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(IntPtr dc);
}
