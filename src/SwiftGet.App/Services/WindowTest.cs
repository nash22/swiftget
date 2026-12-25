using System.Collections.Concurrent;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SwiftGet.Core;
using SwiftGet.Core.Engine;
using SwiftGet.Core.Models;
using SwiftGet.Core.Util;
using SwiftGet.Presentation;
using Windows.Foundation;
using Windows.Graphics;

namespace SwiftGet.App.Services;

/// <summary>Opens every window and menu one by one, checks its layout and saves a picture (see <see cref="WindowTestRequest"/>).</summary>
internal sealed class WindowTest(MainWindow main, DownloadManager mgr, DialogService dialogs, WindowTestRequest request)
{
    private sealed record Step(string Name, Func<Task<Window>> Open, Action? Close = null, bool FromScreen = false);

    private readonly ConcurrentQueue<Exception> _errors = new();

    public async Task RunAsync()
    {
        CrashLog.Written += _errors.Enqueue;
        try
        {
            await Task.Delay(1500);
            int number = 0;
            foreach (var step in Steps())
                if (++number >= request.FirstStep) await RunAsync(number, step);
            request.Log("DONE");
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            request.Log("PROBLEM", 0, "The window test itself", "", e.ToString());
            request.Log("DONE");
        }
        try { Directory.Delete(request.DataDir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Environment.Exit(0);
    }

    private async Task RunAsync(int number, Step step)
    {
        request.Log("START", number, step.Name);
        _errors.Clear();
        var problems = new List<string>();
        var notes = new List<string>();
        var picture = "";
        Window? window = null;
        try
        {
            window = await step.Open();
            await Task.Delay(700); // the opening animation
            Inspect(window, problems, notes);
            var hwnd = Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
            int title = window.AppWindow.Size.Height - window.AppWindow.ClientSize.Height;
            var p = WindowPicture.Take(hwnd, step.FromScreen);
            if (p is null || PngWriter.IsBlank(p.Pixels, p.Width, p.Height, title))
            {
                await Task.Delay(500);
                p = WindowPicture.Take(hwnd, true) ?? p;
            }
            if (p is null) problems.Add("no picture could be taken");
            else
            {
                if (PngWriter.IsBlank(p.Pixels, p.Width, p.Height, title)) problems.Add("the window is empty");
                picture = WindowTestRequest.PictureName(number, step.Name);
                await File.WriteAllBytesAsync(System.IO.Path.Combine(request.Folder, picture), PngWriter.Encode(p.Pixels, p.Width, p.Height));
            }
        }
        catch (Exception e)
        {
            CrashLog.WriteText($"{step.Name}: {e}");
            problems.Add($"{e.GetType().Name}: {e.Message}");
        }
        try
        {
            if (step.Close is not null) step.Close();
            else if (window is not null && window != main) window.Close();
            await Task.Delay(250);
        }
        catch (Exception e)
        {
            CrashLog.WriteText($"closing {step.Name}: {e}");
            problems.Add($"closing it: {e.GetType().Name}: {e.Message}");
        }
        while (_errors.TryDequeue(out var error)) problems.Add($"{error.GetType().Name}: {error.Message}");
        request.Log(problems.Count > 0 ? "PROBLEM" : "OK", number, step.Name, picture, string.Join("; ", problems.Concat(notes).Distinct()));
    }

    // ------------------------------------------------------------------ the windows

    private IEnumerable<Step> Steps()
    {
        var url = SampleData.Site + "/pub/new-film-2026.mp4";
        DownloadRowViewModel Row(DownloadStatus s) => main.Vm.Rows.First(r => r.Item.Status == s);

        yield return new("Main window", () =>
        {
            if (Find<ListView>(main.Content, "List") is { } list) list.SelectedIndex = 0;
            return Task.FromResult<Window>(main);
        });
        foreach (var title in new[] { "Tasks", "File", "Downloads", "View", "Help" }) yield return MenuStep(title);
        yield return FlyoutStep("Right-click menu of a download", () => Find<ListView>(main.Content, "List"), new Point(60, 40));
        yield return FlyoutStep("Right-click menu of a column", () => Find<Controls.CellsPanel>(main.Content, "HeaderPanel")?.Children[0] as FrameworkElement, new Point(30, 20));
        var size = main.AppWindow.Size;
        yield return new("Main window, small", () =>
        {
            double scale = main.Content.XamlRoot.RasterizationScale;
            main.AppWindow.Resize(new SizeInt32((int)(760 * scale), (int)(480 * scale)));
            return Task.FromResult<Window>(main);
        }, () => main.AppWindow.Resize(size));

        yield return Dialog("Add URL", () => dialogs.AskUrlAsync(url));
        yield return Dialog("Add URL with a login", () => dialogs.AskUrlAsync(url), w =>
        {
            foreach (var box in All<CheckBox>(w.Content).Where(b => b.Content as string == "Use a login").ToList()) box.IsChecked = true;
        });
        yield return Dialog("Download File Info", () => dialogs.ShowFileInfoAsync(
            new AddDownloadViewModel(mgr, url, fileSize: 734_003_200) { Description = "For the weekend" }));
        yield return Dialog("Download File Info, already in the list", () => dialogs.ShowFileInfoAsync(new AddDownloadViewModel(mgr, Row(DownloadStatus.Complete).Item.Url)));
        yield return Dialog("Properties", () => dialogs.ShowPropertiesAsync(new PropertiesViewModel(mgr, Row(DownloadStatus.Downloading))));
        yield return Dialog("Batch download", () => dialogs.ShowBatchAsync(new BatchViewModel(SampleData.Site + "/photos/beach-01.jpg")));
        yield return Dialog("Download links", () => dialogs.ShowOpenDirectoryAsync(OpenDirectoryViewModel.ForLinks(mgr, SampleData.PageLinks, SampleData.Site)));
        var folder = new OpenDirectoryViewModel(mgr, SampleData.Site + "/pub/");
        yield return Dialog("Download a folder", () => dialogs.ShowOpenDirectoryAsync(folder), async _ => await folder.ScanAsync());
        var video = new AddVideoViewModel(mgr, "https://video.example.com/watch/42", null, "How bridges are built");
        foreach (var c in new[] { new VideoChoice("1080p", "a", 412_000_000, false), new VideoChoice("720p", "b", 230_000_000, false), new VideoChoice("Audio only", "c", 31_000_000, true) })
            video.Choices.Add(new VideoChoiceRow(c));
        video.Choice = video.Choices[0];
        yield return Dialog("Download video", () => dialogs.ShowVideoAsync(video));
        var torrent = new AddTorrentViewModel(mgr, "magnet:?xt=urn:btih:" + new string('a', 40) + "&dn=Open+Course");
        yield return Dialog("Add torrent", () => dialogs.ShowTorrentAsync(torrent), async _ => await torrent.LoadAsync());

        var sections = new[] { "Downloads", "Save to", "Browser", "Site logins", "Torrents and video", "General" };
        for (int i = 0; i < sections.Length; i++)
        {
            int section = i;
            yield return Dialog($"Options, {sections[i]}", () => dialogs.ShowOptionsAsync(new OptionsViewModel(mgr)
            {
                ExtensionFolder = System.IO.Path.Combine(AppContext.BaseDirectory, "Extension"),
                BrowserStatus = "SwiftGet is registered with Chrome, Edge, Chromium, Firefox (Brave, Vivaldi and Opera use Chrome's entry).",
            }), w =>
            {
                var list = Find<ListView>(w.Content, "SectionList") ?? throw new InvalidOperationException("the list of sections was not found");
                list.SelectedIndex = section;
            });
        }
        yield return Dialog("Scheduler", () => dialogs.ShowSchedulerAsync(new SchedulerViewModel(mgr)));
        yield return Dialog("Scheduler, a queue with times", () =>
        {
            var vm = new SchedulerViewModel(mgr);
            vm.SelectedQueue = vm.Queues.Last();
            return dialogs.ShowSchedulerAsync(vm);
        });

        yield return Progress("Progress window", DownloadStatus.Downloading);
        yield return Progress("Progress window, speed limiter", DownloadStatus.Downloading, w => Tab(w, 1));
        yield return Progress("Progress window, on completion", DownloadStatus.Downloading, w => Tab(w, 2));
        yield return Progress("Progress window, without details", DownloadStatus.Downloading, w => ((Dialogs.ProgressWindow)w).Vm.ShowDetails = false);
        yield return Progress("Progress window, failed", DownloadStatus.Error);
        yield return Progress("Download complete", DownloadStatus.Complete);

        yield return Dialog("Delete", () => dialogs.ConfirmDeleteAsync(2, anyFinished: true));
        yield return Dialog("Edit description", () => dialogs.AskTextAsync("Description", "Ubuntu, for the laptop"));
        yield return Dialog("Queue finished countdown", () => dialogs.CountdownAsync("Queue finished", "\"Night queue\" is done. This PC goes to sleep in {0} seconds.", 60));
        yield return Dialog("Message", () => dialogs.ShowMessageAsync("SwiftGet",
            "The file could not be saved: there is not enough free space on drive C:. SwiftGet needs 4.6 GB and 1.2 GB is free."));
        yield return Dialog("About SwiftGet", main.ShowAboutAsync);
    }

    /// <summary>Opens a dialog, waits for its window and brings it into the state to look at.</summary>
    private Step Dialog(string name, Func<Task> show, Action<Window>? prepare = null)
        => Dialog(name, show, prepare is null ? null : w => { prepare(w); return Task.CompletedTask; });

    private Step Dialog(string name, Func<Task> show, Func<Window, Task>? prepare)
        => new(name, async () =>
        {
            var before = dialogs.Windows.ToHashSet();
            var shown = show();
            if (shown.IsFaulted) await shown;
            var window = dialogs.Windows.FirstOrDefault(w => !before.Contains(w)) ?? throw new InvalidOperationException("no window opened");
            if (prepare is not null)
            {
                await Task.Delay(500);
                await prepare(window);
            }
            return window;
        });

    private Step Progress(string name, DownloadStatus status, Action<Window>? prepare = null)
        => Dialog(name, () =>
        {
            dialogs.ShowProgress(main.Vm.Rows.First(r => r.Item.Status == status));
            return Task.CompletedTask;
        }, prepare);

    private static void Tab(Window w, int index)
        => (All<TabView>(w.Content).FirstOrDefault() ?? throw new InvalidOperationException("the tabs were not found")).SelectedIndex = index;

    private Step MenuStep(string title)
    {
        IExpandCollapseProvider? menu = null;
        return new Step($"{title} menu", async () =>
        {
            main.ShowAndActivate();
            await Task.Delay(300);
            var item = Find<MenuBar>(main.Content, "Menu")?.Items.FirstOrDefault(i => i.Title == title);
            if (item is not null) menu = FrameworkElementAutomationPeer.CreatePeerForElement(item)?.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider;
            if (menu is null) throw new InvalidOperationException("the menu was not found");
            menu.Expand();
            return main;
        }, () => menu?.Collapse(), FromScreen: true);
    }

    private Step FlyoutStep(string name, Func<FrameworkElement?> owner, Point at)
    {
        MenuFlyout? menu = null;
        return new Step(name, async () =>
        {
            main.ShowAndActivate();
            await Task.Delay(300);
            if (owner() is not { ContextFlyout: MenuFlyout found } element) throw new InvalidOperationException("the menu was not found");
            menu = found;
            menu.ShowAt(element, at);
            return main;
        }, () => menu?.Hide(), FromScreen: true);
    }

    // ------------------------------------------------------------------ looking inside

    private static IEnumerable<T> All<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) yield break;
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit) yield return hit;
            foreach (var inner in All<T>(child)) yield return inner;
        }
    }

    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement => All<T>(root).FirstOrDefault(e => e.Name == name);

    private static void Inspect(Window window, List<string> problems, List<string> notes)
    {
        if (window.Content is not Panel root) { problems.Add("the window has no content"); return; }
        if (window is DialogWindow && root.Children.OfType<ScrollViewer>().FirstOrDefault() is { } all && (all.ScrollableHeight > 1 || all.ScrollableWidth > 1))
            problems.Add("it does not fit on the screen, so it scrolls");
        var boxes = new List<LayoutBox>();
        Walk(root, null, false);
        problems.AddRange(LayoutRules.Check(boxes, root.ActualWidth, root.ActualHeight).Take(12));

        void Walk(DependencyObject e, Rect? clip, bool inRow)
        {
            if (e is UIElement u && (u.Visibility != Visibility.Visible || u.Opacity < 0.05)) return;
            if (e is IconElement or ScrollBar) return;
            if (e is FrameworkElement f)
            {
                if (f.ActualWidth <= 0 || f.ActualHeight <= 0) return;
                bool text = f is TextBlock;
                if (text || f is ScrollViewer or ButtonBase or TextBox or PasswordBox or NumberBox or ComboBox)
                {
                    var r = f.TransformToVisual(root).TransformBounds(new Rect(0, 0, f.ActualWidth, f.ActualHeight));
                    if (clip is { } c)
                    {
                        // Only the part that shows: the rest is scrolled out of sight.
                        double x = Math.Max(r.X, c.X), y = Math.Max(r.Y, c.Y);
                        double w = Math.Min(r.X + r.Width, c.X + c.Width) - x, h = Math.Min(r.Y + r.Height, c.Y + c.Height) - y;
                        if (w <= 0 || h <= 0) return;
                        r = new Rect(x, y, w, h);
                    }
                    if (f is ScrollViewer) clip = r;
                    else
                    {
                        boxes.Add(new LayoutBox(Describe(f), r.X, r.Y, r.Width, r.Height, text, clip is not null));
                        if (f is TextBlock { IsTextTrimmed: true } t && !inRow) notes.Add($"note: shortened with \"...\": {Short(t.Text)}");
                        return;
                    }
                }
                if (f is ListViewItem) inRow = true;
            }
            for (int i = 0, n = VisualTreeHelper.GetChildrenCount(e); i < n; i++) Walk(VisualTreeHelper.GetChild(e, i), clip, inRow);
        }
    }

    private static string Describe(FrameworkElement e)
    {
        var label = e switch
        {
            TextBlock t => t.Text,
            TextBox t => t.Header as string ?? (t.PlaceholderText.Length > 0 ? t.PlaceholderText : t.Text),
            PasswordBox p => p.Header as string ?? p.PlaceholderText,
            NumberBox n => n.Header as string ?? n.Text,
            ComboBox c => c.Header as string ?? c.SelectedItem?.ToString() ?? "",
            ContentControl c => c.Content as string ?? All<TextBlock>(c).FirstOrDefault()?.Text ?? "",
            _ => "",
        };
        if (label.Length == 0) label = e.Name;
        return $"{(e is TextBlock ? "text" : e.GetType().Name)} \"{Short(label)}\"";
    }

    private static string Short(string s) => s.Length > 50 ? s[..47] + "..." : s;
}
