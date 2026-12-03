namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Asynchronously loads a display thumbnail independently of its pixel representation.</summary>
public interface IThumbnailLoader<TThumbnail> where TThumbnail : class
{
    /// <summary>Returns a thumbnail or propagates a file or decode error.</summary>
    Task<TThumbnail> LoadAsync(string path, CancellationToken token);
}
