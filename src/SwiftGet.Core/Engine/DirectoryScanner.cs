using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using SwiftGet.Core.Util;

namespace SwiftGet.Core.Engine;

/// <summary>A file found in an open directory. <see cref="RelativePath"/> uses "/" and is relative to the scanned folder.</summary>
public sealed record RemoteFile(string Url, string RelativePath, long Size, DateTimeOffset? Modified)
{
    public string Name => RelativePath[(RelativePath.LastIndexOf('/') + 1)..];
    public string Folder => RelativePath.Contains('/') ? RelativePath[..RelativePath.LastIndexOf('/')] : "";
}

public sealed record ScanProgress(int Folders, int Files, string Current);

public sealed class ScanResult
{
    public List<RemoteFile> Files { get; } = new();
    public List<string> Errors { get; } = new();
    public int Folders { get; set; }
    /// <summary>A limit (depth, folders or files) stopped the scan before everything was seen.</summary>
    public bool Truncated { get; set; }
}

public sealed class ScanOptions
{
    /// <summary>0 = only the folder itself; 1 = its sub-folders too; …</summary>
    public int MaxDepth { get; init; } = 3;
    public int MaxFolders { get; init; } = 500;
    public int MaxFiles { get; init; } = 20_000;
}

/// <summary>
/// Lists the files of an "open directory": a web server's folder listing ("Index of /…" from Apache, nginx,
/// IIS, lighttpd, Caddy, Python's http.server…) or an FTP folder. Only links below the scanned folder are
/// followed, so navigation, parent folders and sorting links are ignored.
/// </summary>
public sealed class DirectoryScanner(HttpClient http, FtpOptions ftp)
{
    private const int MaxPageBytes = 8 * 1024 * 1024;

    public async Task<ScanResult> ScanAsync(Uri root, ScanOptions options, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        root = AsFolder(root);
        var result = new ScanResult();
        if (root.Scheme is "ftp" or "ftps") await ScanFtpAsync(root, options, result, progress, ct).ConfigureAwait(false);
        else await ScanHttpAsync(root, options, result, progress, ct).ConfigureAwait(false);
        result.Files.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public static Uri AsFolder(Uri u)
    {
        if (u.AbsolutePath.EndsWith('/')) return u;
        var b = new UriBuilder(u) { Path = u.AbsolutePath + "/", Query = "", Fragment = "" };
        return b.Uri;
    }

    /// <summary>Whether an address looks like a folder rather than a file (ends with "/").</summary>
    public static bool LooksLikeFolder(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps"
           && u.AbsolutePath.EndsWith('/') && u.Query.Length == 0;

    // ---------------------------------------------------------------- HTTP

    private async Task ScanHttpAsync(Uri root, ScanOptions o, ScanResult result, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var queue = new Queue<(Uri Folder, int Depth)>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { root.AbsoluteUri };
        var files = new HashSet<string>(StringComparer.Ordinal);
        queue.Enqueue((root, 0));
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (folder, depth) = queue.Dequeue();
            if (result.Folders >= o.MaxFolders) { result.Truncated = true; break; }
            result.Folders++;
            progress?.Report(new ScanProgress(result.Folders, result.Files.Count, folder.AbsoluteUri));

            string html;
            try { html = await GetPageAsync(folder, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                result.Errors.Add($"{folder.AbsoluteUri}: {DownloadException.From(e).Message}");
                continue;
            }

            foreach (var (link, size) in ParseListing(html, folder))
            {
                if (link.AbsolutePath.EndsWith('/'))
                {
                    if (depth >= o.MaxDepth) { result.Truncated = true; continue; }
                    if (seen.Add(link.AbsoluteUri)) queue.Enqueue((link, depth + 1));
                    continue;
                }
                if (!files.Add(link.AbsoluteUri)) continue;
                if (result.Files.Count >= o.MaxFiles) { result.Truncated = true; return; }
                var rel = Uri.UnescapeDataString(link.AbsolutePath[root.AbsolutePath.Length..]);
                result.Files.Add(new RemoteFile(link.AbsoluteUri, rel, size, null));
            }
        }
    }

    private async Task<string> GetPageAsync(Uri folder, CancellationToken ct)
    {
        using var req = new RequestInfo(folder.AbsoluteUri).Create();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw DownloadException.FromStatus(resp.StatusCode, resp.ReasonPhrase);
        var type = resp.Content.Headers.ContentType?.MediaType ?? "";
        if (type.Length > 0 && !type.Contains("html", StringComparison.OrdinalIgnoreCase))
            throw new DownloadException($"Not a folder listing (the server sent {type})", transient: false);
        await using var s = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buf, timeout.Token).ConfigureAwait(false)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > MaxPageBytes) break;
        }
        var charset = resp.Content.Headers.ContentType?.CharSet;
        Encoding enc;
        try { enc = string.IsNullOrEmpty(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset.Trim('"')); }
        catch (ArgumentException) { enc = Encoding.UTF8; }
        return enc.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static readonly Regex Anchor = new(
        @"<a\s[^>]*?href\s*=\s*(?:""(?<h>[^""]*)""|'(?<h>[^']*)'|(?<h>[^\s>]+))[^>]*>(?<text>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex SizeToken = new(@"^(?<n>\d+(?:[.,]\d+)?)\s?(?<u>[KMGTP])?(?:i?B)?$|^(?<n>\d+)\s?bytes?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The child links of a listing page (folders end with "/"), with the size shown next to each file when there is one.</summary>
    internal static List<(Uri Link, long Size)> ParseListing(string html, Uri page)
    {
        var list = new List<(Uri, long)>();
        var matches = Anchor.Matches(html);
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var href = WebUtility.HtmlDecode(m.Groups["h"].Value).Trim();
            if (href.Length == 0 || href.StartsWith('?') || href.StartsWith('#')
                || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(page, href, out var link)) continue;
            if (link.Scheme != page.Scheme || !string.Equals(link.Authority, page.Authority, StringComparison.OrdinalIgnoreCase)) continue;
            // Only what is below this folder: no parent, no siblings, no breadcrumb, no sorting links.
            if (!link.AbsolutePath.StartsWith(page.AbsolutePath, StringComparison.Ordinal) || link.AbsolutePath == page.AbsolutePath) continue;
            if (link.Query.Length > 0) continue;
            link = new UriBuilder(link) { Fragment = "" }.Uri;

            long size = -1;
            if (!link.AbsolutePath.EndsWith('/'))
            {
                // The text between this link and the next one is the row: date, time, size.
                int start = m.Index + m.Length;
                int end = i + 1 < matches.Count ? matches[i + 1].Index : Math.Min(html.Length, start + 400);
                size = SizeFrom(WebUtility.HtmlDecode(Tags.Replace(html[start..Math.Min(end, start + 400)], " ")));
            }
            list.Add((link, size));
        }
        return list;
    }

    /// <summary>The last size-looking word of a listing row ("1.2M", "512K", "123456", "3.5 GiB"); dates and times are skipped.</summary>
    internal static long SizeFrom(string row)
    {
        var words = row.Split([' ', '\t', '\r', '\n', '\u00a0'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = words.Length - 1; i >= 0; i--)
        {
            var w = words[i];
            // "3.5 GiB": a number followed by its unit as the next word.
            if (i + 1 < words.Length && Regex.IsMatch(words[i + 1], @"^(?:[KMGTP]i?B|B|bytes?)$", RegexOptions.IgnoreCase)
                && Regex.IsMatch(w, @"^\d+(?:[.,]\d+)?$"))
                w += words[i + 1];
            var m = SizeToken.Match(w);
            if (!m.Success) continue;
            if (!double.TryParse(m.Groups["n"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) continue;
            int pow = m.Groups["u"].Success ? "KMGTP".IndexOf(char.ToUpperInvariant(m.Groups["u"].Value[0])) + 1 : 0;
            return (long)(n * Math.Pow(1024, pow));
        }
        return -1;
    }

    // ---------------------------------------------------------------- FTP

    private async Task ScanFtpAsync(Uri root, ScanOptions o, ScanResult result, IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        var target = FtpTarget.Parse(root);
        FtpConnection conn;
        try { conn = await FtpConnection.OpenAsync(target, ftp, ct).ConfigureAwait(false); }
        catch (FtpReplyException e) { result.Errors.Add(e.ToDownloadException().Message); return; }
        catch (Exception e) when (e is not OperationCanceledException) { result.Errors.Add(DownloadException.From(e).Message); return; }

        await using (conn)
        {
            var queue = new Queue<(string Path, string Rel, int Depth)>();
            queue.Enqueue((target.Path, "", 0));
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (path, rel, depth) = queue.Dequeue();
                if (result.Folders >= o.MaxFolders) { result.Truncated = true; break; }
                result.Folders++;
                progress?.Report(new ScanProgress(result.Folders, result.Files.Count, path));
                IReadOnlyList<FtpEntry> entries;
                try { entries = await conn.ListAsync(path, ct).ConfigureAwait(false); }
                catch (FtpReplyException e) { result.Errors.Add($"{path}: {e.Message}"); continue; }
                foreach (var e in entries)
                {
                    var childPath = path.TrimEnd('/') + "/" + e.Name;
                    var childRel = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                    if (e.IsDirectory)
                    {
                        if (depth >= o.MaxDepth) { result.Truncated = true; continue; }
                        queue.Enqueue((childPath, childRel, depth + 1));
                        continue;
                    }
                    if (result.Files.Count >= o.MaxFiles) { result.Truncated = true; return; }
                    var url = new UriBuilder(root) { Path = childPath }.Uri.AbsoluteUri;
                    result.Files.Add(new RemoteFile(url, childRel, e.Size, e.Modified));
                }
            }
        }
    }
}
