namespace ImageCatalog.Wpf.Features.People;

/// <summary>Owns the cancellable generation of one people projection independently of the view.</summary>
internal sealed class PeopleReadCoordinator : IDisposable
{
    private CancellationTokenSource? active;

    /// <summary>Supersedes any pending query and binds the next request to its session token.</summary>
    internal CancellationTokenSource Begin(CancellationToken session)
    {
        Cancel();
        return active = CancellationTokenSource.CreateLinkedTokenSource(session);
    }

    /// <summary>Accepts results only from the latest non-cancelled query.</summary>
    internal bool IsCurrent(CancellationTokenSource request) => active == request && !request.IsCancellationRequested;

    /// <summary>Removes the request before the caller can dispose it.</summary>
    internal void Finish(CancellationTokenSource request)
    {
        if (active == request) active = null;
    }

    /// <summary>Invalidates the current generation.</summary>
    internal void Cancel()
    {
        var request = active;
        active = null;
        request?.Cancel();
    }

    /// <inheritdoc />
    public void Dispose() => Cancel();
}
