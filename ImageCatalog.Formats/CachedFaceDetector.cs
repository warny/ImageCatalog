using ImageCatalog.Core;

namespace ImageCatalog.Formats;

/// <summary>Reuses compatible XMP detections and initializes the detector only when inference is needed.</summary>
public sealed class CachedFaceDetector<T>(XmpFaceCache cache, string identity, Func<T> create,
    bool force = false, Action<string>? diagnostic = null) : IFaceDetector, IDisposable where T : IFaceDetector, IDisposable
{
    private readonly Lazy<T> detector = new(create);
    private int reused, inferred;
    public int Reused => Volatile.Read(ref reused);
    public int Inferred => Volatile.Read(ref inferred);

    /// <inheritdoc />
    public async Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!force)
        {
            try
            {
                if (await cache.ReadAsync(path, identity, token) is { } saved)
                {
                    Interlocked.Increment(ref reused);
                    return saved;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                diagnostic?.Invoke($"{path} : lecture du cache XMP : {ex.Message}");
            }
        }
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref inferred);
        return await detector.Value.DetectAsync(path, token);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (detector.IsValueCreated) detector.Value.Dispose();
    }
}
