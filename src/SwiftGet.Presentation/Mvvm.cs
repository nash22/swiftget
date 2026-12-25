using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace SwiftGet.Presentation;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name!);
        return true;
    }

    /// <summary>
    /// For number boxes: rounds and limits the value. An emptied box (NaN) keeps the old value, and a box showing something
    /// else than what is kept is told to show it again.
    /// </summary>
    protected void SetNumber(ref double field, double value, double min, double max, int digits = 0, [CallerMemberName] string? name = null)
    {
        double wanted = double.IsNaN(value) ? field : Math.Clamp(Math.Round(value, digits), min, max);
        if (!Set(ref field, wanted, name) && !wanted.Equals(value)) Raise(name!);
    }

    protected void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>A command bound to toolbar buttons and menu items. Call <see cref="Refresh"/> when CanExecute may have changed.</summary>
public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter) { if (CanExecute(parameter)) execute(); }
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

/// <summary>Like <see cref="RelayCommand"/> for async work; it cannot run twice at once.</summary>
public sealed class AsyncCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onError = null) : ICommand
{
    private bool _running;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !_running && (canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter) => await ExecuteAsync();

    public async Task ExecuteAsync()
    {
        if (!CanExecute(null)) return;
        _running = true;
        Refresh();
        try { await execute(); }
        catch (Exception e) when (onError is not null) { onError(e); }
        finally { _running = false; Refresh(); }
    }

    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
