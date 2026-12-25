using System.Net;
using System.Net.Http.Headers;
using SwiftGet.Core.Util;

namespace SwiftGet.Core.Engine;

/// <summary>What the server says about a URL before downloading it.</summary>
public sealed record ProbeResult(
    long TotalBytes,
    bool Resumable,
    string FileName,
    string? ETag,
    string? LastModified,
    string? ContentType,
    Uri FinalUri);

/// <summary>Headers that go with every request for one download.</summary>
public sealed record RequestInfo(string Url, string? Referrer = null, string? Cookies = null, string? UserAgent = null, Models.Login? Login = null)
{
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) SwiftGet/3.0";

    public HttpRequestMessage Create(Uri? uri = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, uri ?? new Uri(Url));
        req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrWhiteSpace(UserAgent) ? DefaultUserAgent : UserAgent);
        // Ranges must refer to the bytes on disk, so never let the server compress the body.
        req.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        req.Headers.TryAddWithoutValidation("Accept", "*/*");
        if (!string.IsNullOrWhiteSpace(Referrer)) req.Headers.TryAddWithoutValidation("Referer", Referrer);
        if (!string.IsNullOrWhiteSpace(Cookies)) req.Headers.TryAddWithoutValidation("Cookie", Cookies);
        // Basic login. HttpClient drops this header when the server redirects, so it never reaches another site.
        if (Login is { User.Length: > 0 } l)
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{l.User}:{l.Password}")));
        return req;
    }
}

public static class Prober
{
    /// <summary>
    /// Asks for the first byte only. A 206 answer means the server can resume and split the file;
    /// a 200 answer means it cannot, and the file must be fetched in one piece.
    /// </summary>
    public static async Task<ProbeResult> ProbeAsync(HttpClient client, RequestInfo info, CancellationToken ct)
    {
        if (!Uri.TryCreate(info.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new DownloadException("Not a valid http or https address", transient: false);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        HttpResponseMessage resp;
        try
        {
            resp = await SendAsync(client, info, uri, r => r.Headers.Range = new RangeHeaderValue(0, 0), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DownloadException("Connection timed out", transient: true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw DownloadException.From(e);
        }

        using (resp)
        {
            var final = resp.RequestMessage?.RequestUri ?? uri;
            long total;
            bool resumable;
            switch (resp.StatusCode)
            {
                case HttpStatusCode.PartialContent:
                    total = resp.Content.Headers.ContentRange?.Length ?? -1;
                    resumable = true;
                    break;
                case HttpStatusCode.OK:
                    total = resp.Content.Headers.ContentLength ?? -1;
                    resumable = false;
                    break;
                case HttpStatusCode.RequestedRangeNotSatisfiable:
                    // Only an empty file has no byte 0.
                    total = resp.Content.Headers.ContentRange?.Length ?? 0;
                    if (total != 0) throw DownloadException.FromStatus(resp.StatusCode, resp.ReasonPhrase);
                    resumable = false;
                    break;
                default:
                    throw DownloadException.FromStatus(resp.StatusCode, resp.ReasonPhrase);
            }

            var name = NameFrom(resp.Content.Headers.ContentDisposition) ?? FileNames.FromUrl(final) ?? "download";
            var etag = resp.Headers.ETag?.ToString();
            var lastMod = resp.Content.Headers.LastModified?.ToString("R");
            return new ProbeResult(total, resumable, name, etag, lastMod, resp.Content.Headers.ContentType?.MediaType, final);
        }
    }

    /// <summary>
    /// Sends the request. HttpClient drops the login on a redirect; when the same site then asks for it (http to https, or
    /// another folder), it is sent once more to that address. It never goes to another site or from https back to http.
    /// </summary>
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, RequestInfo info, Uri uri,
        Action<HttpRequestMessage> setup, CancellationToken ct)
    {
        HttpResponseMessage resp;
        using (var req = info.Create(uri))
        {
            setup(req);
            resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        if (resp.StatusCode != HttpStatusCode.Unauthorized || info.Login is null || resp.RequestMessage?.RequestUri is not { } final
            || final == uri || !final.Host.Equals(uri.Host, StringComparison.OrdinalIgnoreCase)
            || (uri.Scheme == "https" && final.Scheme != "https")) return resp;
        resp.Dispose();
        using var again = info.Create(final);
        setup(again);
        return await client.SendAsync(again, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    internal static string? NameFrom(ContentDispositionHeaderValue? cd)
    {
        if (cd is null) return null;
        var raw = cd.FileNameStar;
        if (string.IsNullOrWhiteSpace(raw)) raw = cd.FileName;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim().Trim('"');
        // Some servers send UTF-8 bytes in the plain filename= parameter; .NET reads them as Latin-1.
        if (cd.FileNameStar is null && raw.All(c => c < 256) && raw.Any(c => c > 127))
        {
            try
            {
                var bytes = raw.Select(c => (byte)c).ToArray();
                var utf8 = new System.Text.UTF8Encoding(false, true).GetString(bytes);
                raw = utf8;
            }
            catch (System.Text.DecoderFallbackException) { }
        }
        raw = raw.Replace('\\', '/');
        var slash = raw.LastIndexOf('/');
        if (slash >= 0) raw = raw[(slash + 1)..];
        return FileNames.Sanitize(raw);
    }
}
