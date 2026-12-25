using System.Text.Json.Nodes;
using SwiftGet.Core;
using SwiftGet.Core.Integration;

namespace SwiftGet.Presentation;

/// <summary>
/// Answers messages arriving on the app's pipe (from the browser's native host or a second SwiftGet.exe).
/// It answers at once; dialogs it opens run on the UI thread afterwards, so the browser never waits for the user.
/// </summary>
public sealed class IntegrationHandler(MainViewModel main, DownloadManager mgr, IUiDispatcher ui)
{
    public static string Version => typeof(IntegrationHandler).Assembly.GetName().Version?.ToString(3) ?? "3";

    public async Task<JsonObject> HandleAsync(JsonObject msg)
    {
        switch (AppPipe.Str(msg, "type"))
        {
            case "ping":
                return new JsonObject { ["ok"] = true, ["running"] = true, ["pid"] = Environment.ProcessId, ["version"] = Version };

            case "rules":
                return new JsonObject { ["ok"] = true, ["rules"] = Rules(mgr).ToJson() };

            case "download":
            {
                var url = AppPipe.Str(msg, "url")?.Trim();
                if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "ftp" or "ftps"))
                    return AppPipe.Error("SwiftGet downloads http, https, ftp and ftps links");
                var referrer = AppPipe.Str(msg, "referrer") ?? AppPipe.Str(msg, "pageUrl");
                var cookies = AppPipe.Str(msg, "cookies");
                var name = AppPipe.Str(msg, "filename");
                var size = AppPipe.Long(msg, "fileSize");
                var silent = AppPipe.Bool(msg, "silent");
                await OnUiAsync(() => _ = main.AddFromBrowserAsync(url, referrer, cookies, string.IsNullOrWhiteSpace(name) ? null : name, size, silent));
                return new JsonObject { ["ok"] = true };
            }

            case "video":
            {
                if (!mgr.VideoTools.Available) return AppPipe.Error("yt-dlp was not found next to SwiftGet.exe");
                var page = AppPipe.Str(msg, "url") ?? AppPipe.Str(msg, "pageUrl");
                if (page is null || !Uri.TryCreate(page, UriKind.Absolute, out var pu) || pu.Scheme is not ("http" or "https"))
                    return AppPipe.Error("not a web page address");
                var title = AppPipe.Str(msg, "title");
                await OnUiAsync(() => { _ = main.AddVideoAsync(page, null, title); });
                return new JsonObject { ["ok"] = true };
            }

            case "links":
            {
                var links = (msg["links"] as JsonArray)?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "")
                    .Where(s => s.Length > 0).Take(Core.Engine.BatchPattern.MaxCount).ToList() ?? [];
                if (links.Count == 0) return AppPipe.Error("no links on this page");
                var from = AppPipe.Str(msg, "pageUrl");
                var jar = AppPipe.Str(msg, "cookies");
                await OnUiAsync(() => _ = main.AddLinksAsync(links, from, jar));
                return new JsonObject { ["ok"] = true };
            }

            case "command":
            {
                var cmd = LaunchCommand.FromMessage(msg);
                await OnUiAsync(() => _ = main.RunCommandAsync(cmd));
                return new JsonObject { ["ok"] = true };
            }

            case "show":
                await OnUiAsync(main.RequestShow);
                return new JsonObject { ["ok"] = true };

            default:
                return AppPipe.Error("unknown message type");
        }
    }

    /// <summary>The extension's rules; the video button only when videos can be downloaded.</summary>
    public static CaptureRules Rules(DownloadManager mgr)
        => CaptureRules.From(mgr.Settings) with { VideoButton = mgr.Settings.CaptureVideoButton && mgr.VideoTools.Available };

    /// <summary>
    /// Connects the local API to the window: {"interactive":true} adds open the Add dialog (as from the browser),
    /// and /v1/app/quit closes SwiftGet as File › Exit does.
    /// </summary>
    public ApiService CreateApi()
    {
        var api = new ApiService(mgr);
        api.InteractiveAdd = body =>
        {
            var url = AppPipe.Str(body, "url")!.Trim();
            var name = AppPipe.Str(body, "filename");
            return OnUiAsync(() => _ = main.AddFromBrowserAsync(url, AppPipe.Str(body, "referer"), AppPipe.Str(body, "cookies"),
                string.IsNullOrWhiteSpace(name) ? null : name, AppPipe.Long(body, "size"), silent: false));
        };
        api.Quit = () => ui.Post(main.RequestExit);
        return api;
    }

    /// <summary>Runs <paramref name="action"/> on the UI thread and waits until it has started (not until a dialog closes).</summary>
    private Task OnUiAsync(Action action)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(() =>
        {
            try { action(); done.SetResult(); }
            catch (Exception e) { done.SetException(e); }
        });
        return done.Task;
    }
}
