using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;
using SwiftGet.Core.Util;

namespace SwiftGet.Core.Engine;

public sealed class DownloadOptions
{
    public int Connections { get; init; } = 8;
    /// <summary>A connection only takes over half of another one's part when at least twice this much is left.</summary>
    public long MinSegmentSize { get; init; } = 1 << 20;
    /// <summary>How often one connection retries a network error by itself before the whole download is failed.</summary>
    public int ConnectionRetries { get; init; } = 3;
    public TimeSpan ReadTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ConnectionRetryDelay { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Downloads one HTTP(S) file over several connections into "name.ext.sgpart", then renames it.
/// <para>
/// The file is split into parts (segments). Each connection takes a free part; when none is free,
/// it splits the largest unfinished part in two and takes the second half ("work stealing"), so all
/// connections stay busy until the end. Progress lives in <see cref="DownloadItem.Segments"/>, so a
/// stopped or failed download continues where it left off.
/// </para>
/// </summary>
public sealed class HttpDownloader
{
    private const int BufferSize = 64 * 1024;

    private readonly HttpClient _client;
    private readonly DownloadItem _item;
    private readonly DownloadOptions _opt;
    private readonly SpeedLimiter[] _limiters;
    private readonly Func<DownloadItem, string, string> _reserveName;
    private readonly TimeProvider _time;
    private SafeFileHandle? _file;
    private Exception? _fatal;
    private CancellationTokenSource? _linked;

    /// <param name="reserveName">
    /// Picks a free name for the item (given the wanted one), sets it on the item and returns it, in one step,
    /// so two downloads started together never pick the same name. The manager does this under its lock.
    /// </param>
    public HttpDownloader(HttpClient client, DownloadItem item, DownloadOptions options,
        IEnumerable<SpeedLimiter> limiters, Func<DownloadItem, string, string>? reserveName = null, TimeProvider? time = null)
    {
        _client = client;
        _item = item;
        _opt = options;
        _limiters = limiters.ToArray();
        _reserveName = reserveName ?? ReserveAlone;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Raised on the worker thread when the status changes (Connecting, Downloading, Verifying, Complete).</summary>
    public event Action<DownloadItem>? StatusChanged;

    private RequestInfo Info => new(_item.Url, _item.Referrer, _item.Cookies, _item.UserAgent);

    public async Task RunAsync(CancellationToken ct)
    {
        var item = _item;
        item.Error = null;
        item.LastTryAt = _time.GetLocalNow();
        SetStatus(DownloadStatus.Connecting);

        var probe = await Prober.ProbeAsync(_client, Info, ct).ConfigureAwait(false);
        Prepare(probe);
        CheckDiskSpace();

        Directory.CreateDirectory(item.Directory);
        string part = item.PartPath;
        try
        {
            _file = File.OpenHandle(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);
            if (item.Resumable && item.TotalBytes > 0)
            {
                if (RandomAccess.GetLength(_file) != item.TotalBytes) RandomAccess.SetLength(_file, item.TotalBytes);
            }
            else
            {
                RandomAccess.SetLength(_file, 0);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _file?.Dispose();
            throw DownloadException.From(e);
        }

        SetStatus(DownloadStatus.Downloading);
        using (_linked = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            int workers = item.Resumable && item.TotalBytes > 0 ? Math.Max(1, _opt.Connections) : 1;
            var token = _linked.Token;
            var tasks = new Task[workers];
            for (int i = 0; i < workers; i++) tasks[i] = Task.Run(() => WorkerAsync(token), CancellationToken.None);
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                _file.Dispose();
                _file = null;
                lock (item.SyncRoot) item.ActiveConnections = 0;
            }
        }

        ct.ThrowIfCancellationRequested();
        if (_fatal is not null) throw DownloadException.From(_fatal);

        lock (item.SyncRoot)
        {
            if (item.Segments.Any(s => !s.IsDone))
                throw new DownloadException("The download stopped before it was complete", transient: true);
        }
        var length = new FileInfo(part).Length;
        if (item.TotalBytes >= 0 && length != item.TotalBytes)
            throw new DownloadException($"The file is {length} bytes but should be {item.TotalBytes}", transient: true);

        if (!string.IsNullOrWhiteSpace(item.ExpectedChecksum))
        {
            SetStatus(DownloadStatus.Verifying);
            bool ok;
            try { ok = await Checksum.VerifyAsync(part, item.ExpectedChecksum, ct).ConfigureAwait(false); }
            catch (FormatException e) { throw new DownloadException(e.Message, transient: false); }
            if (!ok)
                throw new DownloadException("Checksum does not match: the file is damaged or not the expected one", transient: false);
        }

        Finish(part);
    }

    // ---------------------------------------------------------------- setup

    private void Prepare(ProbeResult probe)
    {
        var item = _item;
        // Lock order is always "manager, then item": asking the manager whether a name is taken
        // must therefore happen before taking the item's lock, never inside it.
        if (string.IsNullOrWhiteSpace(item.FileName)) _reserveName(item, probe.FileName);
        lock (item.SyncRoot)
        {
            bool resumable = probe.Resumable && probe.TotalBytes > 0;
            bool etagChanged = item.ETag is not null && probe.ETag is not null && item.ETag != probe.ETag;
            bool keep = item.Segments.Count > 0
                        && item.Resumable && resumable
                        && item.TotalBytes == probe.TotalBytes
                        && !etagChanged
                        && File.Exists(item.PartPath)
                        && new FileInfo(item.PartPath).Length == item.TotalBytes;

            if (keep)
            {
                foreach (var s in item.Segments) { s.Claimed = false; s.State = s.IsDone ? "Complete" : ""; }
                item.DownloadedBytes = item.Segments.Sum(s => s.Done);
                return;
            }

            TryDelete(item.PartPath);
            item.Segments.Clear();
            item.DownloadedBytes = 0;
            item.TotalBytes = probe.TotalBytes;
            item.Resumable = resumable;
            item.ETag = probe.ETag;
            item.LastModified = probe.LastModified;

            long total = item.TotalBytes;
            if (total == 0) return;
            if (resumable)
            {
                int n = (int)Math.Clamp(total / _opt.MinSegmentSize, 1, Math.Max(1, _opt.Connections));
                long size = total / n;
                for (int i = 0; i < n; i++)
                {
                    long start = i * size;
                    long end = i == n - 1 ? total - 1 : (i + 1) * size - 1;
                    item.Segments.Add(new Segment { Start = start, End = end, Position = start });
                }
            }
            else
            {
                item.Segments.Add(new Segment { Start = 0, End = total > 0 ? total - 1 : -1, Position = 0 });
            }
        }
    }

    private void CheckDiskSpace()
    {
        long need;
        lock (_item.SyncRoot) need = _item.TotalBytes > 0 ? _item.TotalBytes - _item.DownloadedBytes : 0;
        if (need <= 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_item.Directory));
            if (string.IsNullOrEmpty(root)) return;
            var free = new DriveInfo(root).AvailableFreeSpace;
            // Space that the .sgpart file already reserved counts as available.
            if (File.Exists(_item.PartPath)) free += new FileInfo(_item.PartPath).Length;
            if (free < need)
                throw new DownloadException($"Not enough disk space: {Format.Size(need)} needed, {Format.Size(free)} free", transient: false);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { }
    }

    private void Finish(string part)
    {
        var item = _item;
        // A file of that name appeared on disk meanwhile: never overwrite it.
        if (File.Exists(item.FullPath)) _reserveName(item, item.FileName);
        try
        {
            AtomicFile.Retry(() => File.Move(part, _item.FullPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DownloadException("Could not rename the finished file: " + e.Message, transient: false, e);
        }
        lock (item.SyncRoot)
        {
            item.Segments.Clear();
            item.DownloadedBytes = Math.Max(item.DownloadedBytes, item.TotalBytes);
            item.CompletedAt = _time.GetLocalNow();
            item.Attempts = 0;
            item.NextRetryAt = null;
        }
        SetStatus(DownloadStatus.Complete);
    }

    /// <summary>Without a manager: only the disk decides which names are free.</summary>
    private static string ReserveAlone(DownloadItem item, string wanted)
    {
        var name = FileNames.Unique(item.Directory, wanted, p => File.Exists(p) || File.Exists(p + ".sgpart"));
        lock (item.SyncRoot) item.FileName = name;
        return name;
    }

    private void SetStatus(DownloadStatus s)
    {
        _item.Status = s;
        StatusChanged?.Invoke(_item);
    }

    private static void TryDelete(string path)
    {
        try { AtomicFile.Retry(() => File.Delete(path), attempts: 5); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---------------------------------------------------------------- connections

    private async Task WorkerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var seg = Claim();
            if (seg is null) return;
            try
            {
                await FetchWithRetriesAsync(seg, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                lock (_item.SyncRoot)
                {
                    _fatal ??= e;
                    seg.State = "Error: " + DownloadException.From(e).Message;
                }
                try { _linked?.Cancel(); } catch (ObjectDisposedException) { }
                return;
            }
            finally
            {
                Release(seg);
            }
        }
    }

    /// <summary>Takes a free part, or splits the biggest busy one. Null when there is nothing left worth taking.</summary>
    internal Segment? Claim()
    {
        var item = _item;
        lock (item.SyncRoot)
        {
            foreach (var s in item.Segments)
            {
                if (!s.Claimed && !s.IsDone)
                {
                    s.Claimed = true;
                    s.State = "Connecting...";
                    return s;
                }
            }
            if (!item.Resumable || item.TotalBytes <= 0) return null;

            Segment? victim = null;
            foreach (var s in item.Segments)
                if (s.Claimed && !s.IsDone && s.End >= 0 && (victim is null || s.Remaining > victim.Remaining))
                    victim = s;
            if (victim is null || victim.Remaining < 2 * _opt.MinSegmentSize) return null;

            long mid = victim.Position + victim.Remaining / 2;
            var taken = new Segment { Start = mid, End = victim.End, Position = mid, Claimed = true, State = "Connecting..." };
            victim.End = mid - 1;
            item.Segments.Insert(item.Segments.IndexOf(victim) + 1, taken);
            return taken;
        }
    }

    private void Release(Segment seg)
    {
        lock (_item.SyncRoot)
        {
            seg.Claimed = false;
            if (seg.IsDone) seg.State = "Complete";
            else if (!seg.State.StartsWith("Error", StringComparison.Ordinal)) seg.State = "";
            _item.ActiveConnections = _item.Segments.Count(s => s.Claimed);
        }
    }

    private async Task FetchWithRetriesAsync(Segment seg, CancellationToken ct)
    {
        int failures = 0;
        while (true)
        {
            long before;
            lock (_item.SyncRoot) before = seg.Position;
            try
            {
                await FetchAsync(seg, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var d = DownloadException.From(e);
                long after;
                lock (_item.SyncRoot) after = seg.Position;
                if (after > before) failures = 0; // it was making progress: a fresh start
                failures++;
                if (!d.Transient || failures > _opt.ConnectionRetries) throw d;
                lock (_item.SyncRoot) seg.State = $"{d.Message}; trying again ({failures})";
                await Task.Delay(_opt.ConnectionRetryDelay * failures, _time, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task FetchAsync(Segment seg, CancellationToken ct)
    {
        var item = _item;
        long from, end;
        bool restart = false;
        lock (item.SyncRoot)
        {
            if (!item.Resumable && seg.Position != 0)
            {
                // The server cannot resume: start this file again from the first byte.
                item.DownloadedBytes -= seg.Position;
                seg.Position = 0;
                restart = true;
            }
            from = seg.Position;
            end = seg.End;
            seg.State = "Connecting...";
        }
        if (restart) RandomAccess.SetLength(_file!, 0);
        if (end >= 0 && from > end) return;

        using var req = Info.Create();
        if (item.Resumable)
        {
            req.Headers.Range = new RangeHeaderValue(from, end >= 0 ? end : null);
            // If-Range: when the file changed on the server, it answers 200 with the new file instead of a mixed-up part.
            if (item.ETag is { } tag && !tag.StartsWith("W/", StringComparison.Ordinal)
                && EntityTagHeaderValue.TryParse(tag, out var etag))
                req.Headers.IfRange = new RangeConditionHeaderValue(etag);
        }

        HttpResponseMessage resp;
        using (var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            headerTimeout.CancelAfter(_opt.ReadTimeout);
            try
            {
                resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException();
            }
        }

        using (resp)
        {
            if (item.Resumable)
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

            lock (item.SyncRoot)
            {
                seg.State = "Receiving data...";
                item.ActiveConnections = item.Segments.Count(s => s.Claimed);
            }

            await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                while (true)
                {
                    long remaining;
                    lock (item.SyncRoot) remaining = seg.End >= 0 ? seg.End - seg.Position + 1 : long.MaxValue;
                    if (remaining <= 0) break;

                    int want = (int)Math.Min(BufferSize, remaining);
                    int n = await ReadAsync(body, buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        lock (item.SyncRoot)
                        {
                            if (seg.End >= 0)
                                throw new DownloadException("Connection closed before the part was complete", transient: true);
                            // Unknown size: the end of the body is the end of the file.
                            seg.End = seg.Position - 1;
                            item.TotalBytes = seg.Position;
                        }
                        break;
                    }

                    long pos;
                    int len;
                    lock (item.SyncRoot)
                    {
                        // Another connection may have taken over the tail of this part meanwhile; never write into it.
                        pos = seg.Position;
                        len = seg.End >= 0 ? (int)Math.Min(n, seg.End - pos + 1) : n;
                    }
                    if (len <= 0) break;

                    await RandomAccess.WriteAsync(_file!, buffer.AsMemory(0, len), pos, ct).ConfigureAwait(false);
                    lock (item.SyncRoot)
                    {
                        seg.Position = pos + len;
                        item.DownloadedBytes += len;
                    }
                    foreach (var l in _limiters) await l.ConsumeAsync(len, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        lock (item.SyncRoot) seg.State = "Complete";
    }

    private async ValueTask<int> ReadAsync(Stream body, Memory<byte> buffer, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_opt.ReadTimeout);
        try
        {
            return await body.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("No data received for " + (int)_opt.ReadTimeout.TotalSeconds + " seconds");
        }
    }
}
