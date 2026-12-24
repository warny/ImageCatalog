namespace ImageCatalog.Core;

/// <summary>Serializes state mutations and their snapshots. Only small text records are retained.</summary>
internal sealed class PipelineCheckpoint(RunState state, StateStore store) : IDisposable
{
    private readonly SemaphoreSlim gate = new(1);

    /// <summary>Gets the shared state. Parallel stages must use the guarded methods of this class.</summary>
    public RunState State => state;

    /// <summary>Reads a photograph while no snapshot is being serialized.</summary>
    public async Task<CachedPhoto?> FindAsync(string path, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { return state.Photos.GetValueOrDefault(path); }
        finally { gate.Release(); }
    }

    /// <summary>Stores a photograph's result and persists the whole state.</summary>
    public async Task SavePhotoAsync(string path, CachedPhoto value, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            state.Photos[path] = value;
            await store.SaveAsync(state, token);
        }
        finally { gate.Release(); }
    }

    /// <summary>Persists the state from a sequential stage.</summary>
    public Task SaveAsync(CancellationToken token) => store.SaveAsync(state, token);

    /// <summary>Persists the return to incomplete status before new work starts.</summary>
    public async Task BeginWorkAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (state.Lifecycle is not (RunLifecycle.Finalized or RunLifecycle.Interrupted)) return;
            state.Lifecycle = RunLifecycle.Incomplete;
            await store.SaveAsync(state, token);
        }
        finally { gate.Release(); }
    }

    /// <summary>Copies the storage counters into the campaign report.</summary>
    public void CopyMetrics(ReferenceReport report)
    {
        report.SerializedBytes = report.WrittenBytes = store.Bytes;
        report.MaxBytes = store.MaxBytes;
        report.SerializationMs = store.SerializationMs;
        report.WriteMs = store.WriteMs;
        report.LockMs = store.LockMs;
        report.Checkpoints = store.Saves;
        report.CheckpointMs = store.SaveMilliseconds;
    }

    /// <summary>Releases the state gate.</summary>
    public void Dispose() => gate.Dispose();
}
