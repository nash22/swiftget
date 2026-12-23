namespace SwiftGet.Core.Models;

/// <summary>The file-type categories of the classic layout, and which extensions belong to each.</summary>
public static class Categories
{
    public const string General = "General";
    public const string Compressed = "Compressed";
    public const string Documents = "Documents";
    public const string Music = "Music";
    public const string Programs = "Programs";
    public const string Video = "Video";

    /// <summary>In the order the category tree shows them.</summary>
    public static readonly IReadOnlyList<string> All = [Compressed, Documents, Music, Programs, Video];

    private static readonly Dictionary<string, string> ByExtension = Build(new()
    {
        [Compressed] = "zip rar 7z gz tgz bz2 tbz2 xz txz zst tar arj lzh lz lzma cab z ace sit sitx sea r00 r01 r02",
        [Documents] = "pdf doc docx xls xlsx xlsm ppt pptx pps ppsx odt ods odp rtf txt csv md epub mobi djvu xps chm",
        [Music] = "mp3 wav wma ogg oga flac m4a aac opus aif aiff ape mka mid midi",
        [Programs] = "exe msi msix msixbundle appx appxbundle iso img dmg pkg deb rpm apk appimage bin run",
        [Video] = "mp4 m4v mkv avi mov wmv webm flv mpg mpeg ts m2ts 3gp ogv vob rm rmvb asf",
    });

    private static Dictionary<string, string> Build(Dictionary<string, string> spec)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cat, exts) in spec)
            foreach (var e in exts.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                map["." + e] = cat;
        return map;
    }

    /// <summary>The category a file name falls into; <see cref="General"/> when the extension is not known.</summary>
    public static string Detect(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return General;
        var name = fileName;
        // "archive.tar.gz" -> ".gz" is enough; "part.r01" counts as compressed.
        var ext = Path.GetExtension(name);
        return ext.Length > 0 && ByExtension.TryGetValue(ext, out var c) ? c : General;
    }
}
