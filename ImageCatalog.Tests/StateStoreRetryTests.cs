using ImageCatalog.Core;

namespace ImageCatalog.Tests;

/// <summary>Verifies atomic replacement retries independently of platform permissions.</summary>
internal static class StateStoreRetryTests
{
    /// <summary>Exercises successful attempts, exhausted retries and cancellation.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        foreach (var failures in (int[])[0, 1, 3, 4])
            await CheckAttemptsAsync(root, failures, assert);
        await CheckCancellationAsync(root, assert);
    }

    /// <summary>Verifies attempt counts, temporary file reuse and preservation of the prior checkpoint.</summary>
    private static async Task CheckAttemptsAsync(string root, int failures, Action<bool, string> assert)
    {
        var path = Path.Combine(root, $"retry-{failures}.json");
        var state = new RunState { ConfigurationKey = "retry", Context = "new" };
        using (var seed = new StateStore(path))
            await seed.SaveAsync(new RunState { ConfigurationKey = "retry", Context = "old" }, default);
        var previous = await File.ReadAllTextAsync(path);
        string? temporary = null;
        int attempts = 0, delays = 0;
        var lastFailure = new UnauthorizedAccessException("Last replacement rejected.");
        using var store = new StateStore(path, (source, destination, overwrite) =>
        {
            temporary ??= source;
            assert(source == temporary && destination == path && overwrite && File.Exists(source) &&
                File.ReadAllText(source).Contains("\"Context\": \"new\"") && File.ReadAllText(path) == previous,
                "The closed serialized snapshot and prior checkpoint survive every replacement attempt");
            state.Context = "changed in memory";
            attempts++;
            if (attempts <= failures)
                throw attempts == 4 ? lastFailure :
                    attempts == 1 ? new UnauthorizedAccessException("Transient access failure.") : new IOException("Transient I/O failure.");
            File.Move(source, destination, overwrite);
        }, (duration, _) =>
        {
            assert(attempts == ++delays && duration == TimeSpan.FromMilliseconds(100),
                "Only failed non-final attempts incur the prescribed delay");
            return Task.CompletedTask;
        });

        if (failures < 4)
        {
            await store.SaveAsync(state, default);
            assert(attempts == failures + 1 && delays == failures,
                $"Replacement with {failures} injected failures uses the expected attempts and delays (observed {attempts} and {delays})");
            assert((await store.LoadAsync("retry", default)).Context == "new", "Replacement publishes the serialized snapshot");
        }
        else
        {
            try
            {
                await store.SaveAsync(state, default);
                assert(false, "Exhausted replacement attempts must fail");
            }
            catch (UnauthorizedAccessException ex)
            {
                assert(ReferenceEquals(ex, lastFailure) && attempts == 4 && delays == 3 &&
                    await File.ReadAllTextAsync(path) == previous, "Exhaustion propagates the final failure and leaves the prior checkpoint intact");
            }
            assert(!File.Exists(temporary), "An exhausted replacement removes its temporary file");
            temporary = null;
            state.Context = "new";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await store.SaveAsync(state, timeout.Token);
            assert(attempts == 5 && (await store.LoadAsync("retry", default)).Context == "new",
                "The same store can save again after failure");
        }
        assert(!File.Exists(temporary), "The temporary file is gone after the save");
    }

    /// <summary>Holds the retry delay open to test cancellation and mutual exclusion without a timing race.</summary>
    private static async Task CheckCancellationAsync(string root, Action<bool, string> assert)
    {
        var path = Path.Combine(root, "retry-cancel.json");
        using (var seed = new StateStore(path))
            await seed.SaveAsync(new RunState { ConfigurationKey = "retry", Context = "old" }, default);
        using var cancel = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? canceledTemp = null;
        int attempts = 0;
        using var store = new StateStore(path, (source, destination, overwrite) =>
        {
            if (++attempts == 1)
            {
                canceledTemp = source;
                throw new IOException("Retry pending.");
            }
            assert(source != canceledTemp && !File.Exists(canceledTemp), "The canceled temporary is cleaned before releasing the gate");
            File.Move(source, destination, overwrite);
        }, (duration, token) =>
        {
            assert(duration == TimeSpan.FromMilliseconds(100) && token == cancel.Token, "The retry passes the caller's cancellation token");
            waiting.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var pending = store.SaveAsync(new RunState { ConfigurationKey = "retry", Context = "canceled" }, cancel.Token);
        try
        {
            await waiting.Task.WaitAsync(timeout.Token);
            var next = store.SaveAsync(new RunState { ConfigurationKey = "retry", Context = "next" }, timeout.Token);
            assert(!next.IsCompleted && attempts == 1 && (await store.LoadAsync("retry", default)).Context == "old",
                "The semaphore and old checkpoint are retained during the delay");
            cancel.Cancel();
            try
            {
                await pending.WaitAsync(timeout.Token);
                assert(false, "Cancellation during the delay must abort replacement");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            await next;
            assert(attempts == 2 && (await store.LoadAsync("retry", default)).Context == "next",
                "Cancellation skips further retries and releases the semaphore for the next save");
        }
        finally { cancel.Cancel(); }
    }
}
