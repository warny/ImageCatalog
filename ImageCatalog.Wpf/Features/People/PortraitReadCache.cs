using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Retains the existing portrait cache contract for occurrence consumers.</summary>
internal sealed class PortraitReadCache<T>(long capacity, Func<Guid, CancellationToken, Task<T?>> read, Func<T, long> weight)
    : SharedPeopleImageCache<Guid, T>(capacity, read, weight) where T : class;

/// <summary>Shares requests for an image version until the final consumer leaves.</summary>
internal class SharedPeopleImageCache<TKey, T>(long capacity, Func<TKey, CancellationToken, Task<T?>> read, Func<T, long> weight,
    int? concurrency = 2)
    : IDisposable where TKey : notnull where T : class
{
    /// <summary>Owns one portrait generation, its active consumers and cancellation.</summary>
    private sealed class Request(TKey id)
    {
        internal TKey Id { get; } = id;
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource<T?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Consumers { get; set; }
        internal bool Finished { get; set; }
    }

    private readonly BoundedLruCache<TKey, T> cache = new(capacity);
    private readonly Dictionary<TKey, Request> pending = [];
    private readonly object gate = new();
    private readonly SemaphoreSlim? readers = concurrency is { } limit ? new(limit) : null;
    private bool closed;

    /// <summary>Reports the decoded payload size retained by the LRU.</summary>
    internal long EstimatedBytes => cache.EstimatedBytes;

    /// <summary>Joins the current generation or starts a new one.</summary>
    internal Task<T?> ReadAsync(TKey id, CancellationToken token)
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
    internal void Invalidate(TKey id) => InvalidateWhere(candidate => EqualityComparer<TKey>.Default.Equals(candidate, id));

    /// <summary>Retires compatible keys without cancelling unrelated consumers.</summary>
    internal void InvalidateWhere(Predicate<TKey> predicate)
    {
        lock (gate)
        {
            cache.RemoveWhere(predicate);
            foreach (var request in pending.Values.Where(item => predicate(item.Id)).ToArray()) Retire(request);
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
            if (readers is not null) await readers.WaitAsync(token).ConfigureAwait(false);
            T? value;
            try
            {
                token.ThrowIfCancellationRequested();
                value = await read(request.Id, token).ConfigureAwait(false);
            }
            finally { readers?.Release(); }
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
