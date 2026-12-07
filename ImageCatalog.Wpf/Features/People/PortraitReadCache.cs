using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shares each portrait generation until the final consumer leaves.</summary>
internal sealed class PortraitReadCache<T>(long capacity, Func<Guid, CancellationToken, Task<T?>> read, Func<T, long> weight)
    : IDisposable where T : class
{
    /// <summary>Owns one portrait generation, its active consumers and cancellation.</summary>
    private sealed class Request(Guid id)
    {
        internal Guid Id { get; } = id;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource<T?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Consumers { get; set; }
        internal bool Finished { get; set; }
    }

    private readonly BoundedLruCache<Guid, T> cache = new(capacity);
    private readonly Dictionary<Guid, Request> pending = [];
    private readonly object gate = new();
    private readonly SemaphoreSlim readers = new(2);
    private bool closed;

    /// <summary>Reports the decoded payload size retained by the LRU.</summary>
    internal long EstimatedBytes => cache.EstimatedBytes;

    /// <summary>Joins the current generation or starts a new one.</summary>
    internal Task<T?> ReadAsync(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Request request;
        bool start;
        lock (gate)
        {
            if (closed) return Task.FromResult<T?>(null);
            if (cache.TryGet(id, out var cached)) return Task.FromResult<T?>(cached);
            start = !pending.TryGetValue(id, out var existing);
            request = existing ?? new(id);
            if (start) pending.Add(id, request);
            request.Consumers++;
        }
        var result = ConsumeAsync(request, token);
        if (start) _ = FillAsync(request);
        return result;
    }

    /// <summary>Detaches the consumer even when its own cancellation wins.</summary>
    private async Task<T?> ConsumeAsync(Request request, CancellationToken token)
    {
        try { return await request.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            lock (gate)
                if (--request.Consumers == 0 && pending.GetValueOrDefault(request.Id) == request)
                    Retire(request);
        }
    }

    /// <summary>Evicts a portrait and retires the pending generation.</summary>
    internal void Invalidate(Guid id)
    {
        lock (gate)
        {
            cache.RemoveWhere(candidate => candidate == id);
            if (pending.TryGetValue(id, out var request)) Retire(request);
        }
    }

    /// <summary>Removes the generation before signaling its worker and consumers.</summary>
    private void Retire(Request request)
    {
        pending.Remove(request.Id);
        request.Completion.TrySetResult(null);
        if (!request.Finished) request.Cancellation.Cancel();
    }

    /// <summary>Publishes only the generation still registered for this portrait.</summary>
    private async Task FillAsync(Request request)
    {
        try
        {
            CancellationToken token = request.Cancellation.Token;
            await readers.WaitAsync(token).ConfigureAwait(false);
            T? value;
            try
            {
                token.ThrowIfCancellationRequested();
                value = await read(request.Id, token).ConfigureAwait(false);
            }
            finally { readers.Release(); }
            lock (gate)
            {
                if (pending.GetValueOrDefault(request.Id) != request) return;
                if (value is not null) cache.Add(request.Id, value, weight(value));
                pending.Remove(request.Id);
                request.Completion.TrySetResult(value);
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (pending.GetValueOrDefault(request.Id) == request) pending.Remove(request.Id);
                if (request.Completion.TrySetException(ex)) _ = request.Completion.Task.Exception;
            }
        }
        finally
        {
            lock (gate)
            {
                request.Finished = true;
                request.Cancellation.Dispose();
            }
        }
    }

    /// <summary>Retires all generations and releases the retained pixels.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            foreach (var request in pending.Values.ToArray()) Retire(request);
            cache.RemoveWhere(_ => true);
        }
    }
}
