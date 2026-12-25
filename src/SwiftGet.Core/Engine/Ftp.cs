using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Core.Engine;

public sealed class FtpOptions
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>FTP servers often limit connections per address; more than this rarely helps.</summary>
    public int MaxConnections { get; init; } = 4;
    /// <summary>Replaces the normal certificate check (tests use it for a self-signed test certificate).</summary>
    public RemoteCertificateValidationCallback? CertificateValidation { get; init; }
}

/// <summary>
/// An FTP address: <c>ftp://[user[:password]@]host[:port]/path</c> (anonymous when no user is given) or
/// <c>ftps://…</c> for TLS — explicit (AUTH TLS) on port 21, implicit on port 990. Same rules as SwiftGet 2.
/// </summary>
public sealed record FtpTarget(string Host, int Port, string User, string Password, string Path, bool Secure, bool Implicit)
{
    public static FtpTarget Parse(Uri u)
    {
        bool secure = u.Scheme == "ftps";
        int port = u.IsDefaultPort || u.Port <= 0 ? 21 : u.Port;
        string user = "anonymous", password = "swiftget@";
        if (u.UserInfo.Length > 0)
        {
            var parts = u.UserInfo.Split(':', 2);
            user = Uri.UnescapeDataString(parts[0]);
            password = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
        }
        var path = Uri.UnescapeDataString(u.AbsolutePath);
        return new FtpTarget(u.Host, port, user, password, path.Length == 0 ? "/" : path, secure, secure && port == 990);
    }
}

/// <summary>An entry of a folder listing.</summary>
public sealed record FtpEntry(string Name, bool IsDirectory, long Size, DateTimeOffset? Modified);

/// <summary>A reply the server sent that means "no".</summary>
public sealed class FtpReplyException(int code, string text) : Exception($"{text} ({code})")
{
    public int Code { get; } = code;

    public DownloadException ToDownloadException() => Code switch
    {
        530 => new DownloadException("FTP login failed: wrong user name or password (530)", false, this, Code),
        550 => new DownloadException("File not found on the FTP server, or no permission (550)", false, this, Code),
        421 => new DownloadException("The FTP server is busy or closed the connection (421)", true, this, Code),
        >= 400 and < 500 => new DownloadException($"FTP server: {Message}", true, this, Code),
        _ => new DownloadException($"FTP server: {Message}", false, this, Code),
    };
}

/// <summary>A small FTP client: one control connection, passive data connections, binary transfers.</summary>
public sealed class FtpConnection : IAsyncDisposable
{
    private readonly FtpTarget _target;
    private readonly FtpOptions _options;
    private TcpClient? _tcp;
    private Stream? _control;
    private readonly byte[] _buf = new byte[8192];
    private int _bufStart, _bufEnd;
    private bool _protectData;
    private IPAddress? _peer;

    private FtpConnection(FtpTarget target, FtpOptions options)
    {
        _target = target;
        _options = options;
    }

    public static async Task<FtpConnection> OpenAsync(FtpTarget target, FtpOptions options, CancellationToken ct)
    {
        var c = new FtpConnection(target, options);
        try
        {
            await c.LoginAsync(ct).ConfigureAwait(false);
            return c;
        }
        catch
        {
            await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task LoginAsync(CancellationToken ct)
    {
        _tcp = new TcpClient { NoDelay = true };
        await WithTimeout(t => _tcp.ConnectAsync(_target.Host, _target.Port, t).AsTask(), ct).ConfigureAwait(false);
        _peer = ((IPEndPoint)_tcp.Client.RemoteEndPoint!).Address;
        _control = _tcp.GetStream();
        if (_target.Implicit) _control = await TlsAsync(_control, ct).ConfigureAwait(false);
        await ExpectAsync(await ReadReplyAsync(ct).ConfigureAwait(false), 220).ConfigureAwait(false);

        if (_target.Secure && !_target.Implicit)
        {
            await ExpectAsync(await CommandAsync("AUTH TLS", ct).ConfigureAwait(false), 234).ConfigureAwait(false);
            _control = await TlsAsync(_control, ct).ConfigureAwait(false);
        }

        var user = await CommandAsync("USER " + _target.User, ct).ConfigureAwait(false);
        if (user.Code == 331) user = await CommandAsync("PASS " + _target.Password, ct).ConfigureAwait(false);
        await ExpectAsync(user, 230, 202).ConfigureAwait(false);

        if (_target.Secure)
        {
            await CommandAsync("PBSZ 0", ct).ConfigureAwait(false);
            _protectData = (await CommandAsync("PROT P", ct).ConfigureAwait(false)).Code == 200;
        }
        await CommandAsync("OPTS UTF8 ON", ct).ConfigureAwait(false); // harmless if unsupported
        await ExpectAsync(await CommandAsync("TYPE I", ct).ConfigureAwait(false), 200).ConfigureAwait(false);
    }

    private async Task<Stream> TlsAsync(Stream inner, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: true, _options.CertificateValidation);
        await WithTimeout(t => ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = _target.Host }, t), ct)
            .ConfigureAwait(false);
        return ssl;
    }

    /// <summary>The file's size, or null when the server does not say.</summary>
    public async Task<long?> SizeAsync(string path, CancellationToken ct)
    {
        var r = await CommandAsync("SIZE " + path, ct).ConfigureAwait(false);
        if (r.Code == 550) throw new FtpReplyException(550, r.Text);
        return r.Code == 213 && long.TryParse(r.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>Last change as "yyyyMMddHHmmss", or null.</summary>
    public async Task<string?> ModifiedAsync(string path, CancellationToken ct)
    {
        var r = await CommandAsync("MDTM " + path, ct).ConfigureAwait(false);
        return r.Code == 213 ? r.Text.Trim() : null;
    }

    /// <summary>Whether downloads can start in the middle of a file (REST STREAM).</summary>
    public async Task<bool> CanResumeAsync(CancellationToken ct)
        => (await CommandAsync("REST 0", ct).ConfigureAwait(false)).Code == 350;

    /// <summary>Starts sending the file from <paramref name="offset"/>. Read the stream; dispose it (and this connection) when done.</summary>
    public async Task<Stream> RetrieveAsync(string path, long offset, CancellationToken ct)
    {
        var data = await OpenDataAsync(ct).ConfigureAwait(false);
        try
        {
            if (offset > 0) await ExpectAsync(await CommandAsync("REST " + offset.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false), 350).ConfigureAwait(false);
            await ExpectAsync(await CommandAsync("RETR " + path, ct).ConfigureAwait(false), 150, 125).ConfigureAwait(false);
            return _protectData ? new OwnedStream(await TlsAsync(data, ct).ConfigureAwait(false), data) : data;
        }
        catch
        {
            await data.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The entries of a folder (MLSD when the server has it, otherwise LIST).</summary>
    public async Task<IReadOnlyList<FtpEntry>> ListAsync(string path, CancellationToken ct)
    {
        foreach (var (cmd, machine) in new[] { ("MLSD", true), ("LIST", false) })
        {
            var data = await OpenDataAsync(ct).ConfigureAwait(false);
            await using (data)
            {
                var r = await CommandAsync(cmd + " " + path, ct).ConfigureAwait(false);
                if (r.Code is 500 or 501 or 502 or 504 && machine) continue;
                await ExpectAsync(r, 150, 125).ConfigureAwait(false);
                var s = _protectData ? await TlsAsync(data, ct).ConfigureAwait(false) : data;
                string text;
                using (var reader = new StreamReader(s, Encoding.UTF8, false, 8192, leaveOpen: true))
                    text = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                await s.DisposeAsync().ConfigureAwait(false);
                await ReadReplyAsync(ct).ConfigureAwait(false); // 226
                var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return lines.Select(l => machine ? ParseMlsd(l) : ParseList(l)).OfType<FtpEntry>()
                    .Where(e => e.Name is not ("." or "..")).ToList();
            }
        }
        return [];
    }

    internal static FtpEntry? ParseMlsd(string line)
    {
        var space = line.IndexOf(' ');
        if (space < 0) return null;
        var name = line[(space + 1)..];
        bool dir = false;
        long size = -1;
        DateTimeOffset? modified = null;
        foreach (var fact in line[..space].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = fact.Split('=', 2);
            if (kv.Length != 2) continue;
            switch (kv[0].ToLowerInvariant())
            {
                case "type":
                    var t = kv[1].ToLowerInvariant();
                    if (t is "cdir" or "pdir") return null;
                    dir = t == "dir";
                    break;
                case "size":
                    long.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out size);
                    break;
                case "modify":
                    if (DateTime.TryParseExact(kv[1].Split('.')[0], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var m))
                        modified = new DateTimeOffset(m, TimeSpan.Zero);
                    break;
            }
        }
        return new FtpEntry(name, dir, dir ? -1 : size, modified);
    }

    private static readonly Regex UnixLine = new(
        @"^(?<type>[-dl])[rwxsStT-]{9}\S*\s+\d+\s+\S+\s+\S+\s+(?<size>\d+)\s+(?<date>\w{3}\s+\d{1,2}\s+(\d{1,2}:\d{2}|\d{4}))\s(?<name>.+)$",
        RegexOptions.Compiled);
    private static readonly Regex DosLine = new(
        @"^(?<date>\d{2}-\d{2}-\d{2,4}\s+\d{1,2}:\d{2}(AM|PM)?)\s+(?<size><DIR>|\d+)\s+(?<name>.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal static FtpEntry? ParseList(string line)
    {
        var u = UnixLine.Match(line);
        if (u.Success)
        {
            var name = u.Groups["name"].Value;
            var type = u.Groups["type"].Value;
            if (type == "l") name = name.Split(" -> ")[0];
            return new FtpEntry(name, type == "d", type == "d" ? -1 : long.Parse(u.Groups["size"].Value, CultureInfo.InvariantCulture), null);
        }
        var d = DosLine.Match(line);
        if (d.Success)
        {
            bool dir = d.Groups["size"].Value.Equals("<DIR>", StringComparison.OrdinalIgnoreCase);
            return new FtpEntry(d.Groups["name"].Value, dir, dir ? -1 : long.Parse(d.Groups["size"].Value, CultureInfo.InvariantCulture), null);
        }
        return null;
    }

    /// <summary>Passive mode: EPSV, or PASV for old servers. Connects to the control connection's address either way (NAT-safe).</summary>
    private async Task<Stream> OpenDataAsync(CancellationToken ct)
    {
        int port;
        var r = await CommandAsync("EPSV", ct).ConfigureAwait(false);
        var m = Regex.Match(r.Text, @"\(\|\|\|(\d+)\|\)");
        if (r.Code == 229 && m.Success) port = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        else
        {
            r = await CommandAsync("PASV", ct).ConfigureAwait(false);
            await ExpectAsync(r, 227).ConfigureAwait(false);
            var p = Regex.Match(r.Text, @"(\d+),(\d+),(\d+),(\d+),(\d+),(\d+)");
            if (!p.Success) throw new FtpReplyException(r.Code, "Unreadable passive-mode reply");
            port = int.Parse(p.Groups[5].Value, CultureInfo.InvariantCulture) * 256 + int.Parse(p.Groups[6].Value, CultureInfo.InvariantCulture);
        }
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await WithTimeout(t => tcp.ConnectAsync(_peer!, port, t).AsTask(), ct).ConfigureAwait(false);
            // A read-write stream that owns the socket: TLS needs to write its handshake on it.
            return new NetworkStream(tcp.Client, ownsSocket: true);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private readonly record struct Reply(int Code, string Text);

    private async Task<Reply> CommandAsync(string command, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
        await _control!.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _control.FlushAsync(ct).ConfigureAwait(false);
        return await ReadReplyAsync(ct).ConfigureAwait(false);
    }

    private static Task ExpectAsync(Reply r, params int[] codes)
    {
        if (!codes.Contains(r.Code)) throw new FtpReplyException(r.Code, r.Text.Trim());
        return Task.CompletedTask;
    }

    /// <summary>One reply; multi-line replies ("123-…" up to "123 …") are joined.</summary>
    private async Task<Reply> ReadReplyAsync(CancellationToken ct)
    {
        var first = await ReadLineAsync(ct).ConfigureAwait(false);
        if (first.Length < 3 || !int.TryParse(first.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var code))
            throw new DownloadException("Not an FTP server (unexpected reply)", transient: false);
        var text = new StringBuilder(first.Length > 4 ? first[4..] : "");
        if (first.Length > 3 && first[3] == '-')
        {
            var end = first[..3] + " ";
            while (true)
            {
                var line = await ReadLineAsync(ct).ConfigureAwait(false);
                if (line.StartsWith(end, StringComparison.Ordinal)) { text.Append('\n').Append(line[4..]); break; }
                text.Append('\n').Append(line);
            }
        }
        return new Reply(code, text.ToString());
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>(128);
        while (true)
        {
            if (_bufStart == _bufEnd)
            {
                _bufStart = 0;
                _bufEnd = await WithTimeout(t => _control!.ReadAsync(_buf, t).AsTask(), ct).ConfigureAwait(false);
                if (_bufEnd == 0) throw new IOException("The FTP server closed the connection");
            }
            var b = _buf[_bufStart++];
            if (b == '\n') break;
            if (b != '\r') line.Add(b);
            if (line.Count > 64 * 1024) throw new DownloadException("Reply from the FTP server is too long", transient: false);
        }
        return Encoding.UTF8.GetString(line.ToArray());
    }

    private async Task<T> WithTimeout<T>(Func<CancellationToken, Task<T>> op, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.Timeout);
        try { return await op(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The FTP server did not answer"); }
    }

    private async Task WithTimeout(Func<CancellationToken, Task> op, CancellationToken ct)
        => await WithTimeout(async t => { await op(t).ConfigureAwait(false); return true; }, ct).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_control is not null)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _control.WriteAsync(Encoding.ASCII.GetBytes("QUIT\r\n"), cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        if (_control is not null) await _control.DisposeAsync().ConfigureAwait(false);
        _tcp?.Dispose();
    }
}

/// <summary>FTP and FTPS for <see cref="SegmentedDownloader"/>: every part has its own login and REST offset.</summary>
/// <param name="login">Used when the address itself has no user name.</param>
public sealed class FtpSource(DownloadItem item, FtpOptions options, Models.Login? login = null) : IRangeSource
{
    private FtpTarget Target
    {
        get
        {
            var uri = new Uri(item.Url);
            var t = FtpTarget.Parse(uri);
            return login is { User.Length: > 0 } && uri.UserInfo.Length == 0 ? t with { User = login.User, Password = login.Password } : t;
        }
    }

    public int MaxConnections => Math.Max(1, options.MaxConnections);

    public async Task<ProbeResult> ProbeAsync(CancellationToken ct)
    {
        var target = Target;
        try
        {
            await using var c = await FtpConnection.OpenAsync(target, options, ct).ConfigureAwait(false);
            var size = await c.SizeAsync(target.Path, ct).ConfigureAwait(false);
            var resumable = await c.CanResumeAsync(ct).ConfigureAwait(false);
            var modified = await c.ModifiedAsync(target.Path, ct).ConfigureAwait(false);
            var name = FileNames.Sanitize(Path.GetFileName(target.Path.TrimEnd('/')));
            // Size and time together stand in for HTTP's ETag: if either changes, the download starts over.
            var tag = $"ftp:{size}:{modified}";
            return new ProbeResult(size ?? -1, resumable && size > 0, name, tag, modified, null, new Uri(item.Url));
        }
        catch (FtpReplyException e) { throw e.ToDownloadException(); }
        catch (Exception e) when (e is not DownloadException and not OperationCanceledException) { throw DownloadException.From(e); }
    }

    public async Task<Stream> OpenAsync(long from, long? to, bool ranged, CancellationToken ct)
    {
        var target = Target;
        FtpConnection? c = null;
        try
        {
            c = await FtpConnection.OpenAsync(target, options, ct).ConfigureAwait(false);
            var data = await c.RetrieveAsync(target.Path, ranged ? from : 0, ct).ConfigureAwait(false);
            // Closing the data connection early (end of a part) is fine: the control connection goes with it.
            return new OwnedStream(data, new AsyncDisposer(c));
        }
        catch (FtpReplyException e)
        {
            if (c is not null) await c.DisposeAsync().ConfigureAwait(false);
            throw e.ToDownloadException();
        }
        catch
        {
            if (c is not null) await c.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class AsyncDisposer(IAsyncDisposable inner) : IDisposable, IAsyncDisposable
    {
        public void Dispose() => inner.DisposeAsync().AsTask().GetAwaiter().GetResult();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
