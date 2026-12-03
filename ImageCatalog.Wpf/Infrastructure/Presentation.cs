using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Infrastructure;

/// <summary>Provides change notifications for presentation properties.</summary>
public abstract class Observable
{
    /// <summary>Raises property notifications for binding clients.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Notifies binding clients that a property changed.</summary>
    protected void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));
}

/// <summary>Provides observable properties to WPF bindings.</summary>
public abstract class ViewModel : Observable, INotifyPropertyChanged;

/// <summary>Exposes a synchronous or asynchronous action to WPF.</summary>
public sealed class Command(Func<Task> action, Func<bool>? available = null) : ICommand
{
    /// <summary>Wraps a synchronous action.</summary>
    public Command(Action action, Func<bool>? available = null) : this(() =>
    {
        action();
        return Task.CompletedTask;
    }, available) { }

    public event EventHandler? CanExecuteChanged;
    /// <summary>Evaluates current command availability.</summary>
    public bool CanExecute(object? parameter) => available?.Invoke() ?? true;
    /// <summary>Invokes the action if it is available.</summary>
    public async void Execute(object? parameter)
    {
        if (CanExecute(parameter)) await action();
    }
    /// <summary>Requests a refresh of command availability.</summary>
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
