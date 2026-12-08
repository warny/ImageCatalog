namespace ImageCatalog.FaceRecognition;

/// <summary>Identifies a provider and a pinned local model without including machine-specific information.</summary>
public sealed record ProviderDescriptor
{
    internal const int MaximumModelBytes = 64 * 1024 * 1024;

    /// <summary>Validates identifiers, versions and resource bounds before a descriptor can be used.</summary>
    public ProviderDescriptor(string provider, string implementationVersion, string model,
        string sha256, int modelBytes, int contractVersion)
    {
        Provider = ValidateToken(provider, nameof(provider));
        ImplementationVersion = ValidateToken(implementationVersion, nameof(implementationVersion));
        Model = ValidateToken(model, nameof(model));
        ArgumentNullException.ThrowIfNull(sha256);
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Expected 64 hexadecimal SHA-256 digits.", nameof(sha256));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(modelBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(modelBytes, MaximumModelBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(contractVersion);
        Sha256 = sha256.ToLowerInvariant();
        ModelBytes = modelBytes;
        ContractVersion = contractVersion;
    }

    public string Provider { get; }
    public string ImplementationVersion { get; }
    public string Model { get; }
    public string Sha256 { get; }
    public int ModelBytes { get; }
    public int ContractVersion { get; }

    public string Identity => FormattableString.Invariant($"{Provider}/{Model}@{Sha256}/implementation={ImplementationVersion}/contract={ContractVersion}");

    /// <summary>Excludes identity separators, paths, whitespace and empty tokens.</summary>
    private static string ValidateToken(string token, string parameter)
    {
        ArgumentNullException.ThrowIfNull(token, parameter);
        if (token.Length == 0 || !char.IsAsciiLetterOrDigit(token[0]) ||
            !token.All(value => char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '-'))
            throw new ArgumentException("Expected an ASCII identifier starting with a letter or digit.", parameter);
        return token;
    }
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
