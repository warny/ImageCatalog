using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Interop;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Uses the native cache as a provisional source even when the Shell reports high quality.</summary>
public sealed class WindowsThumbnailProvider : IThumbnailProvider<BitmapSource>
{
    /// <inheritdoc />
    public ThumbnailResult<BitmapSource>? Read(ThumbnailRequest request, CancellationToken token)
    {
        if (WindowsThumbnailCache.Read(request.Path, token) is not { } entry) return null;
        return BitmapThumbnailDecoder.Result(entry.Bitmap, request, ThumbnailSource.WindowsCache, ThumbnailQuality.Preview)
            with { LowQuality = entry.LowQuality };
    }
}
