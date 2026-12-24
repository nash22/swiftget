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
                return new JsonObject { ["ok"] = true, ["rules"] = CaptureRules.From(mgr.Settings).ToJson() };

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
                return AppPipe.Error("Downloading from video pages comes in a later step of SwiftGet 3");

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
