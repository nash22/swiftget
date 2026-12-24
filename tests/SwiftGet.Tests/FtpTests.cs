using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;

namespace SwiftGet.Tests;

/// <summary>A real FTP server (pyftpdlib, started from ftpserver.py) serving a temporary folder.</summary>
public sealed class FtpTestServer : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _log = new();
    public TempDir Root { get; }
    public int Port { get; }

    private FtpTestServer(Process p, TempDir root, int port)
    {
        _process = p;
        Root = root;
        Port = port;
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (_log) _log.AppendLine(e.Data); };
        p.BeginErrorReadLine();
    }

    public string Log { get { lock (_log) return _log.ToString(); } }

    public string Url(string path, string scheme = "ftp", string? user = null)
        => $"{scheme}://{(user is null ? "" : user + "@")}127.0.0.1:{Port}/{path.TrimStart('/')}";

    public string Put(string relative, byte[] content)
    {
        var path = Path.Combine(Root.Path, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    public static async Task<FtpTestServer> StartAsync(bool tls = false, int rate = 0)
    {
        var root = new TempDir();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var script = Path.Combine(AppContext.BaseDirectory, "ftpserver.py");
        var args = $"\"{script}\" \"{root.Path}\" {port}";
        if (tls) args += $" --tls \"{WriteCertificate(root.Path)}\"";
        if (rate > 0) args += $" --rate {rate}";
        var python = OperatingSystem.IsWindows() ? "python" : "python3";
        Process p;
        try
        {
            p = Process.Start(new ProcessStartInfo(python, args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            })!;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            root.Dispose();
            throw new SkipException("Python is not installed");
        }
        var ready = p.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(ready, Task.Delay(10000)) != ready || ready.Result != "READY")
        {
            var err = p.HasExited ? await p.StandardError.ReadToEndAsync() : "";
            try { p.Kill(true); } catch (InvalidOperationException) { }
            root.Dispose();
            if (err.Contains("No module named")) throw new SkipException("pyftpdlib is not installed (pip install pyftpdlib pyopenssl)");
            throw new AssertException("FTP test server did not start: " + err);
        }
        return new FtpTestServer(p, root, port);
    }

    /// <summary>A self-signed certificate and key in one PEM file, as pyftpdlib wants it.</summary>
    private static string WriteCertificate(string folder)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
        var path = Path.Combine(Path.GetTempPath(), "swiftget-test-cert-" + Guid.NewGuid().ToString("N")[..8] + ".pem");
        File.WriteAllText(path, cert.ExportCertificatePem() + "\n" + rsa.ExportPkcs8PrivateKeyPem() + "\n");
        return path;
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.Kill(true); await _process.WaitForExitAsync(); } catch (InvalidOperationException) { }
        _process.Dispose();
        Root.Dispose();
    }
}

public static class FtpTests
{
    private static readonly FtpOptions TrustTestCertificate = new() { CertificateValidation = (_, _, _, _) => true };

    private static (DownloadManager, TempDir) Manager(int connections = 4)
    {
        var (mgr, dir) = EngineTests.NewManager(connections: connections);
        mgr.FtpOptions = TrustTestCertificate;
        return (mgr, dir);
    }

    [Test]
    public static void ListingFormats()
    {
        var u = FtpConnection.ParseList("-rw-r--r--   1 ftp      ftp       1048576 Jan 05 12:30 ubuntu 24.04.iso");
        Assert.Equal(new FtpEntry("ubuntu 24.04.iso", false, 1048576, null), u);
        Assert.True(FtpConnection.ParseList("drwxr-xr-x   2 ftp ftp 4096 Mar  1  2025 Music")!.IsDirectory, "unix folder");
        Assert.Equal("current", FtpConnection.ParseList("lrwxrwxrwx 1 root root 7 Jan 1 2026 current -> v3.0")!.Name);
        var d = FtpConnection.ParseList("12-24-26  01:20PM       <DIR>          Programs");
        Assert.True(d!.IsDirectory && d.Name == "Programs", "dos folder");
        Assert.Equal(5000L, FtpConnection.ParseList("12-24-26  01:20PM            5000 setup.exe")!.Size);
        var m = FtpConnection.ParseMlsd("type=file;size=4096;modify=20261224130000; report.pdf");
        Assert.Equal("report.pdf", m!.Name);
        Assert.Equal(4096L, m.Size);
        Assert.Equal(new DateTimeOffset(2026, 12, 24, 13, 0, 0, TimeSpan.Zero), m.Modified);
        Assert.True(FtpConnection.ParseMlsd("type=cdir; .") is null, "current dir skipped");

        var t = FtpTarget.Parse(new Uri("ftps://bob:p%40ss@files.example:2121/pub/My%20File.zip"));
        Assert.Equal(("bob", "p@ss", 2121, "/pub/My File.zip", true, false), (t.User, t.Password, t.Port, t.Path, t.Secure, t.Implicit));
        Assert.True(FtpTarget.Parse(new Uri("ftps://h:990/x")).Implicit, "port 990 = implicit TLS");
        Assert.Equal("anonymous", FtpTarget.Parse(new Uri("ftp://h/x")).User);
    }

    [Test]
    public static async Task FtpDownloadUsesSeveralConnections()
    {
        await using var ftp = await FtpTestServer.StartAsync();
        var data = TestServer.Expected(1_500_000);
        ftp.Put("pub/setup-x64.exe", data);
        var (mgr, dir) = Manager(connections: 4);
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = ftp.Url("pub/setup-x64.exe") });
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Bytes(data, File.ReadAllBytes(item.FullPath));
        Assert.Equal("setup-x64.exe", item.FileName);
        Assert.Equal(Categories.Programs, item.Category);
        Assert.True(item.Resumable, "REST supported");
        int retr = ftp.Log.Split('\n').Count(l => l.Contains("RETR /pub/setup-x64.exe"));
        int rest = ftp.Log.Split('\n').Count(l => l.Contains("<- REST "));
        Assert.True(retr >= 4 && rest >= 3, $"parts over several connections (RETR {retr}, REST {rest})");
    }

    [Test]
    public static async Task FtpLoginAndErrors()
    {
        await using var ftp = await FtpTestServer.StartAsync();
        ftp.Put("private/report.pdf", TestServer.Expected(40_000));
        var (mgr, dir) = Manager();
        using var _ = dir;
        await using var __ = mgr;
        var ok = mgr.Add(new AddRequest { Url = ftp.Url("private/report.pdf", user: "alice:secret") });
        var wrong = mgr.Add(new AddRequest { Url = ftp.Url("private/report.pdf", user: "alice:nope"), FileName = "wrong.pdf" });
        var missing = mgr.Add(new AddRequest { Url = ftp.Url("private/nothing.pdf") });
        await EngineTests.WaitFor(mgr, ok, DownloadStatus.Complete);
        await EngineTests.WaitFor(mgr, wrong, DownloadStatus.Error);
        await EngineTests.WaitFor(mgr, missing, DownloadStatus.Error);
        Assert.Bytes(TestServer.Expected(40_000), File.ReadAllBytes(ok.FullPath));
        Assert.True(wrong.Error!.Contains("530"), "wrong password: " + wrong.Error);
        Assert.True(missing.Error!.Contains("550"), "missing file: " + missing.Error);
        Assert.Equal(1, wrong.Attempts, "a wrong password is not retried");
    }

    [Test]
    public static async Task FtpStopAndResume()
    {
        await using var ftp = await FtpTestServer.StartAsync(rate: 100_000);
        var data = TestServer.Expected(2_000_000);
        ftp.Put("big.iso", data);
        var (mgr, dir) = Manager(connections: 2);
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = ftp.Url("big.iso") });
        await Assert.Eventually(() => item.DownloadedBytes > 150_000, "some progress", 20, mgr.Tick);
        mgr.Stop(item.Id);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Stopped);
        var done = item.DownloadedBytes;
        var saved = item.Segments.Select(g => (g.Start, g.Position)).ToList();
        mgr.Resume(item.Id);
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete, 60);
        Assert.Bytes(data, File.ReadAllBytes(item.FullPath));
        // After the resume, REST offsets start where the parts had got to, never at an already-downloaded byte.
        var rests = ftp.Log.Split('\n').Where(l => l.Contains("<- REST ")).Select(l => long.Parse(l[(l.IndexOf("REST ") + 5)..].Trim())).ToList();
        Assert.True(rests.Any(r => saved.Any(g => r == g.Position)), $"resumed at a saved position ({done} bytes were done)");
    }

    [Test]
    public static async Task FtpsExplicitTls()
    {
        await using var ftp = await FtpTestServer.StartAsync(tls: true);
        var data = TestServer.Expected(600_000);
        ftp.Put("secure/album.zip", data);
        var (mgr, dir) = Manager(connections: 3);
        using var _ = dir;
        await using var __ = mgr;
        var item = mgr.Add(new AddRequest { Url = ftp.Url("secure/album.zip", "ftps") });
        await EngineTests.WaitFor(mgr, item, DownloadStatus.Complete);
        Assert.Bytes(data, File.ReadAllBytes(item.FullPath));
        Assert.True(ftp.Log.Contains("AUTH TLS") && ftp.Log.Contains("PROT P"), "control and data encrypted");

        // With the normal certificate check, a self-signed certificate is refused and not retried.
        mgr.FtpOptions = new FtpOptions();
        var strict = mgr.Add(new AddRequest { Url = ftp.Url("secure/album.zip", "ftps"), FileName = "strict.zip" });
        await EngineTests.WaitFor(mgr, strict, DownloadStatus.Error);
        Assert.True(strict.Error!.Contains("certificate", StringComparison.OrdinalIgnoreCase) || strict.Error.Contains("TLS"), strict.Error);
    }

    [Test]
    public static async Task FtpFolderListing()
    {
        await using var ftp = await FtpTestServer.StartAsync();
        ftp.Put("pub/a.zip", new byte[10]);
        ftp.Put("pub/docs/b.pdf", new byte[20]);
        await using var c = await FtpConnection.OpenAsync(FtpTarget.Parse(new Uri(ftp.Url("pub/"))), new FtpOptions(), default);
        var entries = await c.ListAsync("/pub", default);
        Assert.Equal("a.zip:10|docs:dir", string.Join("|", entries.OrderBy(e => e.Name).Select(e => e.Name + ":" + (e.IsDirectory ? "dir" : e.Size.ToString()))));
    }
}
