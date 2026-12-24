using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using SwiftGet.Presentation;

namespace SwiftGet.App.Services;

/// <summary>
/// Windows notifications ("Download complete", "Download failed", "Queue finished"). A click brings SwiftGet to the
/// front; Open and Open folder act on the file. Falls back to a balloon on the tray icon if Windows refuses.
/// </summary>
internal sealed class ToastNotifier : INotificationService, IDisposable
{
    private readonly IShellService _shell;
    private readonly DispatcherQueue _ui;
    private readonly Action _bringToFront;
    private readonly Action<string, string>? _fallback;
    private readonly bool _registered;

    public ToastNotifier(IShellService shell, DispatcherQueue ui, Action bringToFront, Action<string, string>? fallback)
    {
        _shell = shell;
        _ui = ui;
        _bringToFront = bringToFront;
        _fallback = fallback;
        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnInvoked;
            manager.Register();
            _registered = true;
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
    }

    public void Show(string title, string text, string? path = null)
    {
        if (!_registered)
        {
            _fallback?.Invoke(title, text);
            return;
        }
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("action", "show")
                .AddText(title)
                .AddText(text);
            if (path is not null && File.Exists(path))
            {
                builder.AddButton(new AppNotificationButton("Open").AddArgument("action", "open").AddArgument("path", path));
                builder.AddButton(new AppNotificationButton("Open folder").AddArgument("action", "folder").AddArgument("path", path));
            }
            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            _fallback?.Invoke(title, text);
        }
    }

    /// <summary>Raised on a background thread.</summary>
    private void OnInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        args.Arguments.TryGetValue("action", out var action);
        args.Arguments.TryGetValue("path", out var path);
        switch (action)
        {
            case "open" when path is not null:
                _shell.OpenFile(path);
                break;
            case "folder" when path is not null:
                _shell.ShowInFolder(path);
                break;
            default:
                _ui.TryEnqueue(() => _bringToFront());
                break;
        }
    }

    public void Dispose()
    {
        if (!_registered) return;
        try
        {
            AppNotificationManager.Default.NotificationInvoked -= OnInvoked;
            AppNotificationManager.Default.Unregister();
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
        }
    }
}
