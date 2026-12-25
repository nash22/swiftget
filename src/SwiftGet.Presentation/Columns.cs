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

    private bool _visible = true;
    public bool Visible { get => _visible; set => Set(ref _visible, value); }
    /// <summary>The width it takes in the list: 0 while hidden.</summary>
    public double ShownWidth => Visible ? Width : 0;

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

    private readonly List<ListColumn> _order;
    /// <summary>The columns from left to right (hidden ones too). <see cref="Columns"/> keeps the order of the cells in a row.</summary>
    public IReadOnlyList<ListColumn> InOrder => _order;

    /// <summary>A width, the order, or what is shown changed.</summary>
    public event Action? WidthsChanged;

    public ColumnLayout()
    {
        _order = Columns.ToList();
        foreach (var c in Columns)
            c.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(ListColumn.Width) or nameof(ListColumn.Visible)) WidthsChanged?.Invoke(); };
    }

    public double TotalWidth => Columns.Sum(c => c.ShownWidth);

    /// <summary>The file name always stays: a list without it is of no use.</summary>
    public static bool CanHide(ListColumn c) => c.Key != Name;

    /// <summary>Moves a column past its visible neighbour: -1 = left, 1 = right.</summary>
    public void Move(ListColumn column, int direction)
    {
        int from = _order.IndexOf(column), to = from + direction;
        while (to >= 0 && to < _order.Count && !_order[to].Visible) to += direction;
        if (to < 0 || to >= _order.Count) return;
        _order.RemoveAt(from);
        _order.Insert(to, column);
        WidthsChanged?.Invoke();
    }

    public void Reset()
    {
        _order.Clear();
        _order.AddRange(Columns);
        foreach (var c in Columns) { c.Visible = true; c.Width = c.DefaultWidth; }
        WidthsChanged?.Invoke();
    }

    public void LoadArrangement(IReadOnlyList<string> order, IReadOnlyCollection<string> hidden)
    {
        var sorted = _order.OrderBy(c => order.ToList().IndexOf(c.Key) is var i and >= 0 ? i : int.MaxValue).ToList();
        _order.Clear();
        _order.AddRange(sorted);
        foreach (var c in Columns) c.Visible = !CanHide(c) || !hidden.Contains(c.Key);
    }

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
