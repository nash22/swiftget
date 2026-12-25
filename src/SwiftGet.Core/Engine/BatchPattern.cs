using System.Globalization;
using System.Text.RegularExpressions;

namespace SwiftGet.Core.Engine;

/// <summary>
/// Numbered addresses: "https://site/img*.jpg" with 1 to 100 → img001.jpg … img100.jpg; or letters, a to z.
/// </summary>
public static partial class BatchPattern
{
    public const int MaxCount = 10_000;

    /// <summary>Digits: <paramref name="width"/> is the least number of digits (3 → 001).</summary>
    public static List<string> Numbers(string pattern, long from, long to, int width)
    {
        Check(pattern);
        if (from < 0 || to < 0) throw new FormatException("The numbers cannot be negative.");
        CheckCount(Math.Abs(to - from) + 1);
        var list = new List<string>();
        for (long n = from; ; n += from <= to ? 1 : -1)
        {
            list.Add(pattern.Replace("*", n.ToString(CultureInfo.InvariantCulture).PadLeft(Math.Clamp(width, 1, 18), '0')));
            if (n == to) return list;
        }
    }

    public static List<string> Letters(string pattern, char from, char to)
    {
        Check(pattern);
        if (!char.IsAsciiLetter(from) || !char.IsAsciiLetter(to) || char.IsAsciiLetterUpper(from) != char.IsAsciiLetterUpper(to))
            throw new FormatException("Use two letters of the same kind, like a to z or A to Z.");
        var list = new List<string>();
        for (char c = from; ; c = (char)(c + (from <= to ? 1 : -1)))
        {
            list.Add(pattern.Replace("*", c.ToString()));
            if (c == to) return list;
        }
    }

    private static void Check(string pattern)
    {
        if (!pattern.Contains('*')) throw new FormatException("Put a * in the address where the number or letter goes.");
        if (!Uri.TryCreate(pattern.Replace("*", "1"), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "ftp" or "ftps"))
            throw new FormatException("That is not an http, https, ftp or ftps address.");
    }

    private static void CheckCount(long count)
    {
        if (count > MaxCount) throw new FormatException($"That is {count} files; at most {MaxCount} at once.");
    }

    /// <summary>
    /// Turns the last number in an address into a pattern: ".../img007.jpg" → (".../img*.jpg", 7, 3). Null without one.
    /// </summary>
    public static (string Pattern, long Number, int Width)? Suggest(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        int nameAt = url.LastIndexOf('/') + 1;
        if (nameAt <= url.IndexOf("://", StringComparison.Ordinal) + 3) return null;
        var m = Digits().Matches(url[nameAt..]).LastOrDefault(x => x.Length <= 9);
        if (m is null) return null;
        int at = nameAt + m.Index;
        return (url[..at] + "*" + url[(at + m.Length)..], long.Parse(m.Value, CultureInfo.InvariantCulture), m.Length);
    }

    /// <summary>Every web and FTP address in a text (a clipboard with a list of links), in order, each once.</summary>
    public static List<string> LinksIn(string text)
        => Links().Matches(text).Select(m => m.Value.TrimEnd('.', ',', ';', ')', ']', '\'', '"')).Distinct()
            .Where(s => Uri.TryCreate(s, UriKind.Absolute, out _)).Take(MaxCount).ToList();

    [GeneratedRegex(@"\d+")] private static partial Regex Digits();
    [GeneratedRegex(@"\b(?:https?|ftps?)://[^\s<>""]+", RegexOptions.IgnoreCase)] private static partial Regex Links();
}
