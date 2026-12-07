namespace ImageCatalog.FaceRecognition;

/// <summary>Serializes startup and shutdown without exposing an engine's native resource.</summary>
public abstract class LocalFaceProvider(ProviderDescriptor descriptor) : ILocalFaceProvider
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly object stateLock = new();
    private IDisposable? resource;
    private Task? shutdown;
    private bool closing;
    private ProviderStatus status = ProviderStatus.NotInitialized;

    public ProviderDescriptor Descriptor { get; } = descriptor;

    public ProviderStatus Status
    {
        get { lock (stateLock) return closing ? ProviderStatus.Closed : status; }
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
                lock (stateLock)
                {
                    if (closing) return ProviderStatus.Closed;
                    cancellationToken.ThrowIfCancellationRequested();
                    if ((loaded.Status == ProviderStatus.Ready) != (loaded.Resource is not null))
                        throw new InvalidOperationException("Inconsistent provider load result.");
                    status = loaded.Status;
                    resource = loaded.Resource;
                    loaded = default;
                    return status;
                }
            }
            finally { loaded.Resource?.Dispose(); }
        }
        finally { gate.Release(); }
    }

    /// <summary>Opens a verified resource without publishing it, transferring ownership on success.</summary>
    protected abstract Task<ProviderLoad> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Stops publication immediately and waits for any ongoing native startup.</summary>
    public ValueTask DisposeAsync()
    {
        lock (stateLock)
        {
            closing = true;
            return new(shutdown ??= CloseAsync());
        }
    }

    /// <summary>Releases native resources after the last initialization leaves the gate.</summary>
    private async Task CloseAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            resource?.Dispose();
            resource = null;
        }
        finally { gate.Release(); }
    }
}
