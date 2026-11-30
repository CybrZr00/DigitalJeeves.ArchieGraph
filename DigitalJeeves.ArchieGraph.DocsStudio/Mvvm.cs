using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace DigitalJeeves.ArchieGraph.DocsStudio;

/// <summary>Change notification for view models.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raises <see cref="PropertyChanged"/>.</summary>
    protected void Raise([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>Stores a new value and says so; returns whether it changed.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }
}

/// <summary>A command backed by an asynchronous action. Failures go to <paramref name="failed"/>.</summary>
public sealed class Command(Func<object?, Task> run, Action<Exception> failed, Func<bool>? allowed = null) : ICommand
{
    /// <inheritdoc />
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    /// <inheritdoc />
    public bool CanExecute(object? parameter) => allowed?.Invoke() ?? true;

    /// <inheritdoc />
    public async void Execute(object? parameter)
    {
        try
        {
            await run(parameter);
        }
        catch (Exception exception)
        {
            // An exception escaping an async void handler would end the application.
            failed(exception);
        }
        finally
        {
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
