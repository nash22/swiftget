using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SwiftGet.Tests;

/// <summary>
/// A small web server for the tests. Paths:
///   /file/{name}?size=N        a file with Range support (206), ETag
///   /norange/{name}?size=N     ignores Range, always 200 with the whole file
///   /unknown/{name}?size=N     no Content-Length (chunked), no Range
///   /disposition?size=N&amp;name=X  Content-Disposition: attachment; filename*=UTF-8''X
///   /flaky/{name}?size=N&amp;drops=K   the first K bodies stop half way (connection reset)
///   /status/{code}             answers with that status code
///   /fail-then-ok/{name}?size=N&amp;fails=K   the first K requests get 503
///   /etag/{name}?size=N        ETag changes after <see cref="ChangeEtag"/>
/// Bodies are deterministic: byte i = (i * 31 + 7) mod 251, so any part can be checked.
/// <see cref="BytesPerSecond"/> slows every body down when set.
/// </summary>
public sealed class TestServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string BaseUrl { get; }
    public ConcurrentDictionary<string, int> Hits { get; } = new();
    public ConcurrentQueue<string> Ranges { get; } = new();
    public long BytesSent;
    public volatile int BytesPerSecond;
    private volatile int _etagVersion = 1;

    public void ChangeEtag() => _etagVersion++;

    /// <summary>Fixed files served under /static/… (with Range support), e.g. a video and its page.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, (byte[] Data, string Type)> Static { get; } = new();

    public static byte ByteAt(long i) => (byte)((i * 31 + 7) % 251);

    public static byte[] Expected(long size)
    {
        var b = new byte[size];
        for (long i = 0; i < size; i++) b[i] = ByteAt(i);
        return b;
    }

    private TestServer(WebApplication app, string url) { _app = app; BaseUrl = url; }

    public static async Task<TestServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        TestServer? self = null;
        app.Run(ctx => self!.Handle(ctx));
        await app.StartAsync();
        var addr = app.Urls.First();
        self = new TestServer(app, addr.TrimEnd('/'));
        return self;
    }

    public string Url(string path) => BaseUrl + path;

    private int Hit(string key) => Hits.AddOrUpdate(key, 1, (_, n) => n + 1);

    private async Task Handle(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var q = ctx.Request.Query;
        long size = long.TryParse(q["size"], out var s) ? s : 1024;
        var parts = path.Trim('/').Split('/');
        var kind = parts[0];
        int n = Hit(path);
        var range = ctx.Request.Headers.Range.ToString();
        if (range.Length > 0) Ranges.Enqueue(range);

        switch (kind)
        {
            case "file":
                await ServeFile(ctx, size, ranges: true, etag: "\"v1\"");
                return;
            case "auth":
                // Basic login bob / s3cret:pw; "/auth/moved/x" redirects to "/auth/x" first.
                if (parts.Length > 1 && parts[1] == "moved")
                {
                    ctx.Response.Redirect("/auth/" + parts[^1] + ctx.Request.QueryString);
                    return;
                }
                if (ctx.Request.Headers.Authorization.ToString() != "Basic " + Convert.ToBase64String("bob:s3cret:pw"u8.ToArray()))
                {
                    ctx.Response.StatusCode = 401;
                    ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"x\"";
                    return;
                }
                await ServeFile(ctx, size, ranges: true, etag: "\"a1\"");
                return;
            case "etag":
                await ServeFile(ctx, size, ranges: true, etag: $"\"v{_etagVersion}\"");
                return;
            case "norange":
                await ServeFile(ctx, size, ranges: false, etag: null);
                return;
            case "unknown":
                ctx.Response.StatusCode = 200;
                await WriteBody(ctx, 0, size, contentLength: false);
                return;
            case "disposition":
                ctx.Response.Headers.ContentDisposition = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(q["name"].ToString());
                await ServeFile(ctx, size, ranges: true, etag: null);
                return;
            case "flaky":
            {
                int drops = int.TryParse(q["drops"], out var d) ? d : 1;
                bool isProbe = range == "bytes=0-0";
                if (!isProbe && Hit(path + "#body") <= drops)
                {
                    // Send half the requested part, then reset the connection.
                    var (from, to) = ParseRange(range, size) ?? (0, size - 1);
                    ctx.Response.StatusCode = range.Length > 0 ? 206 : 200;
                    if (range.Length > 0) ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
                    ctx.Response.ContentLength = to - from + 1;
                    await WriteRaw(ctx, from, from + (to - from + 1) / 2);
                    ctx.Abort();
                    return;
                }
                await ServeFile(ctx, size, ranges: true, etag: "\"f1\"");
                return;
            }
            case "static":
            {
                var key = Uri.UnescapeDataString(path["/static/".Length..]);
                if (!Static.TryGetValue(key, out var f)) { ctx.Response.StatusCode = 404; return; }
                ctx.Response.ContentType = f.Type;
                ctx.Response.Headers.AcceptRanges = "bytes";
                var rh = ctx.Request.Headers.Range.ToString();
                long from = 0, to = f.Data.Length - 1;
                if (rh.Length > 0 && ParseRange(rh, f.Data.Length) is var (a, b))
                {
                    if (a >= f.Data.Length) { ctx.Response.StatusCode = 416; return; }
                    (from, to) = (a, b);
                    ctx.Response.StatusCode = 206;
                    ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{f.Data.Length}";
                }
                ctx.Response.ContentLength = to - from + 1;
                await WriteBytes(ctx, f.Data, from, to + 1);
                return;
            }
            case "listing":
                await ServeListing(ctx, parts.Length > 1 ? parts[1] : "apache", path);
                return;
            case "status":
                ctx.Response.StatusCode = int.Parse(parts[1]);
                return;
            case "fail-then-ok":
            {
                int fails = int.TryParse(q["fails"], out var f) ? f : 1;
                if (n <= fails) { ctx.Response.StatusCode = 503; return; }
                await ServeFile(ctx, size, ranges: true, etag: "\"x\"");
                return;
            }
            default:
                ctx.Response.StatusCode = 404;
                return;
        }
    }

    /// <summary>The virtual tree behind /listing/apache/ and /listing/nginx/.</summary>
    public static readonly IReadOnlyDictionary<string, long> ListingFiles = new Dictionary<string, long>
    {
        ["setup.exe"] = 120_000,
        ["Big Movie.mkv"] = 50_000,
        ["docs/report.pdf"] = 30_000,
        ["docs/readme.txt"] = 1_000,
        ["docs/deep/x.zip"] = 20_000,
    };

    private async Task ServeListing(HttpContext ctx, string style, string path)
    {
        var prefix = $"/listing/{style}/";
        var rel = Uri.UnescapeDataString(path.Length >= prefix.Length ? path[prefix.Length..] : "");
        if (!path.EndsWith('/'))
        {
            if (!ListingFiles.TryGetValue(rel, out var size)) { ctx.Response.StatusCode = 404; return; }
            await ServeFile(ctx, size, ranges: true, etag: "\"l\"");
            return;
        }
        var folders = ListingFiles.Keys.Where(k => k.StartsWith(rel) && k.Length > rel.Length && k[rel.Length..].Contains('/'))
            .Select(k => k[rel.Length..].Split('/')[0] + "/").Distinct().ToList();
        var files = ListingFiles.Where(kv => kv.Key.StartsWith(rel) && !kv.Key[rel.Length..].Contains('/'))
            .Select(kv => (Name: kv.Key[rel.Length..], kv.Value)).ToList();
        if (folders.Count == 0 && files.Count == 0) { ctx.Response.StatusCode = 404; return; }
        var sb = new System.Text.StringBuilder();
        string Esc(string n) => Uri.EscapeDataString(n.TrimEnd('/')) + (n.EndsWith('/') ? "/" : "");
        if (style == "apache")
        {
            sb.Append($"<html><head><title>Index of {path}</title></head><body><h1>Index of {path}</h1><table>");
            sb.Append("<tr><th><a href=\"?C=N;O=D\">Name</a></th><th><a href=\"?C=M;O=A\">Last modified</a></th><th><a href=\"?C=S;O=A\">Size</a></th></tr>");
            sb.Append("<tr><td><a href=\"/listing/\">Parent Directory</a></td><td>&nbsp;</td><td align=\"right\">  - </td></tr>");
            foreach (var f in folders) sb.Append($"<tr><td><a href=\"{Esc(f)}\">{f}</a></td><td align=\"right\">2026-12-24 10:00  </td><td align=\"right\">  - </td></tr>");
            foreach (var (n, size) in files)
                sb.Append($"<tr><td><a href=\"{Esc(n)}\">{n}</a></td><td align=\"right\">2026-12-24 10:00  </td><td align=\"right\">{(size >= 1024 ? (size / 1024) + "K" : size.ToString())}</td></tr>");
            sb.Append("</table><address>Apache Server</address><a href=\"https://other.example/mirror.zip\">mirror</a> <a href=\"/\">home</a></body></html>");
        }
        else
        {
            sb.Append($"<html><head><title>Index of {path}</title></head><body><h1>Index of {path}</h1><hr><pre><a href=\"../\">../</a>\n");
            foreach (var f in folders) sb.Append($"<a href=\"{Esc(f)}\">{f}</a>{new string(' ', 40)}24-Dec-2026 10:00                   -\n");
            foreach (var (n, size) in files) sb.Append($"<a href=\"{Esc(n)}\">{n}</a>{new string(' ', 30)}24-Dec-2026 10:00   {size,12}\n");
            sb.Append("</pre><hr></body></html>");
        }
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(sb.ToString());
    }

    private static (long, long)? ParseRange(string header, long size)
    {
        if (!header.StartsWith("bytes=")) return null;
        var spec = header[6..].Split(',')[0].Split('-');
        if (!long.TryParse(spec[0], out var from)) return null;
        long to = spec.Length > 1 && long.TryParse(spec[1], out var t) ? Math.Min(t, size - 1) : size - 1;
        return (from, to);
    }

    private async Task ServeFile(HttpContext ctx, long size, bool ranges, string? etag)
    {
        if (etag is not null) ctx.Response.Headers.ETag = etag;
        if (ranges) ctx.Response.Headers.AcceptRanges = "bytes";
        var header = ctx.Request.Headers.Range.ToString();
        var ifRange = ctx.Request.Headers.IfRange.ToString();
        bool useRange = ranges && header.Length > 0 && (ifRange.Length == 0 || ifRange == etag);
        if (useRange && ParseRange(header, size) is var (from, to))
        {
            if (from >= size)
            {
                ctx.Response.StatusCode = 416;
                ctx.Response.Headers.ContentRange = $"bytes */{size}";
                return;
            }
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
            ctx.Response.ContentLength = to - from + 1;
            await WriteRaw(ctx, from, to + 1);
            return;
        }
        ctx.Response.StatusCode = 200;
        await WriteBody(ctx, 0, size, contentLength: true);
    }

    private async Task WriteBytes(HttpContext ctx, byte[] data, long from, long toExclusive)
    {
        long pos = from;
        try
        {
            while (pos < toExclusive)
            {
                int len = (int)Math.Min(16 * 1024, toExclusive - pos);
                int bps = BytesPerSecond;
                if (bps > 0) len = Math.Min(len, Math.Max(1024, bps / 20));
                await ctx.Response.Body.WriteAsync(data.AsMemory((int)pos, len), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                Interlocked.Add(ref BytesSent, len);
                pos += len;
                if (bps > 0) await Task.Delay(TimeSpan.FromSeconds((double)len / bps), ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    private async Task WriteBody(HttpContext ctx, long from, long toExclusive, bool contentLength)
    {
        if (contentLength) ctx.Response.ContentLength = toExclusive - from;
        await WriteRaw(ctx, from, toExclusive);
    }

    private async Task WriteRaw(HttpContext ctx, long from, long toExclusive)
    {
        var buf = new byte[16 * 1024];
        long pos = from;
        try
        {
            while (pos < toExclusive)
            {
                int len = (int)Math.Min(buf.Length, toExclusive - pos);
                int bps = BytesPerSecond;
                if (bps > 0) len = Math.Min(len, Math.Max(1024, bps / 20));
                for (int i = 0; i < len; i++) buf[i] = ByteAt(pos + i);
                await ctx.Response.Body.WriteAsync(buf.AsMemory(0, len), ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                Interlocked.Add(ref BytesSent, len);
                pos += len;
                if (bps > 0) await Task.Delay(TimeSpan.FromSeconds((double)len / bps), ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
