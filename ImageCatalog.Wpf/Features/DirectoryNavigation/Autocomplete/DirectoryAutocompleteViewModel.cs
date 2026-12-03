using System.ComponentModel;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;

/// <summary>Owns debounced suggestions independently of the validated directory selection.</summary>
public sealed class DirectoryAutocompleteViewModel(
    IDirectorySuggestionProvider provider, TimeSpan? delay = null, IErrorPresenter? errors = null) : ViewModel, IDisposable
{
    private readonly SemaphoreSlim slots = new(2);
    private CancellationTokenSource? active;
    private long generation;
    private bool disposed;
    private DirectorySuggestion? selected;

    public IReadOnlyList<DirectorySuggestion> Suggestions { get; private set; } = [];
    public bool IsOpen => Suggestions.Count > 0;
    public bool HasPendingSearch => active is not null;
    public DirectorySuggestion? Selected { get => selected; set { if (selected == value) return; selected = value; Notify(); } }

    /// <summary>Starts a search at the presentation error boundary.</summary>
    public void Search(string text) => UiTasks.Start(() => SearchAsync(text), errors);

    /// <summary>Debounces input and discards results from canceled or superseded requests.</summary>
    public async Task SearchAsync(string text)
    {
        Close();
        if (disposed || string.IsNullOrWhiteSpace(text)) return;
        using var request = new CancellationTokenSource();
        active = request;
        long current = generation;
        var token = request.Token;
        try
        {
            await Task.Delay(delay ?? TimeSpan.FromMilliseconds(300), token);
            await slots.WaitAsync(token);
            try
            {
                var results = await provider.SuggestAsync(text, token);
                if (current == generation && !token.IsCancellationRequested) SetSuggestions(results);
            }
            finally { slots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is Win32Exception)
        {
            System.Diagnostics.Trace.TraceInformation(ex.Message);
        }
        finally
        {
            if (ReferenceEquals(active, request)) active = null;
        }
    }

    /// <summary>Moves the keyboard selection without changing the text or navigating.</summary>
    public void Move(int direction)
    {
        if (!IsOpen) return;
        int index = Selected is null ? (direction > 0 ? -1 : Suggestions.Count) :
            Array.IndexOf(Suggestions.ToArray(), Selected);
        Selected = Suggestions[int.Clamp(index + direction, 0, Suggestions.Count - 1)];
    }

    /// <summary>Cancels pending work and dismisses suggestions.</summary>
    public void Close()
    {
        generation++;
        active?.Cancel();
        active = null;
        if (IsOpen) SetSuggestions([]);
    }

    /// <summary>Prevents future searches and discards outstanding results.</summary>
    public void Dispose()
    {
        disposed = true;
        Close();
    }

    /// <summary>Publishes fresh suggestions and clears the previous keyboard selection.</summary>
    private void SetSuggestions(IReadOnlyList<DirectorySuggestion> values)
    {
        Suggestions = values;
        Selected = null;
        Notify(nameof(Suggestions));
        Notify(nameof(IsOpen));
    }
}
