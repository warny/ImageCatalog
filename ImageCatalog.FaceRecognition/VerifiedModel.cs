using System.Security.Cryptography;

namespace ImageCatalog.FaceRecognition;

/// <summary>Reads an explicitly configured model with bounded memory and content verification.</summary>
public static class VerifiedModel
{
    private const int MaximumBytes = 64 * 1024 * 1024;

    /// <summary>Opens a local filesystem path, resolving relative paths only against an explicit absolute base.</summary>
    public static async Task<(ProviderStatus Status, byte[]? Bytes)> ReadAsync(
        string? path, string? baseDirectory, ProviderDescriptor descriptor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return (ProviderStatus.NotConfigured, null);
        if (descriptor.ModelBytes <= 0 || descriptor.ModelBytes > MaximumBytes)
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
            return await VerifyAsync(stream, full, descriptor, token).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return (ProviderStatus.Missing, null); }
        catch (DirectoryNotFoundException) { return (ProviderStatus.Missing, null); }
        catch (UnauthorizedAccessException) { return (ProviderStatus.AccessDenied, null); }
        catch (ArgumentException) { return (ProviderStatus.InvalidPath, null); }
        catch (NotSupportedException) { return (ProviderStatus.InvalidPath, null); }
        catch (IOException) { return (ProviderStatus.ReadError, null); }
    }

    /// <summary>Reads exactly the pinned size and hashes the same bytes supplied to the engine.</summary>
    private static async Task<(ProviderStatus Status, byte[]? Bytes)> VerifyAsync(FileStream stream, string full,
        ProviderDescriptor descriptor, CancellationToken token)
    {
        long initialSize = stream.Length;
        if (initialSize < descriptor.ModelBytes) return (ProviderStatus.Truncated, null);
        if (initialSize != descriptor.ModelBytes) return (ProviderStatus.WrongSize, null);
        var modified = File.GetLastWriteTimeUtc(full);
        var bytes = new byte[descriptor.ModelBytes];
        try { await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false); }
        catch (EndOfStreamException) { return (ProviderStatus.Truncated, null); }
        var current = new FileInfo(full);
        if (!current.Exists || stream.Length != initialSize || current.LastWriteTimeUtc != modified || current.Length != initialSize)
            return (ProviderStatus.Changed, null);
        token.ThrowIfCancellationRequested();
        return Convert.ToHexString(SHA256.HashData(bytes)).Equals(descriptor.Sha256, StringComparison.OrdinalIgnoreCase)
            ? (ProviderStatus.Ready, bytes) : (ProviderStatus.WrongHash, null);
    }
}
