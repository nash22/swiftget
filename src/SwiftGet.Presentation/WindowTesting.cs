using System.Globalization;
using System.Net;
using System.Text;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Storage;

namespace SwiftGet.Presentation;

/// <summary>
/// "SwiftGet.exe --window-test folder light|dark [first step]": SwiftGet opens every window with made-up downloads, checks the
/// layout and saves pictures. It uses its own data folder and no network, so the user's list, settings and browsers are not touched.
/// </summary>
public sealed record WindowTestRequest(string Folder, bool Dark, int FirstStep)
{
    public static WindowTestRequest? Parse(IReadOnlyList<string> args)
    {
        if (args.Count < 3 || !args[0].Equals("--window-test", StringComparison.OrdinalIgnoreCase)) return null;
        int first = args.Count > 3 && int.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 1;
        return new WindowTestRequest(Path.GetFullPath(args[1]), args[2].Equals("dark", StringComparison.OrdinalIgnoreCase), Math.Max(1, first));
    }

    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), $"SwiftGet-window-test-{Environment.ProcessId}");

    /// <summary>One line per event, read by Test-Windows.ps1: START, OK, PROBLEM or DONE, the step, its name, the picture, a text.</summary>
    public void Log(string what, int step = 0, string name = "", string picture = "", string text = "")
    {
        static string Clean(string s) => s.Replace('\t', ' ').Replace("\r", "").Replace("\n", " | ");
        File.AppendAllText(Path.Combine(Folder, "steps.txt"),
            string.Join('\t', what, step.ToString(CultureInfo.InvariantCulture), Clean(name), picture, Clean(text)) + "\n", new UTF8Encoding(false));
    }

    /// <summary>"07 Options, Browser.png"</summary>
    public static string PictureName(int step, string name)
        => $"{step:00} " + string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '-')) + ".png";
}

/// <summary>Where a control or a text is in its window.</summary>
public readonly record struct LayoutBox(string Name, double X, double Y, double Width, double Height, bool IsText = false, bool Scrolls = false)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

public static class LayoutRules
{
    /// <summary>Controls and texts that cover each other, or stick out of the window.</summary>
    public static List<string> Check(IReadOnlyList<LayoutBox> boxes, double width, double height)
    {
        const double slack = 2.5; // borders may touch, and rounding
        var found = new List<string>();
        for (int i = 0; i < boxes.Count; i++)
        {
            var a = boxes[i];
            if (!a.Scrolls && (a.X < -slack || a.Y < -slack || a.Right > width + slack || a.Bottom > height + slack))
                found.Add($"{a.Name} is cut off at the edge of the window");
            for (int j = i + 1; j < boxes.Count; j++)
            {
                var b = boxes[j];
                double w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X), h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
                // Lines of text have empty space above and below the letters.
                double hSlack = a.IsText || b.IsText ? 5 : slack;
                if (w > slack && h > hSlack) found.Add($"{a.Name} and {b.Name} overlap by {w:0} x {h:0}");
            }
        }
        return found;
    }
}

/// <summary>Made-up downloads for the window test. The sites are example.com ones, answered by <see cref="SampleSite"/>.</summary>
public static class SampleData
{
    public const string Site = "https://files.example.com";
    private const long MB = 1024 * 1024;

    public static void Prepare(string dataDir, bool dark)
    {
        Directory.CreateDirectory(dataDir);
        var store = new Store(dataDir);
        store.SaveSettings(new AppSettings
        {
            DownloadRoot = @"C:\Downloads", Theme = dark ? "Dark" : "Light", MonitorClipboard = false, TrayHintShown = true,
            SiteLogins = [new SiteLogin { Site = "files.example.com", User = "anna", Password = Secret.Protect("example") },
                          new SiteLogin { Site = "ftp.example.org/pub", User = "guest", Password = Secret.Protect("example") }],
        });
        var night = new DownloadQueue
        {
            Id = "night", Name = "Night queue", MaxConcurrent = 2, ScheduleEnabled = true, StartAt = new TimeSpan(2, 0, 0), StopAt = new TimeSpan(6, 30, 0),
            Days = [DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday], WhenDone = QueueEndAction.Sleep,
        };
        store.SaveDownloads(new DownloadList
        {
            Queues = [new DownloadQueue { Id = DownloadQueue.MainId, Name = "Main queue" }, night],
            Items =
            [
                Item("ubuntu-26.04-desktop-amd64.iso", Categories.General, 4700 * MB, 0.43, "Ubuntu, for the laptop"),
                Item("holiday-video-2026.mp4", Categories.Video, 1830 * MB, 0.71),
                Item("annual-report-2026.pdf", Categories.Documents, 12 * MB, 1, "Read before Monday"),
                Item("live-album.flac", Categories.Music, 412 * MB, 0.18),
                Item("photo-editor-setup.exe", Categories.Programs, 96 * MB, 1),
                Item("backup-2026-12.zip", Categories.Compressed, 7400 * MB, 0.05, queue: "night"),
                Item("a-file-with-a-very-long-name-that-does-not-fit-into-the-column-of-the-list-at-all-final-version-2.zip", Categories.Compressed, 58 * MB, 0, queue: "night"),
                Item("lecture-07.mkv", Categories.Video, -1, 0),
                Item("old-driver.zip", Categories.Compressed, 21 * MB, 0.3),
            ],
        });
    }

    private static DownloadItem Item(string name, string category, long size, double done, string description = "", string queue = DownloadQueue.MainId) => new()
    {
        Id = name, Url = $"{Site}/pub/{Uri.EscapeDataString(name)}", Referrer = Site + "/pub/", FileName = name, Category = category,
        Directory = $@"C:\Downloads\{category}", TotalBytes = size, DownloadedBytes = (long)(Math.Max(size, 0) * done), Resumable = size > 0, Description = description,
        QueueId = queue, Status = done >= 1 ? DownloadStatus.Complete : DownloadStatus.Stopped, AddedAt = DateTimeOffset.Now.AddHours(-5),
        LastTryAt = DateTimeOffset.Now.AddMinutes(-12), CompletedAt = done >= 1 ? DateTimeOffset.Now.AddMinutes(-9) : null,
    };

    /// <summary>Makes some of the loaded downloads look busy. The manager must not be started, so nothing really runs.</summary>
    public static void MakeBusy(DownloadManager mgr)
    {
        foreach (var item in mgr.Items)
        {
            if (item.FileName.StartsWith("ubuntu", StringComparison.Ordinal)) Busy(item, 8, 11.4 * MB);
            else if (item.FileName.StartsWith("holiday", StringComparison.Ordinal)) Busy(item, 4, 3.2 * MB);
            else if (item.FileName.StartsWith("lecture", StringComparison.Ordinal))
                (item.Status, item.Attempts, item.NextRetryAt, item.Error) = (DownloadStatus.Retrying, 2, DateTimeOffset.Now.AddMinutes(15), "The connection was closed");
            else if (item.FileName.StartsWith("old-driver", StringComparison.Ordinal))
                (item.Status, item.Error) = (DownloadStatus.Error, "404 Not Found: the file is no longer on the server");
        }
    }

    private static void Busy(DownloadItem item, int connections, double speed)
    {
        lock (item.SyncRoot)
        {
            item.Status = DownloadStatus.Downloading;
            item.Speed = speed;
            item.ActiveConnections = connections;
            item.Segments.Clear();
            long part = item.TotalBytes / connections, done = item.DownloadedBytes;
            item.DownloadedBytes = 0;
            for (int i = 0; i < connections; i++)
            {
                long start = i * part, end = i == connections - 1 ? item.TotalBytes - 1 : start + part - 1;
                // Not all equally far, as in life.
                long got = (long)Math.Min(end - start, done / (double)connections * (0.7 + 0.6 * i / (connections - 1)));
                item.Segments.Add(new Segment { Start = start, End = end, Position = start + got, Claimed = true, State = "Receiving data..." });
                item.DownloadedBytes += got;
            }
        }
    }

    public static IReadOnlyList<string> PageLinks { get; } =
        [.. Enumerable.Range(1, 9).Select(i => $"{Site}/photos/beach-{i:00}.jpg"), $"{Site}/pub/annual-report-2026.pdf", $"{Site}/pub/photos.zip",
            $"{Site}/pub/interview.mp3", $"{Site}/pub/trailer.mp4", $"{Site}/about.html"];
}

/// <summary>Answers for files.example.com inside the program, so the window test needs no network.</summary>
public sealed class SampleSite : HttpMessageHandler
{
    private static readonly string Listing = "<html><head><title>Index of /pub</title></head><body><h1>Index of /pub</h1><pre><a href=\"../\">../</a>\n"
        + string.Concat(new[] { ("annual-report-2026.pdf", "12M"), ("holiday-video-2026.mp4", "1.8G"), ("interview.mp3", "48M"), ("live-album.flac", "412M"),
                ("photo-editor-setup.exe", "96M"), ("photos.zip", "310M"), ("readme.txt", "2.1K"), ("slides.pptx", "7.4M"), ("source-code.tar.gz", "18M") }
            .Select(f => $"<a href=\"{f.Item1}\">{f.Item1}</a>{new string(' ', 50 - f.Item1.Length)} 24-Dec-2026 10:15  {f.Item2}\n"))
        + "</pre></body></html>";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var answer = new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request, Content = new ByteArrayContent([]) };
        if (request.RequestUri!.AbsolutePath == "/pub/")
        {
            answer.StatusCode = HttpStatusCode.OK;
            answer.Content = new StringContent(Listing, Encoding.UTF8, "text/html");
        }
        return Task.FromResult(answer);
    }
}

/// <summary>A torrent with made-up files; it never connects to anyone.</summary>
public sealed class SampleTorrents : ITorrentEngine
{
    public Task<TorrentMetadata> ReadAsync(string source, CancellationToken ct)
    {
        TorrentFileInfo[] files = [new(0, "Open Course/01 Welcome.mp4", 310_000_000), new(1, "Open Course/02 First steps.mp4", 455_000_000),
            new(2, "Open Course/Slides/All slides.pdf", 9_300_000), new(3, "Open Course/readme.txt", 2_100)];
        return Task.FromResult(new TorrentMetadata("Open Course", new string('a', 40), files.Sum(f => f.Size), files, @"C:\Downloads\sample.torrent"));
    }

    public IDownloader CreateDownloader(DownloadItem item, Action<DownloadItem> changed) => throw new NotSupportedException();
    public Task StopSeedingAsync(DownloadItem item) => Task.CompletedTask;
    public Task RemoveAsync(DownloadItem item, bool deleteFiles) => Task.CompletedTask;
    public Task ApplyLimitsAsync(long downloadBps, long uploadBps) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
