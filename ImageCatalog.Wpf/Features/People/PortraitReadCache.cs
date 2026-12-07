using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Coalesces portrait reads and prevents an invalidated read from publishing its pixels.</summary>
internal sealed class PortraitReadCache<T>(long capacity, Func<Guid, CancellationToken, Task<T?>> read, Func<T, long> weight)
    where T : class
{
    private readonly BoundedLruCache<Guid, T> cache = new(capacity);
    private readonly Dictionary<Guid, TaskCompletionSource<T?>> pending = [];
    private readonly object gate = new();

    /// <summary>Shares a read until the caller's own cancellation or the current generation completes.</summary>
    internal Task<T?> ReadAsync(Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (cache.TryGet(id, out var cached)) return Task.FromResult<T?>(cached);
            if (!pending.TryGetValue(id, out var request))
            {
                request = new(TaskCreationOptions.RunContinuationsAsynchronously);
                pending.Add(id, request);
                _ = FillAsync(id, request);
            }
            return request.Task.WaitAsync(token);
        }
    }

    /// <summary>Removes the current cache generation and releases any awaiting consumers without pixels.</summary>
    internal void Invalidate(Guid id)
    {
        lock (gate)
        {
            cache.RemoveWhere(candidate => candidate == id);
            if (pending.Remove(id, out var old)) old.TrySetResult(null);
        }
    }

    /// <summary>Publishes the result only if this exact request still owns the cache entry.</summary>
    private async Task FillAsync(Guid id, TaskCompletionSource<T?> request)
    {
        try
        {
            var value = await read(id, CancellationToken.None).ConfigureAwait(false);
            lock (gate)
            {
                if (pending.GetValueOrDefault(id) != request) return;
                pending.Remove(id);
                if (value is not null) cache.Add(id, value, weight(value));
                request.TrySetResult(value);
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (pending.GetValueOrDefault(id) == request) pending.Remove(id);
                if (request.TrySetException(ex)) _ = request.Task.Exception;
            }
        }
    }
}
