using SwiftGet.Core.Engine;

namespace SwiftGet.Presentation;

/// <summary>"Add batch download": an address with a * and the numbers or letters that go there.</summary>
public sealed class BatchViewModel : ObservableObject
{
    private string _address = "", _fromLetter = "a", _toLetter = "z", _error = "", _first = "", _second = "", _last = "", _countText = "";
    private double _from = 1, _to = 100, _width = 1;
    private bool _useLetters;

    /// <param name="url">An address to start from; its last number becomes the *.</param>
    public BatchViewModel(string? url = null)
    {
        if (url is not null)
        {
            if (url.Contains('*')) _address = url;
            else if (BatchPattern.Suggest(url) is { } s)
            {
                (_address, _from, _width) = (s.Pattern, s.Number, s.Width);
                _to = s.Number + 99;
            }
            else _address = url;
        }
        Update();
    }

    public string Address { get => _address; set { if (Set(ref _address, value.Trim())) Update(); } }
    public bool UseLetters { get => _useLetters; set { if (Set(ref _useLetters, value)) { Raise(nameof(UseNumbers)); Update(); } } }
    public bool UseNumbers { get => !_useLetters; set => UseLetters = !value; }
    public double From { get => _from; set { SetNumber(ref _from, value, 0, 999_999_999); Update(); } }
    public double To { get => _to; set { SetNumber(ref _to, value, 0, 999_999_999); Update(); } }
    /// <summary>The least number of digits: 3 turns 1 into 001.</summary>
    public double Width { get => _width; set { SetNumber(ref _width, value, 1, 9); Update(); } }
    public string FromLetter { get => _fromLetter; set { if (Set(ref _fromLetter, value.Trim())) Update(); } }
    public string ToLetter { get => _toLetter; set { if (Set(ref _toLetter, value.Trim())) Update(); } }

    public string First { get => _first; private set => Set(ref _first, value); }
    public string Second { get => _second; private set => Set(ref _second, value); }
    public string Last { get => _last; private set => Set(ref _last, value); }
    public string CountText { get => _countText; private set => Set(ref _countText, value); }
    /// <summary>Why there are no files yet; empty when OK can be pressed.</summary>
    public string Error { get => _error; private set { if (Set(ref _error, value)) { Raise(nameof(CanAdd)); Raise(nameof(HasError)); } } }
    public bool HasError => Error.Length > 0;
    public bool CanAdd => Error.Length == 0;

    public IReadOnlyList<string> Links()
    {
        if (!UseLetters) return BatchPattern.Numbers(Address, (long)From, (long)To, (int)Width);
        if (FromLetter.Length != 1 || ToLetter.Length != 1) throw new FormatException("Enter one letter in each box.");
        return BatchPattern.Letters(Address, FromLetter[0], ToLetter[0]);
    }

    private void Update()
    {
        try
        {
            var all = Links();
            (First, Second, Last) = (all[0], all.Count > 1 ? all[1] : "", all.Count > 2 ? all[^1] : "");
            CountText = all.Count == 1 ? "1 file" : $"{all.Count} files";
            Error = "";
        }
        catch (FormatException e)
        {
            (First, Second, Last, CountText) = ("", "", "", "");
            Error = e.Message;
        }
    }
}
