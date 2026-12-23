namespace SwiftGet.Presentation;

public enum CellAlign { Left, Center, Right }

/// <summary>One column of the download list. Its width is shared by the header and every row.</summary>
public sealed class ListColumn(string key, string header, double width, CellAlign align, double minWidth = 24) : ObservableObject
{
    private double _width = width;

    public string Key { get; } = key;
    public string Header { get; } = header;
    public CellAlign Align { get; } = align;
    public double MinWidth { get; } = minWidth;
    public double DefaultWidth { get; } = width;

    public double Width
    {
        get => _width;
        set => Set(ref _width, Math.Max(MinWidth, Math.Round(value)));
    }

    private string _sortGlyph = "";
    /// <summary>"▲", "▼" or "" — shown in the header of the sorted column.</summary>
    public string SortGlyph { get => _sortGlyph; set => Set(ref _sortGlyph, value); }
}

/// <summary>The classic columns, in order. Their widths are remembered in the settings.</summary>
public sealed class ColumnLayout
{
    public const string Name = "name", Queue = "q", Size = "size", Status = "status", TimeLeft = "timeleft",
        Rate = "rate", LastTry = "lasttry", Description = "description";

    public IReadOnlyList<ListColumn> Columns { get; } =
    [
        new(Name, "File Name", 290, CellAlign.Left, 80),
        new(Queue, "Q", 28, CellAlign.Center, 24),
        new(Size, "Size", 90, CellAlign.Right),
        new(Status, "Status", 110, CellAlign.Left),
        new(TimeLeft, "Time left", 90, CellAlign.Left),
        new(Rate, "Transfer rate", 100, CellAlign.Left),
        new(LastTry, "Last Try Date", 110, CellAlign.Left),
        new(Description, "Description", 220, CellAlign.Left),
    ];

    public ListColumn this[string key] => Columns.First(c => c.Key == key);

    public event Action? WidthsChanged;

    public ColumnLayout()
    {
        foreach (var c in Columns)
            c.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ListColumn.Width)) WidthsChanged?.Invoke(); };
    }

    public double TotalWidth => Columns.Sum(c => c.Width);

    public void Load(IReadOnlyDictionary<string, double> widths)
    {
        foreach (var c in Columns)
            if (widths.TryGetValue(c.Key, out var w) && w > 0 && w < 2000) c.Width = w;
    }

    public void SaveTo(IDictionary<string, double> widths)
    {
        foreach (var c in Columns) widths[c.Key] = c.Width;
    }
}
