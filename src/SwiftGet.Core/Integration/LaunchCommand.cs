using System.Text.Json.Nodes;

namespace SwiftGet.Core.Integration;

/// <summary>One file asked for on the command line.</summary>
public sealed record AddSpec(string Url, string? Directory = null, string? FileName = null);

/// <summary>
/// What SwiftGet.exe was started with. Understands the IDM-style switches, so scripts written for
/// IDM keep working:
/// <code>
/// SwiftGet.exe /d URL [/p folder] [/f name] [/n] [/a]   add a download
/// SwiftGet.exe /s                                       start the main queue
/// SwiftGet.exe URL [URL…]                               add with the usual dialog
/// SwiftGet.exe --minimized                              start in the notification area
/// </code>
/// /n = no questions (start at once, no dialog); /a = add to the queue without starting.
/// Switches may start with "/" or "-". The browser starting SwiftGet as its native host is recognised too.
/// </summary>
public sealed record LaunchCommand
{
    public bool HostMode { get; init; }
    public bool Minimized { get; init; }
    public bool StartQueue { get; init; }
    public bool Silent { get; init; }
    public bool Later { get; init; }
    public IReadOnlyList<AddSpec> Adds { get; init; } = [];
    public IReadOnlyList<string> Problems { get; init; } = [];

    public bool HasWork => Adds.Count > 0 || StartQueue;

    public static LaunchCommand Parse(IReadOnlyList<string> args)
    {
        // Chrome starts a native host with "chrome-extension://<id>/" (and on Windows "--parent-window=N");
        // Firefox with the manifest path and the add-on id.
        if (args.Any(a => a.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                          || a.Equals(HostRegistration.FirefoxExtensionId, StringComparison.OrdinalIgnoreCase)
                          || a.EndsWith(HostRegistration.HostName + ".json", StringComparison.OrdinalIgnoreCase)
                          || a.EndsWith(HostRegistration.HostName + ".firefox.json", StringComparison.OrdinalIgnoreCase)
                          || a.Equals("--nmhost", StringComparison.OrdinalIgnoreCase)))
            return new LaunchCommand { HostMode = true };

        bool minimized = false, startQueue = false, silent = false, later = false;
        var adds = new List<AddSpec>();
        var problems = new List<string>();
        AddSpec? current = null;

        void Flush()
        {
            if (current is not null) adds.Add(current);
            current = null;
        }

        for (int i = 0; i < args.Count; i++)
        {
            var a = args[i].Trim();
            if (a.Length == 0) continue;
            // Windows adds these when it starts SwiftGet for a click on one of its notifications.
            if (a.StartsWith("----", StringComparison.Ordinal) || a.Equals("-Embedding", StringComparison.OrdinalIgnoreCase)
                || a.Equals("/Embedding", StringComparison.OrdinalIgnoreCase)) continue;
            bool isLink = IsUrl(a);
            var sw = !isLink && a.Length >= 2 && (a[0] == '/' || a[0] == '-') && !a.StartsWith("//", StringComparison.Ordinal)
                ? a.TrimStart('/', '-').ToLowerInvariant() : null;
            string? Next() => i + 1 < args.Count ? args[++i] : null;

            switch (sw)
            {
                case "d":
                    Flush();
                    var url = Next();
                    if (IsUrl(url)) current = new AddSpec(url!.Trim());
                    else problems.Add($"/d needs an http or https address, got \"{url}\"");
                    break;
                case "p":
                    var dir = Next();
                    if (current is null) problems.Add("/p must follow /d URL");
                    else if (!string.IsNullOrWhiteSpace(dir)) current = current with { Directory = dir.Trim() };
                    break;
                case "f":
                    var name = Next();
                    if (current is null) problems.Add("/f must follow /d URL");
                    else if (!string.IsNullOrWhiteSpace(name)) current = current with { FileName = name.Trim() };
                    break;
                case "n": silent = true; break;
                case "a": later = true; break;
                case "s": startQueue = true; break;
                case "q": case "h": break; // IDM's quit / hang-up after download: not supported, ignored
                case "minimized": case "tray": minimized = true; break;
                case null when isLink:
                    Flush();
                    adds.Add(new AddSpec(a));
                    break;
                default:
                    problems.Add($"Unknown argument \"{a}\"");
                    break;
            }
        }
        Flush();
        return new LaunchCommand
        {
            Minimized = minimized, StartQueue = startQueue, Silent = silent, Later = later, Adds = adds, Problems = problems,
        };
    }

    /// <summary>A link SwiftGet takes: http(s), ftp(s), a magnet link, or a .torrent file (opened from Explorer).</summary>
    private static bool IsUrl(string? s)
    {
        if (s is null) return false;
        var t = s.Trim();
        if (t.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) && Path.IsPathFullyQualified(t)) return true;
        return Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" or "ftp" or "ftps";
    }

    public JsonObject ToMessage() => new()
    {
        ["type"] = "command",
        ["minimized"] = Minimized,
        ["startQueue"] = StartQueue,
        ["silent"] = Silent,
        ["later"] = Later,
        ["adds"] = new JsonArray(Adds.Select(x => (JsonNode)new JsonObject
        {
            ["url"] = x.Url, ["dir"] = x.Directory, ["filename"] = x.FileName,
        }).ToArray()),
    };

    public static LaunchCommand FromMessage(JsonObject o)
    {
        var adds = new List<AddSpec>();
        if (o["adds"] is JsonArray arr)
            foreach (var n in arr.OfType<JsonObject>())
                if (AppPipe.Str(n, "url") is { } url && IsUrl(url))
                    adds.Add(new AddSpec(url, AppPipe.Str(n, "dir"), AppPipe.Str(n, "filename")));
        return new LaunchCommand
        {
            Minimized = AppPipe.Bool(o, "minimized"),
            StartQueue = AppPipe.Bool(o, "startQueue"),
            Silent = AppPipe.Bool(o, "silent"),
            Later = AppPipe.Bool(o, "later"),
            Adds = adds,
        };
    }
}
