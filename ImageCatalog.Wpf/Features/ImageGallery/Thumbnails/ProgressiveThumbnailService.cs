using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Infrastructure;
using ImageCatalog.Wpf.Features.DirectoryNavigation;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;

/// <summary>Shares visible requests and separates waiters for cache reads from original decodes.</summary>
public sealed class ProgressiveThumbnailService<T>(
    IThumbnailProvider<T> windows, IThumbnailProvider<T> original, long capacity = 64L * 1024 * 1024,
    Func<string, SourceStamp>? readStamp = null, Func<string, bool>? isRemote = null,
    TimeSpan? previewTimeout = null) : IThumbnailLoader<T> where T : class
{
    private readonly BoundedLruCache<string, ThumbnailResult<T>> cache = new(capacity);
    private readonly DirectoryIoLanes stamps = new(isRemote ?? DirectoryBrowser.IsRemote, 2, 2);
    private readonly DirectoryIoLanes originals = new(isRemote ?? DirectoryBrowser.IsRemote, 2, 2);
    private readonly TimeSpan previewBudget = previewTimeout ?? TimeSpan.FromMilliseconds(150);
    private readonly SemaphoreSlim subDirectorySlots = new(2), windowsSlots = new(2);
    private readonly Dictionary<string, Flight> flights = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private IThumbnailProvider<T>[] subDirectories = [];
    private long generation;

    /// <summary>Looks up previous pixels and Windows cache entries without probing an offline original.</summary>
    internal async Task<T?> CachedAsync(string path, CancellationToken token)
    {
        if (cache.TryGet(path, out var item)) return item!.Pixels;
        var hit = await TryPreviewAsync(windowsSlots, windows, new(path, new(0,0)), null, token).ConfigureAwait(false);
        return hit?.Pixels;
    }

    /// <summary>Changes the directory index and expires cached previews and outstanding publications.</summary>
    public Task SetSubDirectoryProviders(IReadOnlyList<IThumbnailProvider<T>> providers, string? refreshDirectory = null)
    {
        IDisposable[] retired;
        Flight[] previous;
        lock (gate)
        {
            retired = subDirectories.Where(provider => !providers.Contains(provider)).OfType<IDisposable>().ToArray();
            subDirectories = [.. providers];
            generation++;
            if (refreshDirectory is not null)
                cache.RemoveWhere(path => string.Equals(Path.GetDirectoryName(path), refreshDirectory,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            previous = [.. flights.Values];
            flights.Clear();
        }
        foreach (var flight in previous) flight.Cancel();
        return Task.WhenAll(retired.Select(provider => Task.Run(provider.Dispose)));
    }

    /// <summary>Evicts changed originals and prevents older decoding tasks from repopulating their cache.</summary>
    public void InvalidateOriginals(Predicate<string> affected)
    {
        Flight[] retired;
        lock (gate)
        {
            generation++;
            cache.RemoveWhere(affected);
            var paths = flights.Keys.Where(path => affected(path)).ToArray();
            retired = paths.Select(path => flights[path]).ToArray();
            foreach (var path in paths) flights.Remove(path);
        }
        foreach (var flight in retired) flight.Cancel();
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
                var providers = subDirectories;
                var scope = generation;
                flight = new Flight(
                    ct => ReadFastAsync(path, providers, scope, ct),
                    (request, ct) => ReadSubDirectoriesAsync(request, providers, null, scope, ct),
                    (request, ct) => ReadOriginalAsync(request, scope, ct));
                flights.Add(path, flight);
            }
            flight.Subscribers++;
        }

        using var subscription = CancellationTokenSource.CreateLinkedTokenSource(token, flight.Token);
        try
        {
            var fast = await WaitForAsync(path, flight, flight.Fast.Value, subscription.Token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(path, flight)) yield break;
            if (fast.Result is { } preview) yield return preview;
            if (fast.Result?.Quality == ThumbnailQuality.Final) yield break;

            if (fast.RecheckSubDirectories)
            {
                var preferred = await WaitForAsync(path, flight, flight.Preferred.Value, subscription.Token).ConfigureAwait(false);
                subscription.Token.ThrowIfCancellationRequested();
                if (!IsCurrent(path, flight)) yield break;
                if (preferred is not null) yield return preferred;
            }

            var final = await WaitForAsync(path, flight, flight.Final.Value, subscription.Token).ConfigureAwait(false);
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

    /// <summary>Detaches a failed source generation before subscribers can retry the same path.</summary>
    private async Task<TResult> WaitForAsync<TResult>(string path, Flight flight, Task<TResult> work,
        CancellationToken token)
    {
        try { return await work.WaitAsync(token).ConfigureAwait(false); }
        catch (ThumbnailSourceChangedException)
        {
            lock (gate)
            {
                if (flights.GetValueOrDefault(path) == flight) flights.Remove(path);
            }
            throw;
        }
    }

    /// <summary>Checks that publication still belongs to the active directory and path.</summary>
    private bool IsCurrent(string path, Flight flight)
    {
        lock (gate) return flights.GetValueOrDefault(path) == flight && !flight.Token.IsCancellationRequested;
    }

    /// <summary>Reads the current stamp, then consults memory, configured subdirectories and Windows in order.</summary>
    private async Task<(ThumbnailRequest Request, ThumbnailResult<T>? Result, bool RecheckSubDirectories)> ReadFastAsync(string path,
        IReadOnlyList<IThumbnailProvider<T>> providers, long scope, CancellationToken token)
    {
        var request = new ThumbnailRequest(path, await ReadStampAsync(path, token).ConfigureAwait(false));
        cache.TryGet(path, out var cached);
        if (cached?.Request != request) cached = null;
        if (cached is { Quality: ThumbnailQuality.Final }) return (request, cached, false);
        if (cached is { Source: ThumbnailSource.WindowsCache }) return (request, cached, providers.Count != 0);

        var result = await ReadSubDirectoriesAsync(request, providers, cached, scope, token).ConfigureAwait(false);
        if (result is not null) return (request, result, false);
        result = await TryPreviewAsync(windowsSlots, windows, request, null, token).ConfigureAwait(false);
        if (result is not null)
        {
            await VerifyStampAsync(request, scope, token).ConfigureAwait(false);
            Remember(result, scope, token);
        }
        return (request, result, false);
    }

    /// <summary>Consults configured providers in order without querying the Windows cache again.</summary>
    private async Task<ThumbnailResult<T>?> ReadSubDirectoriesAsync(ThumbnailRequest request,
        IReadOnlyList<IThumbnailProvider<T>> providers, ThumbnailResult<T>? cached, long scope, CancellationToken token)
    {
        foreach (var provider in providers)
        {
            var result = await TryPreviewAsync(subDirectorySlots, provider, request, cached, token).ConfigureAwait(false);
            if (result is null) continue;
            await VerifyStampAsync(request, scope, token).ConfigureAwait(false);
            Remember(result, scope, token);
            return result;
        }
        return null;
    }

    /// <summary>Abandons a slow cache consultation without releasing its slot or publishing a late result.</summary>
    private async Task<ThumbnailResult<T>?> TryPreviewAsync(SemaphoreSlim slots, IThumbnailProvider<T> provider,
        ThumbnailRequest request, ThumbnailResult<T>? cached, CancellationToken token)
    {

        var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
        var attemptToken = attempt.Token;
        var work = RunAsync(slots, () =>
        {
            if (cached is not null && (provider is not IThumbnailPreviewValidator<T> validator || validator.IsCurrent(cached)))
                return cached;
            return provider.Read(request, attemptToken);
        }, attemptToken, dedicated: true);
        try
        {
            var result = await work.WaitAsync(previewBudget, token).ConfigureAwait(false);
            return result?.Request == request ? result with { Quality = ThumbnailQuality.Preview } : null;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or InvalidDataException or
            COMException or NotSupportedException or InvalidOperationException or ArgumentException or
            System.ComponentModel.Win32Exception or System.Security.SecurityException)
        {
            return null;
        }
        finally
        {
            _ = FinishAttemptAsync(work, attempt);
        }
    }

    /// <summary>Cancels a queued attempt and observes work until its worker really exits.</summary>
    private static async Task FinishAttemptAsync(Task work, CancellationTokenSource attempt)
    {
        try
        {
            if (!work.IsCompleted) await attempt.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException ex) { System.Diagnostics.Trace.TraceWarning(ex.ToString()); }

        try { await work.ConfigureAwait(false); }
        catch (Exception) { /* Observed after detaching the provider from the visible request. */ }
        finally { attempt.Dispose(); }
    }

    /// <summary>Reads a source identity in the local or network metadata lane.</summary>
    private Task<SourceStamp> ReadStampAsync(string path, CancellationToken token) =>
        stamps.RunAsync(path, () => readStamp is null ? SourceStamp.Read(path) : readStamp(path), token, dedicated: true);

    /// <summary>Probes a source in the same lanes used by progressive thumbnails.</summary>
    internal Task<SourceStamp> ProbeAsync(string path, CancellationToken token) => ReadStampAsync(path, token);

    /// <summary>Reuses an already decoded final preview for the exact stamped source.</summary>
    internal ThumbnailResult<T>? FindOriginal(ThumbnailRequest request) =>
        cache.TryGet(request.Path, out var result) && result is { Source: ThumbnailSource.Original, Quality: ThumbnailQuality.Final } &&
        result.Request == request ? result : null;

    /// <summary>Executes a bounded detailed decode in the existing original lanes.</summary>
    internal Task<ThumbnailResult<T>> ReadDetailAsync(ThumbnailRequest request, Func<ThumbnailResult<T>> decode, CancellationToken token) =>
        originals.RunAsync(request.Path, decode, token, dedicated: true);

    /// <summary>Invalidates the old pixels if a fresh source check confirms a change.</summary>
    private async Task VerifyStampAsync(ThumbnailRequest request, long scope, CancellationToken token)
    {
        if (await ReadStampAsync(request.Path, token).ConfigureAwait(false) == request.Stamp) return;
        Expire(request, scope);
        throw new ThumbnailSourceChangedException(request.Path);
    }

    /// <summary>Removes only the obsolete version belonging to the current directory epoch.</summary>
    private void Expire(ThumbnailRequest request, long scope)
    {
        lock (gate)
        {
            if (scope == generation) cache.RemoveWhere((_, item) => item.Request == request);
        }
    }

    /// <summary>Decodes a verified original using the heavy-work slots.</summary>
    private async Task<ThumbnailResult<T>> ReadOriginalAsync(ThumbnailRequest request, long scope, CancellationToken token)
    {
        ThumbnailResult<T>? result;
        try
        {
            result = await originals.RunAsync(request.Path, () => original.Read(request, token), token, dedicated: true).ConfigureAwait(false);
        }
        catch (ThumbnailSourceChangedException)
        {
            Expire(request, scope);
            throw;
        }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is COMException or InvalidOperationException)
        {
            // Keep the original error on an inconclusive recheck. Confirmed changes invalidate the old preview.
            try { await VerifyStampAsync(request, scope, token).ConfigureAwait(false); }
            catch (Exception check) when (check is not ThumbnailSourceChangedException && DirectorySession.IsFileError(check)) { }
            throw;
        }
        await VerifyStampAsync(request, scope, token).ConfigureAwait(false);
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

    /// <summary>Shares the lazy lookup, optional preview improvement and final decode for one path.</summary>
    private sealed class Flight
    {
        private readonly CancellationTokenSource cancellation = new();
        private bool disposed;
        public CancellationToken Token { get; }
        public Lazy<Task<(ThumbnailRequest Request, ThumbnailResult<T>? Result, bool RecheckSubDirectories)>> Fast { get; }
        public Lazy<Task<ThumbnailResult<T>?>> Preferred { get; }
        public Lazy<Task<ThumbnailResult<T>>> Final { get; }
        public int Subscribers { get; set; }

        /// <summary>Creates a request whose final decode starts only when a consumer requests it.</summary>
        public Flight(Func<CancellationToken, Task<(ThumbnailRequest Request, ThumbnailResult<T>? Result, bool RecheckSubDirectories)>> fast,
            Func<ThumbnailRequest, CancellationToken, Task<ThumbnailResult<T>?>> preferred,
            Func<ThumbnailRequest, CancellationToken, Task<ThumbnailResult<T>>> final)
        {
            Token = cancellation.Token;
            Fast = new(() => Observe(fast(Token)));
            Preferred = new(() => Observe(RecheckAsync()));
            Final = new(() => Observe(DecodeAsync()));

            /// <summary>Rechecks the higher-priority providers after publishing a cached Windows preview.</summary>
            async Task<ThumbnailResult<T>?> RecheckAsync() =>
                await preferred((await Fast.Value.ConfigureAwait(false)).Request, Token).ConfigureAwait(false);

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
            Task active = Final.IsValueCreated ? Final.Value : Preferred.IsValueCreated ? Preferred.Value :
                Fast.IsValueCreated ? Fast.Value : Task.CompletedTask;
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
