using System.Collections.ObjectModel;
using SwiftGet.Core.Models;

namespace SwiftGet.Presentation;

public enum NodeKind { All, Category, Unfinished, Finished, QueuesRoot, Queue }

/// <summary>A node of the Categories tree on the left. Selecting it filters the list.</summary>
public sealed class CategoryNodeViewModel : ObservableObject
{
    private readonly Func<DownloadItem, bool> _filter;
    private bool _isExpanded;
    private string _name;

    public CategoryNodeViewModel(string key, string name, NodeKind kind, Func<DownloadItem, bool> filter,
        string glyph = Glyphs.Folder, string color = "#E8B23A", string? queueId = null)
    {
        Key = key;
        _name = name;
        Kind = kind;
        _filter = filter;
        Glyph = glyph;
        Color = color;
        QueueId = queueId;
    }

    public string Key { get; }
    public string Name { get => _name; set => Set(ref _name, value); }
    public NodeKind Kind { get; }
    public string Glyph { get; }
    public string Color { get; }
    public string? QueueId { get; }
    public ObservableCollection<CategoryNodeViewModel> Children { get; } = new();
    public bool IsExpanded { get => _isExpanded; set => Set(ref _isExpanded, value); }

    public bool Matches(DownloadItem item) => _filter(item);

    public IEnumerable<CategoryNodeViewModel> SelfAndDescendants()
    {
        yield return this;
        foreach (var c in Children)
            foreach (var d in c.SelfAndDescendants())
                yield return d;
    }

    public override string ToString() => Name;

    /// <summary>All Downloads, Unfinished and Finished each with the file-type folders, then the queues.</summary>
    public static List<CategoryNodeViewModel> BuildTree(IEnumerable<DownloadQueue> queues)
    {
        var all = new CategoryNodeViewModel("all", "All Downloads", NodeKind.All, _ => true) { IsExpanded = true };
        var unfinished = new CategoryNodeViewModel("unfinished", "Unfinished", NodeKind.Unfinished, i => !i.IsFinished,
            Glyphs.Folder, "#4A90D9");
        var finished = new CategoryNodeViewModel("finished", "Finished", NodeKind.Finished, i => i.IsFinished,
            Glyphs.Folder, "#3FA34D");
        foreach (var cat in Categories.All)
        {
            var c = cat;
            all.Children.Add(new("all/" + c, c, NodeKind.Category, i => i.Category == c));
            unfinished.Children.Add(new("unfinished/" + c, c, NodeKind.Category, i => !i.IsFinished && i.Category == c));
            finished.Children.Add(new("finished/" + c, c, NodeKind.Category, i => i.IsFinished && i.Category == c));
        }
        var torrents = new CategoryNodeViewModel("torrents", "Torrents", NodeKind.Category, i => i.Kind == DownloadKind.Torrent,
            Glyphs.Torrent, "#7B4FC9");
        var videos = new CategoryNodeViewModel("videos", "Videos", NodeKind.Category, i => i.Kind == DownloadKind.Video,
            Glyphs.Video, "#C239B3");
        var queuesRoot = new CategoryNodeViewModel("queues", "Queues", NodeKind.QueuesRoot, i => !i.IsFinished) { IsExpanded = true };
        foreach (var q in queues) queuesRoot.Children.Add(ForQueue(q));
        return [all, unfinished, finished, torrents, videos, queuesRoot];
    }

    public static CategoryNodeViewModel ForQueue(DownloadQueue q)
    {
        var id = q.Id;
        return new("queue/" + id, q.Name, NodeKind.Queue, i => i.QueueId == id && !i.IsFinished, Glyphs.Folder, "#E8B23A", id);
    }
}
