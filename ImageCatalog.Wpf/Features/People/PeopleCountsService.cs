namespace ImageCatalog.Wpf.Features.People;

/// <summary>Keeps the last valid global counters for one catalog independently of gallery queries.</summary>
internal sealed class PeopleCountsService<T>(Func<T> query) where T : struct
{
    private bool dirty = true;
    private bool loading;
    internal T? Last { get; private set; }

    /// <summary>Marks global counters stale without starting a query.</summary>
    internal void Invalidate() => dirty = true;

    /// <summary>Coalesces invalidations while a query is active and publishes only valid results.</summary>
    internal async Task RefreshAsync(Action<T?, bool> publish, CancellationToken token)
    {
        if (loading || !dirty || token.IsCancellationRequested) return;
        loading = true;
        try
        {
            publish(Last, true);
            while (dirty && !token.IsCancellationRequested)
            {
                dirty = false;
                T result = await Task.Run(query, token);
                if (!token.IsCancellationRequested && !dirty) Last = result;
            }
        }
        catch
        {
            dirty = true;
            throw;
        }
        finally
        {
            loading = false;
            if (!token.IsCancellationRequested) publish(Last, false);
        }
    }
}
