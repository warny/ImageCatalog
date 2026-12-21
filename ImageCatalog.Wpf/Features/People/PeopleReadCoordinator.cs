namespace ImageCatalog.Wpf.Features.People;

/// <summary>Owns the cancellable generation of one people projection independently of the view.</summary>
internal sealed class PeopleReadCoordinator : IDisposable
{
    private CancellationTokenSource? active;
    private long requested;
    private long published = -1;
    private long activeNavigation;

    internal long NavigationGeneration => requested;
    internal bool IsReading => active is not null;
    internal bool SelectionIsCurrent => requested == published;

    /// <summary>Invalidates all selection-dependent commands before starting a new navigation.</summary>
    internal void Navigate()
    {
        requested++;
        Cancel();
    }

    /// <summary>Marks selection as editable after publishing every collection in the active query.</summary>
    internal void Publish(CancellationTokenSource request)
    {
        if (IsCurrent(request)) published = activeNavigation;
    }

    /// <summary>Supersedes any pending query and binds the next request to its session token.</summary>
    internal CancellationTokenSource Begin(CancellationToken session)
    {
        Cancel();
        activeNavigation = requested;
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
