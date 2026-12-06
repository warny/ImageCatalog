using ImageCatalog.Core;

namespace ImageCatalog.Index;

/// <summary>Defers native model initialization until a catalog and XMP cache miss.</summary>
public sealed class LazyCatalogDetector<T>(Func<T> create) : IFaceDetector, IDisposable where T : IFaceDetector, IDisposable
{
    private readonly Lazy<T> model = new(create);

    /// <inheritdoc />
    public Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return model.Value.DetectAsync(path, token);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (model.IsValueCreated) model.Value.Dispose();
    }
}
