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
