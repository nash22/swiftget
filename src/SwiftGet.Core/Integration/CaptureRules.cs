using System.Text.Json.Nodes;
using SwiftGet.Core.Models;

namespace SwiftGet.Core.Integration;

/// <summary>
/// Which links SwiftGet takes over: from the browser (the extension applies these rules itself)
/// and from the clipboard. Same file types and format as SwiftGet 2.
/// </summary>
public sealed record CaptureRules
{
    public const string DefaultTypes =
        "3gp 7z aac ace aif apk arj asf avi bin bz2 deb dmg exe gz gzip img iso lzh m4a m4v mkv " +
        "mov mp3 mp4 mpa mpe mpeg mpg msi msu ogg ogv pdf pkg plj pps ppt qt r0* r1* ra rar rm " +
        "rmvb rpm sea sit sitx tar tif tiff torrent wav webm wma wmv xz z zip zst";

    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Types { get; init; } = [];
    public int MinSizeKB { get; init; }
    public IReadOnlyList<string> ExcludeSites { get; init; } = [];

    public static CaptureRules From(AppSettings s) => new()
    {
        Enabled = s.CaptureEnabled,
        Types = SplitTypes(s.CaptureTypes),
        MinSizeKB = Math.Max(0, s.CaptureMinKB),
        ExcludeSites = (s.CaptureExcludeSites ?? "").Replace(',', ' ')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant().TrimStart('.')).Distinct().ToList(),
    };

    public static List<string> SplitTypes(string? types) => (types ?? "")
        .Split([' ', ',', ';', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(t => t.TrimStart('.', '*').ToLowerInvariant()).Where(t => t.Length > 0).Distinct().ToList();

    /// <summary>
    /// The object the extension asks for with {"type":"rules"}. "videoButton" stays off until SwiftGet 3 can
    /// download from video pages, so the extension does not show a button that would do nothing.
    /// </summary>
    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["types"] = new JsonArray(Types.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        ["minSizeKB"] = MinSizeKB,
        ["excludeSites"] = new JsonArray(ExcludeSites.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        ["videoButton"] = false,
    };

    public static string ExtensionOf(string? nameOrUrl)
    {
        if (string.IsNullOrEmpty(nameOrUrl)) return "";
        var clean = nameOrUrl.Split('?', '#')[0];
        var slash = Math.Max(clean.LastIndexOf('/'), clean.LastIndexOf('\\'));
        var name = slash >= 0 ? clean[(slash + 1)..] : clean;
        try { name = Uri.UnescapeDataString(name); } catch (UriFormatException) { }
        var dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToLowerInvariant() : "";
    }

    public bool TypeMatches(string ext)
        => ext.Length > 0 && Types.Any(t => t.EndsWith('*') ? ext.StartsWith(t[..^1], StringComparison.Ordinal) : ext == t);

    public bool SiteExcluded(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return ExcludeSites.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));
    }

    /// <summary>Whether a copied text is one link to a file SwiftGet should offer to download.</summary>
    public bool MatchesLink(string? text)
    {
        if (!Enabled || text is null) return false;
        var t = text.Trim();
        if (t.Length == 0 || t.Length > 4096 || t.Any(char.IsWhiteSpace)) return false;
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ftp" or "ftps")) return false;
        return !SiteExcluded(uri) && TypeMatches(ExtensionOf(uri.AbsolutePath));
    }
}
