using System.Net;
using System.Net.Http.Headers;
using SwiftGet.Core.Models;

namespace SwiftGet.Core.Engine;

/// <summary>Something that downloads one item of the list: segmented HTTP/FTP, a video, a torrent.</summary>
public interface IDownloader
{
    /// <summary>Raised on a worker thread when the status changes (Connecting, Downloading, Verifying, Complete…).</summary>
    event Action<DownloadItem>? StatusChanged;

    /// <summary>Runs until the item is complete. Throws OperationCanceledException when stopped, DownloadException on failure.</summary>
    Task RunAsync(CancellationToken ct);
}

/// <summary>
/// Where a segmented download reads its bytes: HTTP(S) or FTP(S). <see cref="SegmentedDownloader"/> does the rest
/// (parts, connections, resume, retries, writing, renaming).
/// </summary>
public interface IRangeSource
{
    /// <summary>Size, name and whether parts can be requested separately.</summary>
    Task<ProbeResult> ProbeAsync(CancellationToken ct);

    /// <summary>
    /// Bytes from <paramref name="from"/> (to <paramref name="to"/>, inclusive, if given). With
    /// <paramref name="ranged"/> false the whole file is read from the start. Disposing the stream ends the transfer.
    /// </summary>
    Task<Stream> OpenAsync(long from, long? to, bool ranged, CancellationToken ct);

    /// <summary>The most connections worth opening to this server.</summary>
    int MaxConnections { get; }
}

/// <summary>HTTP and HTTPS through the shared HttpClient.</summary>
public sealed class HttpSource(HttpClient client, DownloadItem item, Login? login = null) : IRangeSource
{
    private RequestInfo Info => new(item.Url, item.Referrer, item.Cookies, item.UserAgent, login);

    public int MaxConnections => 32;

    public Task<ProbeResult> ProbeAsync(CancellationToken ct) => Prober.ProbeAsync(client, Info, ct);

    public async Task<Stream> OpenAsync(long from, long? to, bool ranged, CancellationToken ct)
    {
        void Setup(HttpRequestMessage req)
        {
            if (!ranged) return;
            req.Headers.Range = new RangeHeaderValue(from, to);
            // If-Range: when the file changed on the server, it answers 200 with the new file instead of a mixed-up part.
            if (item.ETag is { } tag && !tag.StartsWith("W/", StringComparison.Ordinal)
                && EntityTagHeaderValue.TryParse(tag, out var etag))
                req.Headers.IfRange = new RangeConditionHeaderValue(etag);
        }
        var resp = await Prober.SendAsync(client, Info, new Uri(item.Url), Setup, ct).ConfigureAwait(false);
        try
        {
            if (ranged)
            {
                if (resp.StatusCode == HttpStatusCode.OK)
                    throw new DownloadException("The server sent the whole file instead of the requested part; the file may have changed. Use Redownload.", transient: false);
                if (resp.StatusCode != HttpStatusCode.PartialContent)
                    throw DownloadException.FromStatus(resp.StatusCode, resp.ReasonPhrase);
                if (resp.Content.Headers.ContentRange?.From is { } got && got != from)
                    throw new DownloadException("The server sent the wrong part of the file", transient: true);
            }
            else if (resp.StatusCode != HttpStatusCode.OK)
            {
                throw DownloadException.FromStatus(resp.StatusCode, resp.ReasonPhrase);
            }
            var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new OwnedStream(body, resp);
        }
        catch
        {
            resp.Dispose();
            throw;
        }
    }
}

/// <summary>A read-only stream that also disposes what it came from (an HTTP response, an FTP control connection).</summary>
public sealed class OwnedStream(Stream inner, params IDisposable[] owners) : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => inner.ReadAsync(buffer, offset, count, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            foreach (var o in owners) o.Dispose();
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        foreach (var o in owners)
        {
            if (o is IAsyncDisposable a) await a.DisposeAsync().ConfigureAwait(false);
            else o.Dispose();
        }
        await base.DisposeAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
