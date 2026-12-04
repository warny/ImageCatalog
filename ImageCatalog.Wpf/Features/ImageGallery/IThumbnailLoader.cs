using System.Runtime.CompilerServices;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Asynchronously loads a display thumbnail independently of its pixel representation.</summary>
public interface IThumbnailLoader<TThumbnail> where TThumbnail : class
{
    /// <summary>Returns a thumbnail or propagates a file or decode error.</summary>
    Task<TThumbnail> LoadAsync(string path, CancellationToken token);

    /// <summary>Publishes progressively sharper rasters for a visible image.</summary>
    async IAsyncEnumerable<ThumbnailResult<TThumbnail>> StreamAsync(string path, [EnumeratorCancellation] CancellationToken token)
    {
        var pixels = await LoadAsync(path, token).ConfigureAwait(false);
        yield return new(new(path, new(0, 0)), pixels, 0, 0, 0, ThumbnailSource.Original, ThumbnailQuality.Final);
    }

    /// <summary>Changes or refreshes the directory associated with the display request.</summary>
    void OpenDirectory(string? directory, IReadOnlyList<string>? originals = null, bool refresh = false) { }

    /// <summary>Evicts rasters for originals that changed, including changes with an identical stamp.</summary>
    void InvalidateOriginals(Predicate<string> affected) { }
}
