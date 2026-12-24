using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;

namespace SwiftGet.Core.Engine;

/// <summary>Where yt-dlp and ffmpeg are: a Tools folder next to SwiftGet.exe (the build puts them there), then PATH.</summary>
public sealed class VideoTools
{
    public string? YtDlp { get; init; }
    public string? Ffmpeg { get; init; }
    public bool Available => YtDlp is not null;

    public static VideoTools Find(string? appDir = null)
    {
        appDir ??= AppContext.BaseDirectory;
        return new VideoTools { YtDlp = Locate(appDir, "yt-dlp"), Ffmpeg = Locate(appDir, "ffmpeg") };
    }

    private static string? Locate(string appDir, string name)
    {
        var exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        var local = Path.Combine(appDir, "Tools", exe);
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }
}

/// <summary>One choice in the video dialog: "Best quality", "1080p", "720p"…, "Audio only".</summary>
public sealed record VideoChoice(string Label, string Selector, long Size, bool AudioOnly)
{
    public override string ToString() => Label;
}

public sealed record VideoInfo(string Title, string PageUrl, double? Duration, string Site, IReadOnlyList<VideoChoice> Choices);

/// <summary>Asks yt-dlp what a page offers (<c>yt-dlp -J</c>) and turns its formats into a short list of choices.</summary>
public static class VideoProbe
{
    /// <summary>yt-dlp format for a quality word of the API and console tool: best, 1080, 720, 480, 360, audio.</summary>
    public static string SelectorFor(string? quality, bool canMerge)
    {
        var q = (quality ?? "best").Trim().ToLowerInvariant().TrimEnd('p');
        if (q == "audio") return "ba[ext=m4a]/ba/b";
        if (int.TryParse(q, NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h > 0)
            return canMerge ? $"bv*[height<={h}]+ba/b[height<={h}]" : $"b[height<={h}]/b";
        return canMerge ? "bv*+ba/b" : "b";
    }

    public static async Task<VideoInfo> GetInfoAsync(VideoTools tools, string url, string? referrer, CancellationToken ct)
    {
        if (!tools.Available) throw new DownloadException("yt-dlp was not found (it belongs in the Tools folder next to SwiftGet.exe)", false);
        var args = new List<string> { "-J", "--no-playlist", "--no-colors", "--no-warnings" };
        if (!string.IsNullOrWhiteSpace(referrer)) { args.Add("--referer"); args.Add(referrer); }
        args.Add("--");
        args.Add(url);
        var (code, stdout, stderr) = await VideoProcess.RunAsync(tools.YtDlp!, args, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout)) throw VideoProcess.ErrorFrom(stderr, "yt-dlp could not read this page");
        JsonObject info;
        try { info = JsonNode.Parse(stdout)!.AsObject(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new DownloadException("yt-dlp returned something unreadable", false, e);
        }
        return FromJson(info, url, tools.Ffmpeg is not null);
    }

    /// <summary>Builds the choices from yt-dlp's JSON. Without ffmpeg only single-file formats can be used (no merging).</summary>
    public static VideoInfo FromJson(JsonObject info, string url, bool canMerge)
    {
        static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static double? Num(JsonNode? n)
        {
            if (n is not JsonValue v) return null;
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            return null;
        }

        var title = Str(info["title"]);
        if (title.Length == 0) title = "video";
        double? duration = Num(info["duration"]);
        var formats = (info["formats"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (formats.Count == 0) formats.Add(info);

        long SizeOf(JsonObject f)
        {
            var s = Num(f["filesize"]) ?? Num(f["filesize_approx"]);
            if (s is null && Num(f["tbr"]) is { } tbr && duration is { } dur) s = tbr * 1000 / 8 * dur;
            return s is { } x ? (long)x : -1;
        }
        bool HasVideo(JsonObject f) => Str(f["vcodec"]) is var v && v != "none" && (v.Length > 0 || Num(f["height"]) is not null);
        bool HasAudio(JsonObject f) => Str(f["acodec"]) is var a && a != "none";
        bool AudioOnly(JsonObject f) => Str(f["vcodec"]) == "none" && HasAudio(f);

        var bestAudio = formats.Where(AudioOnly).OrderByDescending(f => Num(f["abr"]) ?? Num(f["tbr"]) ?? 0).FirstOrDefault();
        long audioSize = bestAudio is null ? 0 : Math.Max(0, SizeOf(bestAudio));
        var heights = formats.Where(HasVideo).Select(f => Num(f["height"])).OfType<double>().Select(h => (int)h)
                             .Where(h => h > 0).Distinct().OrderByDescending(h => h).ToList();

        long BestSizeAt(int? h, bool merged)
        {
            var candidates = formats.Where(f => HasVideo(f) && (h is null || (int)(Num(f["height"]) ?? 0) == h)
                                                && (merged || HasAudio(f) || Str(f["acodec"]).Length == 0));
            var best = candidates.OrderByDescending(f => Num(f["tbr"]) ?? 0).FirstOrDefault();
            if (best is null) return -1;
            var s = SizeOf(best);
            return s < 0 ? -1 : s + (merged && !HasAudio(best) ? audioSize : 0);
        }

        var choices = new List<VideoChoice>();
        if (canMerge)
        {
            choices.Add(new("Best quality", "bv*+ba/b", BestSizeAt(heights.Count > 0 ? heights[0] : null, true), false));
            foreach (var h in heights.Skip(1).Take(6))
                choices.Add(new($"{h}p", $"bv*[height<={h}]+ba/b[height<={h}]", BestSizeAt(h, true), false));
        }
        else
        {
            choices.Add(new("Best quality", "b", BestSizeAt(null, false), false));
            foreach (var h in heights.Skip(1).Take(6))
                choices.Add(new($"{h}p", $"b[height<={h}]/b", BestSizeAt(h, false), false));
        }
        if (bestAudio is not null) choices.Add(new("Audio only", "ba[ext=m4a]/ba/b", audioSize > 0 ? audioSize : -1, true));
        if (heights.Count > 0) choices[0] = choices[0] with { Label = $"Best quality ({heights[0]}p)" };

        var site = Str(info["extractor_key"]);
        var page = Str(info["webpage_url"]);
        return new VideoInfo(title, page.Length > 0 ? page : url, duration, site.Length > 0 ? site : Str(info["extractor"]), choices);
    }
}

internal static class VideoProcess
{
    public static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        using var p = Process.Start(psi) ?? throw new DownloadException("Could not start " + Path.GetFileName(exe), false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var outTask = p.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = p.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return (p.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            if (ct.IsCancellationRequested) throw;
            throw new DownloadException("yt-dlp took too long to answer", true);
        }
    }

    public static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>The last "ERROR:" line of yt-dlp, as a DownloadException (network problems are retried).</summary>
    public static DownloadException ErrorFrom(string stderr, string fallback)
    {
        var line = stderr.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.Ordinal));
        var text = line is null ? fallback : line["ERROR:".Length..].Trim();
        if (text.Length > 300) text = text[..300];
        bool transient = text.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                         || text.Contains("Connection", StringComparison.OrdinalIgnoreCase)
                         || text.Contains("HTTP Error 5", StringComparison.Ordinal)
                         || text.Contains("HTTP Error 429", StringComparison.Ordinal)
                         || text.Contains("Temporary failure", StringComparison.OrdinalIgnoreCase);
        return new DownloadException(text, transient);
    }
}

/// <summary>
/// Downloads a video page with yt-dlp (ffmpeg merges separate video and audio). Progress comes from yt-dlp's
/// progress lines; Stop ends the process, and the next start continues yt-dlp's own .part files.
/// </summary>
public sealed class VideoDownloader(DownloadItem item, VideoTools tools, Func<long> rateLimit, TimeProvider? time = null) : IDownloader
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    public event Action<DownloadItem>? StatusChanged;

    private void SetStatus(DownloadStatus s)
    {
        if (item.Status == s) return;
        item.Status = s;
        StatusChanged?.Invoke(item);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (!tools.Available) throw new DownloadException("yt-dlp was not found (it belongs in the Tools folder next to SwiftGet.exe)", false);
        item.Error = null;
        item.LastTryAt = _time.GetLocalNow();
        SetStatus(DownloadStatus.Connecting);
        Directory.CreateDirectory(item.Directory);

        // No name chosen (added through the API or the console): the video's title.
        var template = string.IsNullOrWhiteSpace(item.FileName) ? "%(title).150B.%(ext)s"
            : Path.GetFileNameWithoutExtension(item.FileName).Replace("%", "%%") + ".%(ext)s";
        var args = new List<string>
        {
            "--newline", "--no-colors", "--no-playlist", "--progress", "--no-quiet", "--no-mtime",
            "--progress-template", "download:SGPROG %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s %(info.format_id)s",
            "--print", "after_move:SGFILE %(filepath)s",
            "--no-simulate",
            "-f", string.IsNullOrWhiteSpace(item.VideoFormat) ? (tools.Ffmpeg is null ? "b" : "bv*+ba/b") : item.VideoFormat,
            "-P", item.Directory,
            "-o", template,
        };
        if (tools.Ffmpeg is not null)
        {
            args.Add("--ffmpeg-location");
            args.Add(tools.Ffmpeg);
            if (item.Category != Categories.Music) { args.Add("--merge-output-format"); args.Add("mp4/mkv"); }
        }
        if (!string.IsNullOrWhiteSpace(item.Referrer)) { args.Add("--referer"); args.Add(item.Referrer); }
        if (!string.IsNullOrWhiteSpace(item.Cookies)) { args.Add("--add-header"); args.Add("Cookie:" + item.Cookies); }
        long rate = rateLimit();
        if (rate > 0) { args.Add("--limit-rate"); args.Add(rate.ToString(CultureInfo.InvariantCulture)); }
        args.Add("--");
        args.Add(item.Url);

        var psi = new ProcessStartInfo(tools.YtDlp!)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";

        using var p = Process.Start(psi) ?? throw new DownloadException("Could not start yt-dlp", false);
        var stderr = new System.Text.StringBuilder();
        var errTask = Task.Run(async () =>
        {
            string? l;
            while ((l = await p.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
                lock (stderr) { if (stderr.Length < 64_000) stderr.AppendLine(l); }
        }, CancellationToken.None);

        string? finalPath = null, currentFormat = null;
        long doneStreams = 0, currentTotal = 0;
        using (ct.Register(() => VideoProcess.Kill(p)))
        {
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false)) is not null)
            {
                if (line.StartsWith("SGPROG ", StringComparison.Ordinal))
                {
                    var f = line.Split(' ');
                    if (f.Length < 5) continue;
                    long got = ParseLong(f[1]), total = ParseLong(f[2]) is var t and > 0 ? t : ParseLong(f[3]);
                    if (currentFormat is not null && f[4] != currentFormat) doneStreams += currentTotal;
                    currentFormat = f[4];
                    if (total > 0) currentTotal = total;
                    lock (item.SyncRoot)
                    {
                        item.DownloadedBytes = doneStreams + Math.Max(0, got);
                        if (doneStreams + currentTotal > item.TotalBytes) item.TotalBytes = doneStreams + currentTotal;
                        item.ActiveConnections = 1;
                    }
                    SetStatus(DownloadStatus.Downloading);
                }
                else if (line.StartsWith("[Merger]", StringComparison.Ordinal) || line.StartsWith("[ExtractAudio]", StringComparison.Ordinal)
                         || line.StartsWith("[VideoConvertor]", StringComparison.Ordinal) || line.StartsWith("[FixupM3u8]", StringComparison.Ordinal))
                {
                    SetStatus(DownloadStatus.Merging);
                }
                else if (line.StartsWith("SGFILE ", StringComparison.Ordinal))
                {
                    finalPath = line["SGFILE ".Length..].Trim();
                }
            }
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await errTask.ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0 || finalPath is null || !File.Exists(finalPath))
        {
            string err;
            lock (stderr) err = stderr.ToString();
            throw VideoProcess.ErrorFrom(err, p.ExitCode != 0 ? $"yt-dlp stopped with code {p.ExitCode}" : "yt-dlp did not save a file");
        }

        var length = new FileInfo(finalPath).Length;
        lock (item.SyncRoot)
        {
            item.Directory = Path.GetDirectoryName(finalPath) ?? item.Directory;
            item.FileName = Path.GetFileName(finalPath);
            item.TotalBytes = length;
            item.DownloadedBytes = length;
            item.ActiveConnections = 0;
            item.CompletedAt = _time.GetLocalNow();
            item.Attempts = 0;
        }
        SetStatus(DownloadStatus.Complete);
    }

    private static long ParseLong(string s)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? (long)d : -1;
}
