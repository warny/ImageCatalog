using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;

/// <summary>Shares visible requests and separates waiters for cache reads from original decodes.</summary>
public sealed class ProgressiveThumbnailService<T>(
    IThumbnailProvider<T> windows, IThumbnailProvider<T> original, long capacity = 64L * 1024 * 1024,
    Func<string, SourceStamp>? readStamp = null) : IThumbnailLoader<T> where T : class
{
    private readonly BoundedLruCache<string, ThumbnailResult<T>> cache = new(capacity);
    private readonly SemaphoreSlim stampSlots = new(4), nasSlots = new(2), windowsSlots = new(2), originalSlots = new(2);
    private readonly Dictionary<string, Flight> flights = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private IThumbnailProvider<T>? nas;
    private long generation;

    /// <summary>Changes the directory index and expires cached previews and outstanding publications.</summary>
    public void SetNasProvider(IThumbnailProvider<T>? provider)
    {
        IDisposable? retired;
        Flight[] previous;
        lock (gate)
        {
            retired = nas as IDisposable;
            nas = provider;
            generation++;
            cache.RemoveWhere((_, item) => item.Quality == ThumbnailQuality.Preview);
            previous = [.. flights.Values];
            flights.Clear();
        }
        foreach (var flight in previous) flight.Cancel();
        if (!ReferenceEquals(retired, provider)) retired?.Dispose();
    }

    /// <inheritdoc />
    public async Task<T> LoadAsync(string path, CancellationToken token)
    {
        ThumbnailResult<T>? last = null;
        await foreach (var result in StreamAsync(path, token).ConfigureAwait(false)) last = result;
        return last?.Pixels ?? throw new InvalidDataException("Aucune miniature disponible.");
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ThumbnailResult<T>> StreamAsync(string path, [EnumeratorCancellation] CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Flight flight;
        lock (gate)
        {
            if (!flights.TryGetValue(path, out flight!))
            {
                var provider = nas;
                var scope = generation;
                flight = new Flight(
                    ct => ReadFastAsync(path, provider, scope, ct),
                    (request, ct) => ReadOriginalAsync(request, scope, ct));
                flights.Add(path, flight);
            }
            flight.Subscribers++;
        }

        try
        {
            var fast = await flight.Fast.Value.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(path, flight)) yield break;
            if (fast.Result is { } preview) yield return preview;
            if (fast.Result?.Quality == ThumbnailQuality.Final) yield break;

            var final = await flight.Final.Value.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (IsCurrent(path, flight)) yield return final;
        }
        finally
        {
            bool last;
            lock (gate)
            {
                last = --flight.Subscribers == 0;
                if (last && flights.GetValueOrDefault(path) == flight) flights.Remove(path);
            }
            if (last) flight.Finish();
        }
    }

    /// <summary>Checks that publication still belongs to the active directory and path.</summary>
    private bool IsCurrent(string path, Flight flight)
    {
        lock (gate) return flights.GetValueOrDefault(path) == flight && !flight.Token.IsCancellationRequested;
    }

    /// <summary>Reads the current stamp, then consults memory, NAS and Windows in order.</summary>
    private async Task<(ThumbnailRequest Request, ThumbnailResult<T>? Result)> ReadFastAsync(string path,
        IThumbnailProvider<T>? provider, long scope, CancellationToken token)
    {
        var stamp = await RunAsync(stampSlots, () => readStamp is null ? SourceStamp.Read(path) : readStamp(path), token).ConfigureAwait(false);
        var request = new ThumbnailRequest(path, stamp);
        if (cache.TryGet(path, out var cached) && cached!.Request == request &&
            (cached.Quality == ThumbnailQuality.Final || cached.Source != ThumbnailSource.NasCache ||
                provider is not IThumbnailPreviewValidator<T> validator ||
                await RunAsync(nasSlots, () => validator.IsCurrent(cached), token, dedicated: true).ConfigureAwait(false)))
            return (request, cached);

        var result = await TryPreviewAsync(nasSlots, provider, request, token).ConfigureAwait(false) ??
            await TryPreviewAsync(windowsSlots, windows, request, token).ConfigureAwait(false);
        if (result is not null) Remember(result, scope, token);
        return (request, result);
    }

    /// <summary>Attempts an external cache and treats expected provider failures as cache misses.</summary>
    private static async Task<ThumbnailResult<T>?> TryPreviewAsync(SemaphoreSlim slots, IThumbnailProvider<T>? provider,
        ThumbnailRequest request, CancellationToken token)
    {
        if (provider is null) return null;
        try
        {
            var result = await RunAsync(slots, () => provider.Read(request, token), token, dedicated: true).ConfigureAwait(false);
            return result?.Request == request ? result with { Quality = ThumbnailQuality.Preview } : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            COMException or NotSupportedException or InvalidOperationException or ArgumentException or
            System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Decodes a verified original using the heavy-work slots.</summary>
    private async Task<ThumbnailResult<T>> ReadOriginalAsync(ThumbnailRequest request, long scope, CancellationToken token)
    {
        var result = await RunAsync(originalSlots, () => original.Read(request, token), token, dedicated: true).ConfigureAwait(false);
        if (result is null || result.Request != request || result.Quality != ThumbnailQuality.Final)
            throw new InvalidDataException("Aperçu original indisponible.");
        Remember(result, scope, token);
        return result;
    }

    /// <summary>Prevents an older or lower quality result replacing a final raster.</summary>
    private void Remember(ThumbnailResult<T> result, long scope, CancellationToken token)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (scope != generation) return;
            if (cache.TryGet(result.Request.Path, out var prior) && prior!.Request == result.Request &&
                prior.Quality == ThumbnailQuality.Final && result.Quality == ThumbnailQuality.Preview) return;
            cache.Add(result.Request.Path, result, result.Bytes);
        }
    }

    /// <summary>Keeps the slot until the actual synchronous operation returns.</summary>
    private static async Task<TResult> RunAsync<TResult>(SemaphoreSlim slots, Func<TResult> operation, CancellationToken token,
        bool dedicated = false)
    {
        await slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Reserve a slot before scheduling native calls so blocked providers cannot grow their worker count or starve fast reads.
            var options = dedicated ? TaskCreationOptions.LongRunning : TaskCreationOptions.None;
            return await Task.Factory.StartNew(operation, token, options, TaskScheduler.Default).ConfigureAwait(false);
        }
        finally { slots.Release(); }
    }

    /// <summary>Shares two lazy stages among subscribers for the same path.</summary>
    private sealed class Flight
    {
        private readonly CancellationTokenSource cancellation = new();
        private bool disposed;
        public CancellationToken Token { get; }
        public Lazy<Task<(ThumbnailRequest Request, ThumbnailResult<T>? Result)>> Fast { get; }
        public Lazy<Task<ThumbnailResult<T>>> Final { get; }
        public int Subscribers { get; set; }

        /// <summary>Creates a request whose final decode starts only when a consumer requests it.</summary>
        public Flight(Func<CancellationToken, Task<(ThumbnailRequest Request, ThumbnailResult<T>? Result)>> fast,
            Func<ThumbnailRequest, CancellationToken, Task<ThumbnailResult<T>>> final)
        {
            Token = cancellation.Token;
            Fast = new(() => Observe(fast(Token)));
            Final = new(() => Observe(DecodeAsync()));

            /// <summary>Waits for the initial stage before starting the original provider.</summary>
            async Task<ThumbnailResult<T>> DecodeAsync() =>
                await final((await Fast.Value.ConfigureAwait(false)).Request, Token).ConfigureAwait(false);
        }

        /// <summary>Cancels subscribers and pending waits without releasing a busy slot.</summary>
        public void Cancel()
        {
            lock (cancellation)
            {
                if (!disposed) cancellation.Cancel();
            }
        }

        /// <summary>Releases the cancellation source after the last subscriber and provider operation leave.</summary>
        public void Finish()
        {
            Cancel();
            var active = Final.IsValueCreated ? (Task)Final.Value : Fast.IsValueCreated ? Fast.Value : Task.CompletedTask;
            _ = active.ContinueWith(_ => DisposeCancellation(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        /// <summary>Serializes disposal with an overlapping directory cancellation.</summary>
        private void DisposeCancellation()
        {
            lock (cancellation)
            {
                disposed = true;
                cancellation.Dispose();
            }
        }

        /// <summary>Observes faults even if the last subscriber has already departed.</summary>
        private static Task<TResult> Observe<TResult>(Task<TResult> work)
        {
            _ = work.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return work;
        }
    }
}

/// <summary>Checks whether a retained external preview still represents its cache entry.</summary>
public interface IThumbnailPreviewValidator<T> where T : class
{
    /// <summary>Checks the cached external stamp off the UI thread.</summary>
    bool IsCurrent(ThumbnailResult<T> result);
}
