namespace ImageCatalog.FaceRecognition;

/// <summary>Serializes startup and shutdown without exposing an engine's native resource.</summary>
public abstract class LocalFaceProvider(ProviderDescriptor descriptor) : ILocalFaceProvider
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly object stateLock = new();
    private IDisposable? resource;
    private Task? shutdown;
    private enum Lifetime { Idle, Ready, Closed }
    private Lifetime lifetime;
    private ProviderStatus diagnostic = ProviderStatus.NotInitialized;
    private Exception? abandonedReleaseFailure;

    public ProviderDescriptor Descriptor { get; } = descriptor ?? throw new ArgumentNullException(nameof(descriptor));

    public ProviderStatus Status
    {
        get { lock (stateLock) return lifetime switch { Lifetime.Closed => ProviderStatus.Closed, Lifetime.Ready => ProviderStatus.Ready, _ => diagnostic }; }
    }

    /// <summary>Loads once on success and allows retry after a diagnostic or cancellation.</summary>
    public async Task<ProviderStatus> InitializeAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Status;
            if (current is ProviderStatus.Ready or ProviderStatus.Closed) return current;
            var loaded = await LoadAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ValidateLoad(loaded);
                lock (stateLock)
                {
                    if (lifetime == Lifetime.Closed) return ProviderStatus.Closed;
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = loaded.Status;
                    if (loaded.Resource is { } opened)
                    {
                        resource = opened;
                        lifetime = Lifetime.Ready;
                        loaded = default;
                    } else {
                        diagnostic = result;
                    }
                    return result;
                }
            }
            finally
            {
                if (loaded.Resource is { } unpublished) ReleaseUnpublished(unpublished);
            }
        }
        finally { gate.Release(); }
    }

    /// <summary>Opens a verified resource without publishing it, transferring ownership on success.</summary>
    protected abstract Task<ProviderLoad> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Accepts only explicit load outcomes and an owned resource on success.</summary>
    private static void ValidateLoad(ProviderLoad load)
    {
        bool valid = load.Status switch
        {
            ProviderStatus.Ready => load.Resource is not null,
            ProviderStatus.NotConfigured or ProviderStatus.InvalidPath or ProviderStatus.Missing or
                ProviderStatus.AccessDenied or ProviderStatus.WrongSize or ProviderStatus.Truncated or
                ProviderStatus.Changed or ProviderStatus.WrongHash or ProviderStatus.ReadError or
                ProviderStatus.IncompatibleModel or ProviderStatus.NativeUnavailable => load.Resource is null,
            _ => false
        };
        if (!valid) throw new InvalidOperationException("Inconsistent provider load result.");
    }

    /// <summary>Releases a rejected startup result and shares its cleanup failure with a concurrent shutdown.</summary>
    private void ReleaseUnpublished(IDisposable unpublished)
    {
        try { unpublished.Dispose(); }
        catch (Exception ex)
        {
            lock (stateLock)
                if (lifetime == Lifetime.Closed) abandonedReleaseFailure = ex;
            throw;
        }
    }

    /// <summary>Stops publication immediately and starts exactly one shutdown outside the state lock.</summary>
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        lock (stateLock)
        {
            if (shutdown is not null) return new(shutdown);
            lifetime = Lifetime.Closed;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            shutdown = completion.Task;
        }
        _ = CloseAsync(completion);
        return new(completion.Task);
    }

    /// <summary>Waits for initialization and completes the shared shutdown with any cleanup failure.</summary>
    private async Task CloseAsync(TaskCompletionSource completion)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var owned = resource;
            resource = null;
            owned?.Dispose();
            if (abandonedReleaseFailure is { } error)
                completion.SetException(error);
            else
                completion.SetResult();
        }
        catch (Exception ex) { completion.SetException(ex); }
        finally { gate.Release(); }
    }
}
