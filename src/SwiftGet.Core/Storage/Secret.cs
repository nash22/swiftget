using System.Runtime.InteropServices;
using System.Text;

namespace SwiftGet.Core.Storage;

/// <summary>
/// Passwords in the data folder are encrypted with Windows' data protection (DPAPI): only this Windows user can read them.
/// A portable folder taken to another PC keeps the user names, but its passwords must be typed again.
/// </summary>
public static partial class Secret
{
    private const string Dpapi = "dpapi:", Plain = "b64:";

    public static string? Protect(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var bytes = Encoding.UTF8.GetBytes(text);
        // Other systems only run the tests and "swiftget-cli get"; they have no DPAPI.
        if (!OperatingSystem.IsWindows()) return Plain + Convert.ToBase64String(bytes);
        return Run(bytes, protect: true) is { } sealed_ ? Dpapi + Convert.ToBase64String(sealed_) : null;
    }

    /// <summary>The password, or "" when there is none or it was saved by another user or PC.</summary>
    public static string Reveal(string? stored)
    {
        try
        {
            if (stored is null) return "";
            if (stored.StartsWith(Plain, StringComparison.Ordinal)) return Encoding.UTF8.GetString(Convert.FromBase64String(stored[Plain.Length..]));
            if (!stored.StartsWith(Dpapi, StringComparison.Ordinal) || !OperatingSystem.IsWindows()) return "";
            return Run(Convert.FromBase64String(stored[Dpapi.Length..]), protect: false) is { } b ? Encoding.UTF8.GetString(b) : "";
        }
        catch (FormatException) { return ""; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Size;
        public IntPtr Data;
    }

    private static byte[]? Run(byte[] input, bool protect)
    {
        const int noUi = 1; // CRYPTPROTECT_UI_FORBIDDEN
        var pin = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            var from = new Blob { Size = input.Length, Data = pin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(in from, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out var to)
                : CryptUnprotectData(in from, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, noUi, out to);
            if (!ok) return null;
            var result = new byte[to.Size];
            Marshal.Copy(to.Data, result, 0, to.Size);
            LocalFree(to.Data);
            return result;
        }
        finally
        {
            pin.Free();
        }
    }

    [LibraryImport("crypt32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(in Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [LibraryImport("crypt32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(in Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr memory);
}
