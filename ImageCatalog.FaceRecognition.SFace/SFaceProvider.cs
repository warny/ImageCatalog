using Microsoft.ML.OnnxRuntime;

namespace ImageCatalog.FaceRecognition.SFace;

/// <summary>Validates an optional OpenCV Zoo SFace model and owns a reusable CPU session.</summary>
public sealed class SFaceProvider(string? path = null, string? baseDirectory = null) : LocalFaceProvider(ModelDescriptor)
{
    public static ProviderDescriptor ModelDescriptor { get; } = new("opencv-sface", "1",
        "face_recognition_sface_2021dec.onnx", "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79",
        38696353, 1);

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
        var (status, bytes) = await VerifiedModel.ReadAsync(path, baseDirectory, Descriptor, cancellationToken, ModelReadPolicy.Default).ConfigureAwait(false);
        return bytes is null ? new(status) :
            await Task.Run(() => OpenSession(bytes, validateSignature: true), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uses the CPU default and sanitizes native installation or model errors.</summary>
    internal static ProviderLoad OpenSession(byte[] bytes, bool validateSignature = false)
    {
        try
        {
            using var options = new SessionOptions();
            options.IntraOpNumThreads = 1;
            options.InterOpNumThreads = 1;
            InferenceSession session;
            try { session = new InferenceSession(bytes, options); }
            catch (OnnxRuntimeException) { return new(ProviderStatus.IncompatibleModel); }

            bool accepted = false;
            try
            {
                if (validateSignature && !new ModelMetadata(session).IsSFaceCompatible)
                    return new(ProviderStatus.IncompatibleSignature);
                accepted = true;
                return new(ProviderStatus.Ready, session);
            }
            finally
            {
                if (!accepted) session.Dispose();
            }
        }
        catch (OnnxRuntimeException) { return new(ProviderStatus.NativeUnavailable); }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or
            EntryPointNotFoundException or TypeInitializationException)
        {
            return new(ProviderStatus.NativeUnavailable);
        }
    }
}
