using System.Diagnostics;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Infrastructure;

/// <summary>Provides change notifications for presentation properties.</summary>
public abstract class ViewModel : INotifyPropertyChanged
{
    /// <summary>Raises property notifications for binding clients.</summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Notifies binding clients that a property changed.</summary>
    protected void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));
}

/// <summary>Presents unexpected UI operation failures.</summary>
public interface IErrorPresenter
{
    /// <summary>Informs the user about a failed operation.</summary>
    void Show(Exception error);
}

/// <summary>Provides one error boundary for synchronous and asynchronous UI entry points.</summary>
public static class UiTasks
{
    /// <summary>Starts an operation whose failure is observed at this boundary.</summary>
    public static void Start(Func<Task> action, IErrorPresenter? errors) => _ = RunAsync(action, errors);

    /// <summary>Waits for the operation and logs and presents any unexpected failure.</summary>
    public static async Task RunAsync(Func<Task> action, IErrorPresenter? errors, CancellationToken token = default)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            await action();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Trace.TraceError(ex.ToString());
            FailureHistory.Shared.Report(ex, "Commande WPF");
            try { errors?.Show(ex); }
            catch (Exception presenterError) { Trace.TraceError(presenterError.ToString()); }
        }
    }
}

/// <summary>Exposes a synchronous or asynchronous action to WPF.</summary>
public sealed class Command(Func<CancellationToken, Task> action, Func<bool>? available = null,
    IErrorPresenter? errors = null, bool allowConcurrent = false) : ICommand
{
    private int executions;

    /// <summary>Wraps an asynchronous action that manages its own cancellation.</summary>
    public Command(Func<Task> action, Func<bool>? available = null, IErrorPresenter? errors = null,
        bool allowConcurrent = false) : this(_ => action(), available, errors, allowConcurrent) { }

    /// <summary>Wraps a synchronous action.</summary>
    public Command(Action action, Func<bool>? available = null, IErrorPresenter? errors = null) : this(_ =>
    {
        action();
        return Task.CompletedTask;
    }, available, errors) { }

    public event EventHandler? CanExecuteChanged;
    /// <summary>Evaluates current command availability on the UI thread.</summary>
    public bool CanExecute(object? parameter) => (allowConcurrent || executions == 0) && (available?.Invoke() ?? true);

    /// <summary>Adapts WPF invocation to the observed task entry point.</summary>
    public void Execute(object? parameter) => _ = ExecuteAsync();

    /// <summary>Runs the command, refreshing availability before and after the operation.</summary>
    public Task ExecuteAsync(CancellationToken token = default) => UiTasks.RunAsync(async () =>
    {
        if (!CanExecute(null)) return;
        executions++;
        try
        {
            Refresh();
            await action(token);
        }
        finally
        {
            executions--;
            Refresh();
        }
    }, errors, token);

    /// <summary>Requests a refresh of command availability.</summary>
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
