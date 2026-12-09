using System.Security.Cryptography;
using System.Text.Json;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;

namespace ImageCatalog.Tests;

/// <summary>Exercises provider boundaries without deploying external models or using portraits.</summary>
internal static class FaceProviderTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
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
        assert((await VerifiedModel.ReadAsync(file, null, new("test", "1", "identity", descriptor.Sha256, model.Length - 1, 1), default)).Status == ProviderStatus.WrongSize &&
            (await VerifiedModel.ReadAsync(file, null, new("test", "1", "identity", descriptor.Sha256, model.Length + 1, 1), default)).Status == ProviderStatus.Truncated &&
            (await VerifiedModel.ReadAsync(file, null, new("test", "1", "identity", new string('0', 64), model.Length, 1), default)).Status == ProviderStatus.WrongHash,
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
            await release.Task.WaitAsync(Limit);
            return new(ProviderStatus.Ready, handle);
        });
        var initialization = fake.InitializeAsync();
        await entered.Task.WaitAsync(Limit);
        var queued = fake.InitializeAsync();
        var closing = fake.DisposeAsync().AsTask();
        assert(!closing.IsCompleted && fake.Status == ProviderStatus.Closed, "Close waits for entered startup and prevents publication.");
        release.SetResult();
        assert(await initialization.WaitAsync(Limit) == ProviderStatus.Closed && await queued.WaitAsync(Limit) == ProviderStatus.Closed &&
            fake.Calls == 1, "Queued initialization cannot restart a closing provider.");
        await closing.WaitAsync(Limit);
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
            new ProviderDescriptor("test", "1", "identity", descriptor.Sha256, model.Length, 2).Identity != descriptor.Identity &&
            typeof(ILocalFaceProvider).Assembly.GetReferencedAssemblies().All(reference => reference.Name!.StartsWith("System", StringComparison.Ordinal)),
            "Provider identity is deterministic, and the generic assembly depends only on the platform.");
        await CheckSFaceSignaturesAsync(assert);
        await CheckStartupReportAsync(directory, assert);
        await CheckDescriptorAsync(descriptor, assert);
        await CheckCancellationAsync(descriptor, cancelAndClose: false, assert);
        await CheckCancellationAsync(descriptor, cancelAndClose: true, assert);
        await CheckThrowingShutdownAsync(descriptor, assert);
        await CheckVerificationRacesAsync(model, descriptor, assert);
    }

    /// <summary>Validates synthetic constant graphs against the pinned SFace port contract without inference.</summary>
    private static async Task CheckSFaceSignaturesAsync(Action<bool, string> assert)
    {
        (string Name, string Base64Graph, ProviderStatus Expected)[] cases =
        [
            ("Compatible", "CAg6dAodCgVzaGFwZRIDZmMxIg9Db25zdGFudE9mU2hhcGUSCXN5bnRoZXRpYyoQCAIQBzgBOIABQgVzaGFwZVoeCgRkYXRhEhYKFAgBEhAKAggBCgIIAwoCCHAKAghwYhYKA2ZjMRIPCg0IARIJCgIIAQoDCIABQgIQDQ==", ProviderStatus.Ready),
            ("Missing named input", "CAg6dQodCgVzaGFwZRIDZmMxIg9Db25zdGFudE9mU2hhcGUSCXN5bnRoZXRpYyoQCAIQBzgBOIABQgVzaGFwZVofCgVvdGhlchIWChQIARIQCgIIAQoCCAMKAghwCgIIcGIWCgNmYzESDwoNCAESCQoCCAEKAwiAAUICEA0=", ProviderStatus.IncompatibleSignature),
            ("Missing named output", "CAg6eAofCgVzaGFwZRIFb3RoZXIiD0NvbnN0YW50T2ZTaGFwZRIJc3ludGhldGljKhAIAhAHOAE4gAFCBXNoYXBlWh4KBGRhdGESFgoUCAESEAoCCAEKAggDCgIIcAoCCHBiGAoFb3RoZXISDwoNCAESCQoCCAEKAwiAAUICEA0=", ProviderStatus.IncompatibleSignature),
            ("Extra input", "CAg6iQEKHQoFc2hhcGUSA2ZjMSIPQ29uc3RhbnRPZlNoYXBlEglzeW50aGV0aWMqEAgCEAc4ATiAAUIFc2hhcGVaHgoEZGF0YRIWChQIARIQCgIIAQoCCAMKAghwCgIIcGIWCgNmYzESDwoNCAESCQoCCAEKAwiAAVoTCgVleHRyYRIKCggIARIECgIIAUICEA0=", ProviderStatus.IncompatibleSignature),
            ("Wrong tensor type", "CAg6dAodCgVzaGFwZRIDZmMxIg9Db25zdGFudE9mU2hhcGUSCXN5bnRoZXRpYyoQCAIQBzgBOIABQgVzaGFwZVoeCgRkYXRhEhYKFAgGEhAKAggBCgIIAwoCCHAKAghwYhYKA2ZjMRIPCg0IARIJCgIIAQoDCIABQgIQDQ==", ProviderStatus.IncompatibleSignature),
            ("Wrong dimensions", "CAg6dAodCgVzaGFwZRIDZmMxIg9Db25zdGFudE9mU2hhcGUSCXN5bnRoZXRpYyoQCAIQBzgBOIABQgVzaGFwZVoeCgRkYXRhEhYKFAgBEhAKAggBCgIIAwoCCHAKAghvYhYKA2ZjMRIPCg0IARIJCgIIAQoDCIABQgIQDQ==", ProviderStatus.IncompatibleSignature),
            ("Wrong output length", "CAg6cgodCgVzaGFwZRIDZmMxIg9Db25zdGFudE9mU2hhcGUSCXN5bnRoZXRpYyoPCAIQBzgBOH9CBXNoYXBlWh4KBGRhdGESFgoUCAESEAoCCAEKAggDCgIIcAoCCHBiFQoDZmMxEg4KDAgBEggKAggBCgIIf0ICEA0=", ProviderStatus.IncompatibleSignature),
            ("Symbolic batch", "CAg6eQodCgVzaGFwZRIDZmMxIg9Db25zdGFudE9mU2hhcGUSCXN5bnRoZXRpYyoQCAIQBzgBOIABQgVzaGFwZVojCgRkYXRhEhsKGQgBEhUKBxIFYmF0Y2gKAggDCgIIcAoCCHBiFgoDZmMxEg8KDQgBEgkKAggBCgMIgAFCAhAN", ProviderStatus.IncompatibleSignature),
        ];
        foreach (var (name, base64Graph, expected) in cases)
        {
            // The fixture encodes an ONNX ConstantOfShape output and a declared input port.
            byte[] graph = Convert.FromBase64String(base64Graph);
            var load = SFaceProvider.OpenSession(graph, validateSignature: true);
            using (load.Resource)
            {
                assert(load.Status == expected && (load.Resource is not null) == (expected == ProviderStatus.Ready),
                    $"SFace signature: {name}.");
                if (load.Resource is not null)
                {
                    var metadata = await SFaceProvider.ReadMetadata(load.Resource, default);
                    assert(metadata.Value?.IsSFaceCompatible == true, "Compatible ports are reported in managed metadata.");
                }
            }
        }
        assert(SFaceProvider.OpenSession([1, 2, 3], validateSignature: true).Status == ProviderStatus.IncompatibleModel,
            "The validated path distinguishes an invalid graph from incompatible ports.");
    }

    /// <summary>Verifies native initializer metadata, rejected snapshots and the serialized offline report.</summary>
    private static async Task CheckStartupReportAsync(string directory, Action<bool, string> assert)
    {
        // ConstantOfShape consumes an initialized shape. The initializer fixture also declares it as a graph input.
        byte[] initializer = Convert.FromBase64String("CAg6iQEKHQoFc2hhcGUSA2ZjMSIPQ29uc3RhbnRPZlNoYXBlEglzeW50aGV0aWMqEAgCEAc4ATiAAUIFc2hhcGVaHgoEZGF0YRIWChQIARIQCgIIAQoCCAMKAghwCgIIcFoTCgVzaGFwZRIKCggIBxIECgIIAmIWCgNmYzESDwoNCAESCQoCCAEKAwiAAUICEA0=");
        byte[] extraOutput = Convert.FromBase64String("CAg6qwEKHQoFc2hhcGUSA2ZjMSIPQ29uc3RhbnRPZlNoYXBlCh0KBXNoYXBlEgNhdXgiD0NvbnN0YW50T2ZTaGFwZRIJc3ludGhldGljKhAIAhAHOAE4gAFCBXNoYXBlWh4KBGRhdGESFgoUCAESEAoCCAEKAggDCgIIcAoCCHBiFgoDZmMxEg8KDQgBEgkKAggBCgMIgAFiFgoDYXV4Eg8KDQgBEgkKAggBCgMIgAFCAhAN");
        byte[] wrongOutputType = Convert.FromBase64String("CAg6lQEKHwoFc2hhcGUSBXZhbHVlIg9Db25zdGFudE9mU2hhcGUKHQoFdmFsdWUSA2ZjMSIEQ2FzdCoJCgJ0bxgGoAECEglzeW50aGV0aWMqEAgCEAc4ATiAAUIFc2hhcGVaHgoEZGF0YRIWChQIARIQCgIIAQoCCAMKAghwCgIIcGIWCgNmYzESDwoNCAYSCQoCCAEKAwiAAUICEA0=");
        var loaded = SFaceProvider.OpenSession(initializer, validateSignature: true);
        ModelMetadata compatible;
        using (loaded.Resource)
        {
            assert(loaded.Status == ProviderStatus.Ready && loaded.Resource is not null,
                "A graph input with a default initializer does not count as a required input.");
            compatible = (await SFaceProvider.ReadMetadata(loaded.Resource!, default)).Value!;
            assert(compatible.Inputs is [{ Name: "data" }] && compatible.OverridableInitializers is ["shape"] &&
                compatible.Outputs is [{ Name: "fc1" }], "Native metadata separates the initializer from the required input and output.");
            // Execute only the synthetic graph, without overriding its initializer.
            var session = (Microsoft.ML.OnnxRuntime.InferenceSession)loaded.Resource!;
            using var tensor = Microsoft.ML.OnnxRuntime.OrtValue.CreateTensorValueFromMemory(
                new float[3 * 112 * 112], [1L, 3L, 112L, 112L]);
            using var options = new Microsoft.ML.OnnxRuntime.RunOptions();
            using var result = session.Run(options, ["data"], [tensor], ["fc1"]);
            assert(result.Single().GetTensorDataAsSpan<float>().Length == 128,
                "The default shape initializer supplies the original 128 elements.");
        }
        assert(compatible.IsSFaceCompatible && compatible.OverridableInitializers is ["shape"],
            "Initializer metadata survives native disposal.");

        foreach (var (graph, reason) in ((byte[] Graph, string Reason)[])[(extraOutput, "OutputCount"), (wrongOutputType, "OutputType")])
        {
            var report = new SFaceLoadReport();
            var rejected = SFaceProvider.OpenSession(graph, validateSignature: true, report: report);
            using (rejected.Resource)
                assert(rejected is { Status: ProviderStatus.IncompatibleSignature, Resource: null } &&
                    report.Metadata?.IsSFaceCompatible == false && report.SignatureErrors is [var found] && found == reason &&
                    report.Duration("RejectedSessionClosure") is not null && report.RejectedSessionCloseError is null,
                    "Rejected native sessions retain observed metadata and report their exact signature failure after disposal.");
        }

        string path = Path.Combine(directory, "sface-diagnostic-synthetic.onnx");
        await File.WriteAllBytesAsync(path, wrongOutputType);
        var descriptor = new ProviderDescriptor("test", "1", "constant", Convert.ToHexString(SHA256.HashData(wrongOutputType)),
            wrongOutputType.Length, 1);
        using var output = new StringWriter();
        int exitCode = await SFaceDiagnostic.RunAsync(path, true, output, descriptor);
        using var json = JsonDocument.Parse(output.ToString());
        var root = json.RootElement;
        assert(exitCode == 3 && root.GetProperty("ExitCode").GetInt32() == 3 &&
            root.GetProperty("SessionOpened").GetBoolean() && !root.GetProperty("SessionAccepted").GetBoolean() &&
            root.GetProperty("LogSeverity").GetString() == "Warning" &&
            root.GetProperty("Metadata").GetProperty("Outputs")[0].GetProperty("ElementType").GetString() == "Int32" &&
            root.GetProperty("ExpectedSignature").GetProperty("Output").GetProperty("ElementType").GetString() == "Float" &&
            root.GetProperty("SignatureErrors")[0].GetString() == "OutputType" &&
            root.GetProperty("RejectedSessionClosureMilliseconds").ValueKind == JsonValueKind.Number &&
            root.GetProperty("Closure").GetString() == "Closed" && !output.ToString().Contains(directory, StringComparison.Ordinal),
            "An incompatible diagnostic reports expected and detached observed ports, timings and a sanitized exit.");

        output.GetStringBuilder().Clear();
        exitCode = await SFaceDiagnostic.RunAsync(path + ".missing", false, output, descriptor);
        using var absent = JsonDocument.Parse(output.ToString());
        root = absent.RootElement;
        assert(exitCode == 2 && root.GetProperty("ExitCode").GetInt32() == 2 &&
            root.GetProperty("Status").GetString() == "Missing" && root.GetProperty("Closure").GetString() == "Closed" &&
            root.GetProperty("ModelVerificationMilliseconds").ValueKind == JsonValueKind.Number &&
            root.GetProperty("SessionCreationMilliseconds").ValueKind == JsonValueKind.Null &&
            root.GetProperty("Metadata").ValueKind == JsonValueKind.Null,
            "A later missing file report has no stale signature or unexecuted native timings.");

        await File.WriteAllBytesAsync(path, initializer);
        var validDescriptor = new ProviderDescriptor("test", "1", "constant", Convert.ToHexString(SHA256.HashData(initializer)),
            initializer.Length, 1);
        foreach (bool warnings in (bool[])[false, true])
        {
            output.GetStringBuilder().Clear();
            exitCode = await SFaceDiagnostic.RunAsync(path, warnings, output, validDescriptor);
            using var success = JsonDocument.Parse(output.ToString());
            var result = success.RootElement;
            double openMs = result.GetProperty("SessionCreationMilliseconds").GetDouble();
            assert(exitCode == 0 && result.GetProperty("ExitCode").GetInt32() == 0 &&
                result.GetProperty("SessionAccepted").GetBoolean() && result.GetProperty("SignatureCompatible").GetBoolean() &&
                result.GetProperty("OverridableInitializerCount").GetInt32() == 1 &&
                result.GetProperty("Closure").GetString() == "Closed" &&
                result.GetProperty("RejectedSessionClosureMilliseconds").ValueKind == JsonValueKind.Null,
                "The accepted graph closes its owned session in both logging modes.");
            Console.WriteLine(FormattableString.Invariant($"R3a synthetic SFace | warnings={warnings} open_ms={openMs:F3}"));
        }

        var inspectionError = new IOException("Synthetic inspection failure.");
        var closeError = new InvalidOperationException("Synthetic close failure.");
        foreach (bool failCleanup in (bool[])[false, true])
        {
            var handle = new Handle(() => { if (failCleanup) throw closeError; });
            var report = new SFaceLoadReport();
            Exception? observed = null;
            try { SFaceProvider.InspectSession(handle, () => throw inspectionError, report); }
            catch (Exception ex) { observed = ex; }
            assert(handle.Disposals == 1 && report.FailedPhase == "MetadataInspection" &&
                (failCleanup
                    ? observed is AggregateException aggregate && aggregate.InnerExceptions.SequenceEqual([inspectionError, closeError]) &&
                        report.RejectedSessionCloseError == nameof(InvalidOperationException)
                    : ReferenceEquals(observed, inspectionError) && report.RejectedSessionCloseError is null),
                "Inspection and cleanup preserve the original exceptions in order and release exactly once.");
        }
    }

    /// <summary>Checks descriptor invariants and rejects lifecycle states returned by derived providers.</summary>
    private static async Task CheckDescriptorAsync(ProviderDescriptor descriptor, Action<bool, string> assert)
    {
        string digest = descriptor.Sha256;
        Action[] invalid = [
            () => _ = new ProviderDescriptor("", "1", "model", digest, 1, 1),
            () => _ = new ProviderDescriptor("test", "1/variant", "model", digest, 1, 1),
            () => _ = new ProviderDescriptor("test", "", "model", digest, 1, 1),
            () => _ = new ProviderDescriptor("test", "1", "folder/model", digest, 1, 1),
            () => _ = new ProviderDescriptor("test", "1", "model@key", digest, 1, 1),
            () => _ = new ProviderDescriptor("test", "1", "model", new string('z', 64), 1, 1),
            () => _ = new ProviderDescriptor("test", "1", "model", digest[..^1], 1, 1),
            () => _ = new ProviderDescriptor("test", "1", "model", digest, 0, 1),
            () => _ = new ProviderDescriptor("test", "1", "model", digest, -1, 1),
            () => _ = new ProviderDescriptor("test", "1", "model", digest, int.MaxValue, 1),
            () => _ = new ProviderDescriptor("test", "1", "model", digest, 1, 0),
        ];
        foreach (var construct in invalid)
        {
            bool rejected = false;
            try { construct(); }
            catch (ArgumentException) { rejected = true; }
            assert(rejected, "Invalid descriptors are rejected at construction.");
        }
        var uppercase = new ProviderDescriptor(descriptor.Provider, descriptor.ImplementationVersion, descriptor.Model,
            digest.ToUpperInvariant(), descriptor.ModelBytes, descriptor.ContractVersion);
        assert(uppercase == descriptor && uppercase.Identity == descriptor.Identity &&
            typeof(ProviderDescriptor).GetProperties().All(property => !property.CanWrite),
            "Digest normalization is canonical and record copies cannot bypass validation.");

        ProviderLoad[] invalidLoads = [new(ProviderStatus.Closed), new(ProviderStatus.NotInitialized),
            new((ProviderStatus)999, new Handle()), new(ProviderStatus.Missing, new Handle()), new(ProviderStatus.Ready)];
        foreach (var load in invalidLoads)
        {
            var handle = new Handle();
            int attempts = 0;
            await using var test = new FakeProvider(descriptor, () =>
                Task.FromResult(++attempts == 1 ? load : new ProviderLoad(ProviderStatus.Ready, handle)));
            assert(await FailureAsync(test.InitializeAsync()) is InvalidOperationException &&
                test.Status == ProviderStatus.NotInitialized &&
                (load.Resource is not Handle rejectedResource || rejectedResource.Disposals == 1) &&
                await test.InitializeAsync() == ProviderStatus.Ready,
                "Invalid loader outcomes leave the provider retryable and release rejected resources.");
        }
    }

    /// <summary>Controls completion of a native-style load that ignores cancellation.</summary>
    private static async Task CheckCancellationAsync(ProviderDescriptor descriptor, bool cancelAndClose, Action<bool, string> assert)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var abandoned = new Handle();
        var fresh = new Handle();
        int attempts = 0;
        await using var provider = new FakeProvider(descriptor, async () =>
        {
            if (++attempts != 1) return new(ProviderStatus.Ready, fresh);
            entered.TrySetResult();
            await release.Task.WaitAsync(Limit);
            return new(ProviderStatus.Ready, abandoned);
        });
        var attempt = provider.InitializeAsync(cancellation.Token);
        await entered.Task.WaitAsync(Limit);
        cancellation.Cancel();
        var closing = cancelAndClose ? provider.DisposeAsync().AsTask() : null;
        release.TrySetResult();
        if (closing is not null)
        {
            assert(await attempt.WaitAsync(Limit) == ProviderStatus.Closed && provider.Status == ProviderStatus.Closed,
                "Shutdown prevents publication even when startup also receives cancellation.");
            await closing.WaitAsync(Limit);
        } else {
            assert(await FailureAsync(attempt) is OperationCanceledException && provider.Status == ProviderStatus.NotInitialized,
                "A resource returned after cancellation is never published.");
            assert(await provider.InitializeAsync().WaitAsync(Limit) == ProviderStatus.Ready && attempts == 2,
                "Startup can be retried after cancellation.");
        }
        assert(abandoned.Disposals == 1, "The abandoned resource is released exactly once.");
    }

    /// <summary>Proves that blocking cleanup cannot hold the state lock and that all callers observe the same failure.</summary>
    private static async Task CheckThrowingShutdownAsync(ProviderDescriptor descriptor, Action<bool, string> assert)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("Synthetic cleanup failure.");
        var handle = new Handle(() =>
        {
            entered.TrySetResult();
            release.Task.WaitAsync(Limit).GetAwaiter().GetResult();
            throw failure;
        });
        var provider = new FakeProvider(descriptor, () => Task.FromResult(new ProviderLoad(ProviderStatus.Ready, handle)));
        await provider.InitializeAsync().WaitAsync(Limit);
        var first = Task.Run(() => provider.DisposeAsync().AsTask());
        await entered.Task.WaitAsync(Limit);
        Task? second = null;
        try
        {
            var captured = await Task.Run(() => (provider.Status, provider.DisposeAsync())).WaitAsync(Limit);
            second = captured.Item2.AsTask();
            assert(captured.Status == ProviderStatus.Closed && !second.IsCompleted,
                "Closure state and the shared task are accessible while provider code blocks.");
            assert(ReferenceEquals(second, provider.DisposeAsync().AsTask()), "Concurrent closers obtain the same task.");
        }
        finally { release.TrySetResult(); }
        assert(ReferenceEquals(await FailureAsync(first), failure) &&
            ReferenceEquals(await FailureAsync(second!), failure) && handle.Disposals == 1,
            "The original cleanup exception reaches every closer and cleanup runs exactly once.");
    }

    /// <summary>Simulates modification and truncation between stream observation and completion without filesystem races.</summary>
    private static async Task CheckVerificationRacesAsync(byte[] model, ProviderDescriptor descriptor, Action<bool, string> assert)
    {
        DateTime stamp = DateTime.UnixEpoch;
        using var modified = new ControlledStream(model, () => stamp = stamp.AddSeconds(1));
        assert((await VerifiedModel.VerifyAsync(modified, () => (model.Length, stamp), descriptor, default)).Status == ProviderStatus.Changed,
            "A metadata change at the read boundary invalidates otherwise correct bytes.");
        using var truncated = new ControlledStream(model, () => { });
        truncated.BeforeRead = () => truncated.SetLength(1);
        assert((await VerifiedModel.VerifyAsync(truncated, () => (model.Length, DateTime.UnixEpoch), descriptor, default)).Status == ProviderStatus.Truncated,
            "An early EOF after a matching length observation is classified as truncation.");
    }

    /// <summary>Returns a bounded operation's exception without treating successful completion as a failure.</summary>
    private static async Task<Exception?> FailureAsync(Task task)
    {
        try { await task.WaitAsync(Limit); }
        catch (Exception ex) { return ex; }
        return null;
    }

    /// <summary>Runs a deterministic action immediately before the first controlled read.</summary>
    private sealed class ControlledStream(byte[] bytes, Action beforeRead) : MemoryStream((byte[])bytes.Clone())
    {
        internal Action? BeforeRead { get; set; } = beforeRead;

        /// <summary>Mutates the simulated resource before transferring its bytes.</summary>
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var action = BeforeRead;
            BeforeRead = null;
            action?.Invoke();
            return base.ReadAsync(buffer, cancellationToken);
        }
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
    private sealed class Handle(Action? release = null) : IDisposable
    {
        internal int Disposals { get; private set; }

        /// <summary>Records one release.</summary>
        public void Dispose()
        {
            Disposals++;
            release?.Invoke();
        }
    }
}
