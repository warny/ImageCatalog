using Microsoft.ML.OnnxRuntime;

namespace ImageCatalog.FaceRecognition.SFace;

/// <summary>Validates an optional OpenCV Zoo SFace model and owns a reusable CPU session.</summary>
public sealed class SFaceProvider : LocalFaceProvider, IFaceRepresentationProvider
{
    private readonly string? path;
    private readonly string? baseDirectory;
    private readonly SFaceLoadReport? report;
    private readonly bool warnings;

    /// <summary>Creates a CPU provider for the pinned model with session-local logging.</summary>
    public SFaceProvider(string? path = null, string? baseDirectory = null)
        : this(path, baseDirectory, false, ModelDescriptor, null) { }

    /// <summary>Allows a single diagnostic attempt to capture detached observations, including for synthetic fixtures.</summary>
    internal SFaceProvider(string? path, string? baseDirectory, bool warnings, ProviderDescriptor descriptor, SFaceLoadReport? report)
        : base(descriptor)
    {
        (this.path, this.baseDirectory, this.warnings, this.report) = (path, baseDirectory, warnings, report);
    }

    public static ProviderDescriptor ModelDescriptor { get; } = new("opencv-sface", "2",
        "face_recognition_sface_2021dec.onnx", "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79",
        38696353, 1, 128);

    /// <summary>Computes a representation from one aligned RGB image in channel-first layout.</summary>
    public Task<OperationResult<IReadOnlyList<float>>> RepresentAsync(float[] rgb, CancellationToken token = default) =>
        ExecuteAsync((resource, cancellation) => RunRepresentation((InferenceSession)resource, rgb, cancellation), token);

    /// <summary>Copies the 128 floats before releasing native outputs and the session reservation.</summary>
    private static ValueTask<OperationResult<IReadOnlyList<float>>> RunRepresentation(
        InferenceSession session, float[] rgb, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (rgb.Length != 3 * 112 * 112)
            return ValueTask.FromResult(OperationResult<IReadOnlyList<float>>.Failure(OperationStatus.InvalidInput));
        try
        {
            using var input = OrtValue.CreateTensorValueFromMemory(rgb, [1L, 3L, 112L, 112L]);
            using var options = new RunOptions();
            using var output = session.Run(options, ["data"], [input], ["fc1"]);
            var values = output.Single().GetTensorDataAsSpan<float>().ToArray();
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ModelDescriptor.IsValidRepresentation(values)
                ? OperationResult<IReadOnlyList<float>>.Success(Array.AsReadOnly(values))
                : OperationResult<IReadOnlyList<float>>.Failure(OperationStatus.IncompatibleOutput));
        }
        catch (OnnxRuntimeException)
        {
            return ValueTask.FromResult(OperationResult<IReadOnlyList<float>>.Failure(OperationStatus.NativeError));
        }
    }

    /// <summary>Reads model signatures after a successful initialization without running inference.</summary>
    public Task<OperationResult<ModelMetadata>> ReadMetadataAsync(CancellationToken cancellationToken = default) =>
        ExecuteAsync(ReadMetadata, cancellationToken);

    /// <summary>Copies native metadata and translates only expected native failures.</summary>
    internal static ValueTask<OperationResult<ModelMetadata>> ReadMetadata(IDisposable resource, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return ValueTask.FromResult(OperationResult<ModelMetadata>.Success(new((InferenceSession)resource))); }
        catch (OnnxRuntimeException) { return ValueTask.FromResult(OperationResult<ModelMetadata>.Failure(OperationStatus.NativeError)); }
    }

    /// <summary>Checks the resource before scheduling native initialization off the calling thread.</summary>
    protected override async Task<ProviderLoad> LoadAsync(CancellationToken cancellationToken)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        (ProviderStatus Status, byte[]? Bytes) verified;
        try
        {
            verified = await VerifiedModel.ReadAsync(path, baseDirectory, Descriptor, cancellationToken, ModelReadPolicy.Default).ConfigureAwait(false);
            if (report is not null) report.Verification = verified.Status;
        }
        catch
        {
            if (report is not null) report.FailedPhase = "ModelVerification";
            throw;
        }
        finally { report?.SetDuration("ModelVerification", timer.Elapsed.TotalMilliseconds); }

        return verified.Bytes is { } bytes
            ? await Task.Run(() => OpenSession(bytes, validateSignature: true, warnings: warnings, report: report), cancellationToken).ConfigureAwait(false)
            : new(verified.Status);
    }

    /// <summary>Separates runtime setup, session creation, inspection and rejected-session cleanup.</summary>
    internal static ProviderLoad OpenSession(byte[] bytes, bool validateSignature = false, bool warnings = false, SFaceLoadReport? report = null)
    {
        SessionOptions options;
        try { options = Measure(report, "SessionOptions", () => CreateOptions(warnings)); }
        catch (Exception ex) when (IsRuntimeUnavailable(ex))
        {
            return new(ProviderStatus.NativeUnavailable);
        }

        InferenceSession? session = null;
        ProviderStatus status = ProviderStatus.Ready;
        try
        {
            try
            {
                session = Measure(report, "SessionCreation", () => new InferenceSession(bytes, options));
                if (report is not null) report.SessionOpened = true;
            }
            catch (OnnxRuntimeException) { status = ProviderStatus.IncompatibleModel; }
            catch (Exception ex) when (IsRuntimeUnavailable(ex)) { status = ProviderStatus.NativeUnavailable; }
        }
        catch (Exception creationError)
        {
            try { CloseOptions(options, report); }
            catch (Exception releaseError) { throw new AggregateException(creationError, releaseError); }
            throw;
        }

        try { CloseOptions(options, report); }
        catch (Exception optionsError) when (session is not null)
        {
            try { ReleaseRejected(session, report); }
            catch (Exception releaseError) { throw new AggregateException(optionsError, releaseError); }
            throw;
        }
        if (session is null) return new(status);
        if (!validateSignature) return new(ProviderStatus.Ready, session);
        return InspectSession(session, () => new ModelMetadata(session), report);
    }

    /// <summary>Releases options without conflating disposal and runtime loading failures.</summary>
    private static void CloseOptions(SessionOptions options, SFaceLoadReport? report) =>
        Measure(report, "SessionOptionsClosure", () => { options.Dispose(); return true; });

    /// <summary>Creates single-threaded CPU session options while keeping logging local to the session.</summary>
    private static SessionOptions CreateOptions(bool warnings)
    {
        var options = new SessionOptions();
        try
        {
            options.IntraOpNumThreads = 1;
            options.InterOpNumThreads = 1;
            options.LogSeverityLevel = warnings ? OrtLoggingLevel.ORT_LOGGING_LEVEL_WARNING : OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
            return options;
        }
        catch (Exception setupError)
        {
            try { options.Dispose(); }
            catch (Exception releaseError) { throw new AggregateException(setupError, releaseError); }
            throw;
        }
    }

    /// <summary>Transfers compatible sessions and disposes rejected sessions exactly once, preserving both errors when necessary.</summary>
    internal static ProviderLoad InspectSession(IDisposable session, Func<ModelMetadata> inspect, SFaceLoadReport? report)
    {
        try
        {
            var metadata = Measure(report, "MetadataInspection", inspect);
            if (report is not null) report.Metadata = metadata;
            var errors = Measure(report, "SignatureValidation", metadata.ValidateSignature);
            if (report is not null) report.SignatureErrors = errors;
            if (errors.Count == 0) return new(ProviderStatus.Ready, session);
        }
        catch (Exception inspectionError)
        {
            try { ReleaseRejected(session, report); }
            catch (Exception releaseError) { throw new AggregateException(inspectionError, releaseError); }
            throw;
        }

        ReleaseRejected(session, report);
        return new(ProviderStatus.IncompatibleSignature);
    }

    /// <summary>Records the cleanup outcome separately from the original failure.</summary>
    private static void ReleaseRejected(IDisposable session, SFaceLoadReport? report)
    {
        try
        {
            Measure(report, "RejectedSessionClosure", () => { session.Dispose(); return true; });
        }
        catch (Exception ex)
        {
            if (report is not null) report.RejectedSessionCloseError = ex.GetType().Name;
            throw;
        }
    }

    /// <summary>Measures an executed phase and records the first failure without exposing exception contents.</summary>
    private static T Measure<T>(SFaceLoadReport? report, string phase, Func<T> action)
    {
        if (report is null) return action();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try { return action(); }
        catch
        {
            report.FailedPhase ??= phase;
            throw;
        }
        finally { report.SetDuration(phase, timer.Elapsed.TotalMilliseconds); }
    }

    /// <summary>Recognizes runtime binding failures only during native setup.</summary>
    private static bool IsRuntimeUnavailable(Exception ex) =>
        ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException;
}
