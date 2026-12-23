using System.Text;

namespace SwiftGet.Core.Util;

public static class FileNames
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>A name that is valid on Windows (the strictest target), whatever OS we run on.</summary>
    public static string Sanitize(string? name, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 32 || "<>:\"/\\|?*".Contains(ch)) sb.Append('_');
            else sb.Append(ch);
        }
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length == 0) return fallback;
        var stem = s.Split('.')[0];
        if (Reserved.Contains(stem)) s = "_" + s;
        if (s.Length > 200)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length > 20) ext = "";
            s = s[..(200 - ext.Length)] + ext;
        }
        return s;
    }

    /// <summary>The file name a URL points at, or null when its path has none.</summary>
    public static string? FromUrl(Uri uri)
    {
        var last = uri.AbsolutePath.TrimEnd('/');
        var slash = last.LastIndexOf('/');
        if (slash >= 0) last = last[(slash + 1)..];
        if (last.Length == 0) return null;
        try { last = Uri.UnescapeDataString(last); } catch (UriFormatException) { }
        return last.Length == 0 ? null : Sanitize(last);
    }

    /// <summary>"name.ext", "name (2).ext", "name (3).ext"… — the first that <paramref name="taken"/> says is free.</summary>
    public static string Unique(string directory, string fileName, Func<string, bool> taken)
    {
        var path = Path.Combine(directory, fileName);
        if (!taken(path)) return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 2; i < 10000; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!taken(Path.Combine(directory, candidate))) return candidate;
        }
        return $"{stem} ({Guid.NewGuid():N}){ext}";
    }
}
