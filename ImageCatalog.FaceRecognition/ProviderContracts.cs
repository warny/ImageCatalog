namespace ImageCatalog.FaceRecognition;

/// <summary>Identifies a provider and a pinned local model without including machine-specific information.</summary>
public sealed record ProviderDescriptor(string Provider, string ImplementationVersion, string Model,
    string Sha256, int ModelBytes, int ContractVersion)
{
    public string Identity => FormattableString.Invariant($"{Provider}/{Model}@{Sha256}/implementation={ImplementationVersion}/contract={ContractVersion}");
}

/// <summary>Reports a technical outcome without including paths or native exception messages.</summary>
public enum ProviderStatus
{
    NotConfigured, NotInitialized, Ready, InvalidPath, Missing, AccessDenied, WrongSize,
    Truncated, Changed, WrongHash, ReadError, IncompatibleModel, NativeUnavailable, Closed
}

/// <summary>Provides explicit, retryable initialization and owns all native resources until disposal.</summary>
/// <remarks>Initialization calls are serialized. Cancellation may wait for native work to finish.
/// After disposal, initialization reports Closed. No session or inference objects escape the provider.</remarks>
public interface ILocalFaceProvider : IAsyncDisposable
{
    ProviderDescriptor Descriptor { get; }
    ProviderStatus Status { get; }
    /// <summary>Starts or reuses the provider, returning a diagnostic for an expected installation failure.</summary>
    Task<ProviderStatus> InitializeAsync(CancellationToken cancellationToken = default);
}

/// <summary>Transfers ownership of a successfully opened resource to the provider.</summary>
public readonly record struct ProviderLoad(ProviderStatus Status, IDisposable? Resource = null);
