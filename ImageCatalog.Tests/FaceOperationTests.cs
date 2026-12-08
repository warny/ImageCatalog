using System.Diagnostics;
using System.Security.Cryptography;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;
using Microsoft.ML.OnnxRuntime;

namespace ImageCatalog.Tests;

/// <summary>Exercises the shared operation reservation with fake resources and a non-biometric ONNX graph.</summary>
internal static class FaceOperationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly ProviderDescriptor Descriptor = new("test", "1", "fixture", new string('0', 64), 1, 1);

    /// <summary>Runs lifecycle, failure, resource bounds and native graph scenarios.</summary>
    internal static async Task RunAsync(string directory, Action<bool, string> assert)
    {
        await CheckAdmissionAsync(assert);
        await CheckAbandonedStartupAsync(assert);
        await CheckNativeAsync(directory, assert);
        await CheckDynamicMetadataAsync(assert);
    }

    /// <summary>Verifies serial admission, cancellation, failure recovery and deferred cleanup.</summary>
    private static async Task CheckAdmissionAsync(Action<bool, string> assert)
    {
        var handle = new Handle();
        var provider = new TestProvider(() => Task.FromResult(new ProviderLoad(ProviderStatus.Ready, handle)));
        static ValueTask<OperationResult<string>> Never(IDisposable _, CancellationToken token) =>
            throw new InvalidOperationException("The callback should not have started.");
        assert((await provider.RunAsync(Never)).Status == OperationStatus.NotInitialized, "Uninitialized providers reject operations.");
        var unavailable = new TestProvider(() => Task.FromResult(new ProviderLoad(ProviderStatus.Missing)));
        await using (unavailable)
        {
            await unavailable.InitializeAsync();
            assert((await unavailable.RunAsync(Never)).Status == OperationStatus.Unavailable, "Load diagnostics are separate from operation diagnostics.");
        }
        await provider.InitializeAsync();
        var expected = new InvalidDataException("Synthetic callback failure.");
        assert(ReferenceEquals(await FailureAsync(provider.RunAsync<string>((_, _) => throw expected)), expected) &&
            provider.Status == ProviderStatus.Ready, "Callback exceptions propagate without invalidating the loaded session.");

        using var cancel = new CancellationTokenSource();
        using var skipped = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandoned = new Handle();
        int running = 0, peak = 0;
        var active = provider.RunAsync<Handle>(async (resource, _) =>
        {
            peak = int.Max(peak, Interlocked.Increment(ref running));
            if (!ReferenceEquals(resource, handle)) throw new InvalidOperationException("The loaded resource was replaced.");
            entered.TrySetResult();
            try { await release.Task.WaitAsync(Timeout); }
            finally { Interlocked.Decrement(ref running); }
            return OperationResult<Handle>.Success(abandoned);
        }, cancel.Token);
        await entered.Task.WaitAsync(Timeout);
        try
        {
            assert(await Task.Run(() => provider.Status).WaitAsync(Timeout) == ProviderStatus.Ready,
                "The callback cannot hold the state lock.");
            var skippedTask = provider.RunAsync(Never, skipped.Token);
            skipped.Cancel();
            assert(await FailureAsync(skippedTask) is OperationCanceledException &&
                await FailureAsync(provider.RunAsync(Never, skipped.Token)) is OperationCanceledException,
                "Cancellation before admission and during the wait prevents callback execution.");
            var queued = provider.RunAsync(Never);
            var alsoQueued = provider.RunAsync(Never);
            cancel.Cancel();
            var closing = provider.DisposeAsync().AsTask();
            assert(!closing.IsCompleted && handle.Disposals == 0 && !queued.IsCompleted &&
                ReferenceEquals(closing, provider.DisposeAsync().AsTask()) &&
                (await provider.RunAsync(Never)).Status == OperationStatus.Closed,
                "Closing stops admission but keeps the reservation occupied by cancelled native-style work.");
            release.TrySetResult();
            assert(await FailureAsync(active) is OperationCanceledException && abandoned.Disposals == 1 &&
                (await queued.WaitAsync(Timeout)).Status == OperationStatus.Closed &&
                (await alsoQueued.WaitAsync(Timeout)).Status == OperationStatus.Closed,
                "Late results are disposed and all queued work is rejected without using the resource.");
            await closing.WaitAsync(Timeout);
            assert(handle.Disposals == 1 && peak == 1 && provider.Starts == 1, "The session is opened once and disposed once after actual use.");
        }
        finally { release.TrySetResult(); }
    }

    /// <summary>Exercises late failed cleanup at startup and simultaneous operation and shutdown failures.</summary>
    private static async Task CheckAbandonedStartupAsync(Action<bool, string> assert)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupError = new IOException("Synthetic release failure.");
        var handle = new Handle(() => throw cleanupError);
        var provider = new TestProvider(async () =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(Timeout);
            return new(ProviderStatus.Ready, handle);
        });
        var startup = provider.InitializeAsync();
        await entered.Task.WaitAsync(Timeout);
        var closing = provider.DisposeAsync().AsTask();
        release.SetResult();
        assert(ReferenceEquals(await FailureAsync(startup), cleanupError) &&
            ReferenceEquals(await FailureAsync(closing), cleanupError) && handle.Disposals == 1 &&
            ReferenceEquals(closing, provider.DisposeAsync().AsTask()),
            "A late startup resource is never published and its cleanup exception is shared with shutdown.");

        var native = new Handle(() => throw cleanupError);
        var operationError = new InvalidOperationException("Synthetic operation failure.");
        var ready = new TestProvider(() => Task.FromResult(new ProviderLoad(ProviderStatus.Ready, native)));
        await ready.InitializeAsync();
        using var cancelled = new CancellationTokenSource();
        var failed = await FailureAsync(ready.RunAsync<string>((_, _) =>
        {
            cancelled.Cancel();
            ready.DisposeAsync();
            throw operationError;
        }, cancelled.Token));
        assert(ReferenceEquals(failed, operationError) &&
            ReferenceEquals(await FailureAsync(ready.DisposeAsync().AsTask()), cleanupError) && native.Disposals == 1,
            "An unexpected callback failure remains visible alongside the independent shutdown failure.");

        var abandonedValue = new Handle(() => throw cleanupError);
        var combined = new TestProvider(() => Task.FromResult(new ProviderLoad(ProviderStatus.Ready, new Handle())));
        await combined.InitializeAsync();
        using var cancelResult = new CancellationTokenSource();
        var cleanup = await FailureAsync(combined.RunAsync<Handle>((_, _) =>
        {
            cancelResult.Cancel();
            return ValueTask.FromResult(OperationResult<Handle>.Success(abandonedValue));
        }, cancelResult.Token));
        assert(cleanup is AggregateException aggregate && aggregate.InnerExceptions[0] is OperationCanceledException &&
            ReferenceEquals(aggregate.InnerExceptions[1], cleanupError) && abandonedValue.Disposals == 1,
            "Cancellation and abandoned-result cleanup failures are both preserved.");
        await combined.DisposeAsync();
    }

    /// <summary>Runs an Identity graph and copies results before disposing every native value.</summary>
    private static async Task CheckNativeAsync(string directory, Action<bool, string> assert)
    {
        byte[] graph = Convert.FromBase64String("CAg6PQoQCgF4EgF5IghJZGVudGl0eRIHbmV1dHJhbFoPCgF4EgoKCAgBEgQKAggBYg8KAXkSCgoICAESBAoCCAFCAhAN");
        var descriptor = new ProviderDescriptor("test", "1", "identity", Convert.ToHexString(SHA256.HashData(graph)), graph.Length, 1);
        string file = Path.Combine(directory, "operation-identity.onnx");
        await File.WriteAllBytesAsync(file, graph);
        assert((await VerifiedModel.ReadAsync(file, null, descriptor, default, new(graph.Length))).Status == ProviderStatus.Ready &&
            (await VerifiedModel.ReadAsync(file, null, descriptor, default, new(graph.Length - 1))).Status == ProviderStatus.WrongSize,
            "The exact maximum is accepted and a smaller loading policy rejects the descriptor.");
        var larger = new ProviderDescriptor("test", "1", "identity", descriptor.Sha256, 64 * 1024 * 1024 + 1, 1);
        assert((await VerifiedModel.ReadAsync(Path.Combine(directory, "absent.onnx"), null, larger, default)).Status == ProviderStatus.WrongSize,
            "Expected size and the default allocation policy are independent; policy applies before opening the file.");

        var timer = Stopwatch.StartNew();
        long memory = Environment.WorkingSet;
        var provider = new TestProvider(() => Task.FromResult(SFaceProvider.OpenSession(graph)));
        assert(await provider.InitializeAsync() == ProviderStatus.Ready, "The synthetic CPU session initializes.");
        double initMs = timer.Elapsed.TotalMilliseconds;
        var metadata = (await provider.RunAsync(SFaceProvider.ReadMetadata)).Value!;
        assert(metadata.Inputs is [{ Name: "x", ElementType: "Float", Dimensions: [1] }] &&
            metadata.Outputs is [{ Name: "y", Dimensions: [1] }], "Native port names, types and shape are copied.");
        assert((await provider.RunAsync((resource, token) => RunIdentity(resource, [1, 2], token))).Status == OperationStatus.InvalidInput &&
            (await provider.RunAsync((resource, token) => RunIdentity(resource, [1], token, forceNativeFailure: true))).Status == OperationStatus.NativeError &&
            provider.Status == ProviderStatus.Ready, "Invalid shapes and native failures remain distinct and retryable.");

        OperationResult<IReadOnlyList<float>>? last = null;
        timer.Restart();
        for (int i = 0; i < 200; i++)
            last = await provider.RunAsync((resource, token) => RunIdentity(resource, [i], token));
        double runMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        await provider.DisposeAsync();
        assert(last?.Value is [199f] && metadata.Inputs[0].Name == "x" && provider.Starts == 1,
            "Managed results remain usable after native outputs and the single session are released.");
        Console.WriteLine(FormattableString.Invariant($"R2a Identity | init_ms={initMs:F2} runs=200 total_ms={runMs:F2} close_ms={timer.Elapsed.TotalMilliseconds:F2} working_set_delta={Environment.WorkingSet - memory}"));
    }

    /// <summary>Checks symbolic dimensions with a second synthetic Identity graph.</summary>
    private static async Task CheckDynamicMetadataAsync(Action<bool, string> assert)
    {
        byte[] graph = Convert.FromBase64String("CAg6TQoQCgF4EgF5IghJZGVudGl0eRIHbmV1dHJhbFoXCgF4EhIKEAgBEgwKChIIZWxlbWVudHNiFwoBeRISChAIARIMCgoSCGVsZW1lbnRzQgIQDQ==");
        await using var provider = new TestProvider(() => Task.FromResult(SFaceProvider.OpenSession(graph)));
        await provider.InitializeAsync();
        var result = await provider.RunAsync(SFaceProvider.ReadMetadata);
        assert(result.Value?.Inputs is [{ Dimensions: [-1], Symbols: ["elements"] }],
            "Symbolic shape metadata remains distinct from static dimensions.");

        await using var fake = new TestProvider(() => Task.FromResult(new ProviderLoad(ProviderStatus.Ready, new Handle())));
        await fake.InitializeAsync();
        var cached = OperationResult<string>.Success("neutral");
        static ValueTask<OperationResult<string>> Completed(OperationResult<string> value) => ValueTask.FromResult(value);
        await fake.RunAsync((_, _) => Completed(cached));
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 10_000; i++) await Completed(cached);
        double direct = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        for (int i = 0; i < 10_000; i++) await fake.RunAsync((_, _) => Completed(cached));
        Console.WriteLine(FormattableString.Invariant($"R2a admission | runs=10000 direct_ms={direct:F2} reserved_ms={timer.Elapsed.TotalMilliseconds:F2}"));
    }

    /// <summary>Transfers a one-element tensor through the synthetic graph and detaches its output.</summary>
    private static ValueTask<OperationResult<IReadOnlyList<float>>> RunIdentity(IDisposable resource, float[] values,
        CancellationToken token, bool forceNativeFailure = false)
    {
        if (values.Length != 1) return ValueTask.FromResult(OperationResult<IReadOnlyList<float>>.Failure(OperationStatus.InvalidInput));
        token.ThrowIfCancellationRequested();
        using var options = new RunOptions();
        using var value = forceNativeFailure ? OrtValue.CreateTensorValueFromMemory<int>([1], [1L]) :
            OrtValue.CreateTensorValueFromMemory(values, [1L]);
        try
        {
            using var output = ((InferenceSession)resource).Run(options, ["x"], [value], ["y"]);
            var data = output.Single().GetTensorDataAsSpan<float>();
            return ValueTask.FromResult(data.Length == 1
                ? OperationResult<IReadOnlyList<float>>.Success(Array.AsReadOnly(data.ToArray()))
                : OperationResult<IReadOnlyList<float>>.Failure(OperationStatus.IncompatibleOutput));
        }
        catch (OnnxRuntimeException) { return ValueTask.FromResult(OperationResult<IReadOnlyList<float>>.Failure(OperationStatus.NativeError)); }
    }

    /// <summary>Observes the exception from a bounded asynchronous assertion.</summary>
    private static async Task<Exception?> FailureAsync(Task task)
    {
        try { await task.WaitAsync(Timeout); }
        catch (Exception ex) { return ex; }
        return null;
    }

    /// <summary>Exposes the protected reservation only to technical tests.</summary>
    private sealed class TestProvider(Func<Task<ProviderLoad>> load) : LocalFaceProvider(FaceOperationTests.Descriptor)
    {
        internal int Starts { get; private set; }

        /// <summary>Runs the supplied callback under production admission rules.</summary>
        internal Task<OperationResult<T>> RunAsync<T>(Func<IDisposable, CancellationToken, ValueTask<OperationResult<T>>> work,
            CancellationToken token = default) where T : class => ExecuteAsync(work, token);

        /// <summary>Counts and delegates resource creation.</summary>
        protected override Task<ProviderLoad> LoadAsync(CancellationToken cancellationToken)
        {
            Starts++;
            return load();
        }
    }

    /// <summary>Tracks deterministic release of an owned resource or detached result.</summary>
    private sealed class Handle(Action? onDispose = null) : IDisposable
    {
        internal int Disposals { get; private set; }

        /// <summary>Records and optionally fails cleanup.</summary>
        public void Dispose()
        {
            Disposals++;
            onDispose?.Invoke();
        }
    }
}
