using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Composes the WPF thumbnail providers for the shared gallery and details views.</summary>
public sealed class ThumbnailLoader : IThumbnailLoader<BitmapSource>
{
    private readonly ProgressiveThumbnailService<BitmapSource> service = new(new WindowsThumbnailProvider(), new OriginalProvider());

    /// <inheritdoc />
    public Task<BitmapSource> LoadAsync(string path, CancellationToken token) => service.LoadAsync(path, token);

    /// <inheritdoc />
    public IAsyncEnumerable<ThumbnailResult<BitmapSource>> StreamAsync(string path, CancellationToken token) =>
        service.StreamAsync(path, token);

    /// <inheritdoc />
    public void OpenDirectory(string? directory) => service.SetNasProvider(directory is null ? null :
        new NasThumbnailProvider<BitmapSource>(directory, BitmapThumbnailDecoder.ReadNas));

    /// <summary>Supplies verified final rasters using the existing WPF decoding rules.</summary>
    private sealed class OriginalProvider : IThumbnailProvider<BitmapSource>
    {
        /// <inheritdoc />
        public ThumbnailResult<BitmapSource> Read(ThumbnailRequest request, CancellationToken token) =>
            BitmapThumbnailDecoder.ReadOriginal(request, token);
    }
}
