using System.Security.Cryptography;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;

namespace ImageCatalog.Tests;

/// <summary>Exercises provider boundaries without deploying external models or using portraits.</summary>
internal static class FaceProviderTests
{
    /// <summary>Validates local resources, neutral ONNX startup and concurrent shutdown.</summary>
    internal static async Task RunAsync(string directory, Action<bool, string> assert)
    {
        byte[] model = Convert.FromBase64String("CAg6PQoQCgF4EgF5IghJZGVudGl0eRIHbmV1dHJhbFoPCgF4EgoKCAgBEgQKAggBYg8KAXkSCgoICAESBAoCCAFCAhAN");
        var descriptor = new ProviderDescriptor("test", "1", "identity", Convert.ToHexString(SHA256.HashData(model)), model.Length, 1);
        string file = Path.Combine(directory, "neutral-provider.onnx");
        await File.WriteAllBytesAsync(file, model);
        await using ILocalFaceProvider absent = new SFaceProvider();
        await using ILocalFaceProvider missing = new SFaceProvider(Path.Combine(directory, "not-installed.onnx"));
        assert(await absent.InitializeAsync() == ProviderStatus.NotConfigured &&
            await missing.InitializeAsync() == ProviderStatus.Missing, "Optional recognition resources are independently diagnosed.");
        assert((await VerifiedModel.ReadAsync("neutral-provider.onnx", null, descriptor, default)).Status == ProviderStatus.InvalidPath &&
            (await VerifiedModel.ReadAsync("https://example.test/model", directory, descriptor, default)).Status == ProviderStatus.InvalidPath,
            "Implicit relative paths and remote URLs are rejected.");
        assert((await VerifiedModel.ReadAsync(file, null, descriptor with { ModelBytes = int.MaxValue }, default)).Status == ProviderStatus.WrongSize &&
            (await VerifiedModel.ReadAsync(file, null, descriptor with { ModelBytes = model.Length - 1 }, default)).Status == ProviderStatus.WrongSize &&
            (await VerifiedModel.ReadAsync(file, null, descriptor with { ModelBytes = model.Length + 1 }, default)).Status == ProviderStatus.Truncated &&
            (await VerifiedModel.ReadAsync(file, null, descriptor with { Sha256 = new string('0', 64) }, default)).Status == ProviderStatus.WrongHash,
            "Size bounds, truncation and bad hashes produce distinct diagnoses.");
        var verified = await VerifiedModel.ReadAsync("neutral-provider.onnx", directory, descriptor, default);
        assert(verified.Status == ProviderStatus.Ready && verified.Bytes!.SequenceEqual(model), "Explicit relative resolution returns verified bytes.");
        var native = SFaceProvider.OpenSession(verified.Bytes!);
        using (native.Resource)
            assert(native is { Status: ProviderStatus.Ready, Resource: not null }, "The shared CPU runtime opens a neutral synthetic ONNX graph.");
        assert(SFaceProvider.OpenSession([1, 2, 3]).Status == ProviderStatus.IncompatibleModel, "Invalid native graph errors are sanitized.");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handle = new Handle();
        var fake = new FakeProvider(descriptor, async () =>
        {
            entered.SetResult();
            await release.Task;
            return new(ProviderStatus.Ready, handle);
        });
        var initialization = fake.InitializeAsync();
        await entered.Task;
        var queued = fake.InitializeAsync();
        var closing = fake.DisposeAsync().AsTask();
        assert(!closing.IsCompleted && fake.Status == ProviderStatus.Closed, "Close waits for entered startup and prevents publication.");
        release.SetResult();
        assert(await initialization == ProviderStatus.Closed && await queued == ProviderStatus.Closed &&
            fake.Calls == 1, "Queued initialization cannot restart a closing provider.");
        await closing;
        await fake.DisposeAsync();
        assert(handle.Disposals == 1, "Unpublished native resources are released exactly once.");

        var usable = new Handle();
        await using var retry = new FakeProvider(descriptor, () =>
            Task.FromResult(new ProviderLoad(ProviderStatus.Ready, usable)));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        bool observed = false;
        try { await retry.InitializeAsync(canceled.Token); }
        catch (OperationCanceledException) { observed = true; }
        assert(observed && retry.Calls == 0 && await retry.InitializeAsync() == ProviderStatus.Ready &&
            await retry.InitializeAsync() == ProviderStatus.Ready && retry.Calls == 1,
            "Cancellation before startup does not prevent subsequent initialization and reuse.");
        int attempts = 0;
        var recovered = new Handle();
        var recovering = new FakeProvider(descriptor, () => Task.FromResult(++attempts == 1
            ? new ProviderLoad(ProviderStatus.IncompatibleModel)
            : new ProviderLoad(ProviderStatus.Ready, recovered)));
        assert(await recovering.InitializeAsync() == ProviderStatus.IncompatibleModel &&
            recovering.Status == ProviderStatus.IncompatibleModel &&
            await recovering.InitializeAsync() == ProviderStatus.Ready, "An unsuccessful initialization publishes a diagnostic and is retryable.");
        await recovering.DisposeAsync();
        assert(recovered.Disposals == 1 && await recovering.InitializeAsync() == ProviderStatus.Closed,
            "The reused session is disposed once and cannot be reopened.");

        assert(descriptor.Identity == (descriptor with { }).Identity &&
            !descriptor.Identity.Contains(directory, StringComparison.Ordinal) &&
            (descriptor with { ContractVersion = 2 }).Identity != descriptor.Identity &&
            typeof(ILocalFaceProvider).Assembly.GetReferencedAssemblies().All(reference => reference.Name!.StartsWith("System", StringComparison.Ordinal)),
            "Provider identity is deterministic, and the generic assembly depends only on the platform.");
    }

    /// <summary>Substitutes a controllable startup for the external model provider.</summary>
    private sealed class FakeProvider(ProviderDescriptor descriptor, Func<Task<ProviderLoad>> load) : LocalFaceProvider(descriptor)
    {
        internal int Calls { get; private set; }

        /// <summary>Counts and delegates each actual startup.</summary>
        protected override Task<ProviderLoad> LoadAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return load();
        }
    }

    /// <summary>Tracks ownership transfers and repeated disposal.</summary>
    private sealed class Handle : IDisposable
    {
        internal int Disposals { get; private set; }

        /// <summary>Records one release.</summary>
        public void Dispose() => Disposals++;
    }
}
