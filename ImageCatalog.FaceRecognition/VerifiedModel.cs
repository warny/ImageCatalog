using System.Security.Cryptography;

namespace ImageCatalog.FaceRecognition;

/// <summary>Bounds the bytes that a provider may load independently of the model's declared size.</summary>
public sealed class ModelReadPolicy
{
    public static ModelReadPolicy Default { get; } = new(64 * 1024 * 1024);

    /// <summary>Defines an explicit positive allocation limit.</summary>
    public ModelReadPolicy(int maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumBytes, Array.MaxLength);
        MaximumBytes = maximumBytes;
    }

    public int MaximumBytes { get; }
}

/// <summary>Reads an explicitly configured model with bounded memory and content verification.</summary>
public static class VerifiedModel
{
    /// <summary>Opens a local filesystem path, resolving relative paths only against an explicit absolute base.</summary>
    public static async Task<(ProviderStatus Status, byte[]? Bytes)> ReadAsync(
        string? path, string? baseDirectory, ProviderDescriptor descriptor, CancellationToken token, ModelReadPolicy? policy = null)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return (ProviderStatus.NotConfigured, null);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (descriptor.ModelBytes > (policy ?? ModelReadPolicy.Default).MaximumBytes)
            return (ProviderStatus.WrongSize, null);
        try
        {
            if ((Uri.TryCreate(path, UriKind.Absolute, out var uri) && (!uri.IsFile || path.StartsWith("file:", StringComparison.OrdinalIgnoreCase))) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) ||
                (!Path.IsPathFullyQualified(path) && (baseDirectory is null || !Path.IsPathFullyQualified(baseDirectory) || Path.IsPathRooted(path))))
                return (ProviderStatus.InvalidPath, null);
            string full = Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : Path.GetFullPath(path, baseDirectory!);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.StartsWith("//", StringComparison.Ordinal))
                return (ProviderStatus.InvalidPath, null);
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await VerifyAsync(stream, () => Observe(full), descriptor, token).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return (ProviderStatus.Missing, null); }
        catch (DirectoryNotFoundException) { return (ProviderStatus.Missing, null); }
        catch (UnauthorizedAccessException) { return (ProviderStatus.AccessDenied, null); }
        catch (ArgumentException) { return (ProviderStatus.InvalidPath, null); }
        catch (NotSupportedException) { return (ProviderStatus.InvalidPath, null); }
        catch (IOException) { return (ProviderStatus.ReadError, null); }
    }

    /// <summary>Observes the exposed file length and timestamp without opening its data again.</summary>
    private static (long Length, DateTime Modified)? Observe(string full)
    {
        var current = new FileInfo(full);
        return current.Exists ? (current.Length, current.LastWriteTimeUtc) : null;
    }

    /// <summary>Reads exactly the pinned size and hashes the same bytes supplied to the engine.</summary>
    internal static async Task<(ProviderStatus Status, byte[]? Bytes)> VerifyAsync(Stream stream,
        Func<(long Length, DateTime Modified)?> observe, ProviderDescriptor descriptor, CancellationToken token)
    {
        long initialSize = stream.Length;
        if (initialSize < descriptor.ModelBytes) return (ProviderStatus.Truncated, null);
        if (initialSize != descriptor.ModelBytes) return (ProviderStatus.WrongSize, null);
        var before = observe();
        if (before?.Length != initialSize) return (ProviderStatus.Changed, null);
        var bytes = new byte[descriptor.ModelBytes];
        try { await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false); }
        catch (EndOfStreamException) { return (ProviderStatus.Truncated, null); }
        if (stream.Length != initialSize || observe() != before) return (ProviderStatus.Changed, null);
        token.ThrowIfCancellationRequested();
        return Convert.ToHexString(SHA256.HashData(bytes)).Equals(descriptor.Sha256, StringComparison.OrdinalIgnoreCase)
            ? (ProviderStatus.Ready, bytes) : (ProviderStatus.WrongHash, null);
    }
}
