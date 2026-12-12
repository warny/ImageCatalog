using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Formats;

namespace ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

/// <summary>Decodes a proportionally sized WIC raster and applies the input file's own orientation.</summary>
internal static class BitmapThumbnailDecoder
{
    private const int LongEdge = 384;

    /// <summary>Wraps a detached bitmap with its request, provenance and cache cost.</summary>
    internal static ThumbnailResult<BitmapSource> Result(BitmapSource bitmap, ThumbnailRequest request,
        ThumbnailSource source, ThumbnailQuality quality, SourceStamp? external = null)
    {
        long stride = ((long)bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 31) / 32 * 4;
        return new(request, bitmap, bitmap.PixelWidth, bitmap.PixelHeight, stride * bitmap.PixelHeight, source, quality, external);
    }

    /// <summary>Reads the current original through a read-only stream and verifies its stamp around decoding.</summary>
    internal static ThumbnailResult<BitmapSource> ReadOriginal(ThumbnailRequest request, CancellationToken token, int longEdge = LongEdge, bool boundOriginal = false)
    {
        if (SourceStamp.Read(request.Path) != request.Stamp) throw new ThumbnailSourceChangedException(request.Path);
        using var stream = File.OpenRead(request.Path);
        BitmapSource bitmap;
        int orientation;
        try { bitmap = Decode(stream, Path.GetExtension(request.Path), token, out orientation, longEdge: longEdge, boundOriginal: boundOriginal); }
        catch (FileFormatException ex) { throw new InvalidDataException(ex.Message, ex); }
        if (SourceStamp.Read(request.Path) != request.Stamp) throw new ThumbnailSourceChangedException(request.Path);
        return Result(bitmap, request, ThumbnailSource.Original, ThumbnailQuality.Final) with { OriginalOrientation = orientation };
    }

    /// <summary>Decodes a bounded external preview using only its own EXIF orientation.</summary>
    internal static ThumbnailResult<BitmapSource> ReadSubDirectory(Stream stream, string path, ThumbnailRequest request, SourceStamp stamp,
        CancellationToken token)
    {
        try { return Result(Decode(stream, Path.GetExtension(path), token, out _, external: true), request, ThumbnailSource.SubDirectoryCache, ThumbnailQuality.Preview, stamp); }
        catch (FileFormatException ex) { throw new InvalidDataException(ex.Message, ex); }
    }

    /// <summary>Reads frame dimensions before decoding to a bounded size and detaches the image from its stream.</summary>
    private static BitmapSource Decode(Stream stream, string extension, CancellationToken token, out int orientation, bool external = false, int longEdge = LongEdge, bool boundOriginal = false)
    {
        orientation = PhotoOrientation.Read(stream, extension);
        token.ThrowIfCancellationRequested();
        // Delay pixel loading while inspecting the first frame's dimensions.
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        if (external && (width <= 0 || height <= 0 || width > 4096 || height > 4096 ||
            (long)width * height > 4_000_000))
            throw new InvalidDataException("Dimensions de la miniature externe hors limites.");
        if (boundOriginal && (width <= 0 || height <= 0 || (long)width * height > 64_000_000))
            throw new InvalidDataException("Dimensions de l’original hors des limites de la galerie.");
        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = stream;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (width >= height) bitmap.DecodePixelWidth = int.Min(width, longEdge);
        else bitmap.DecodePixelHeight = int.Min(height, longEdge);
        bitmap.EndInit();
        token.ThrowIfCancellationRequested();
        BitmapSource result = orientation == 1 ? bitmap : Orient(bitmap, orientation);
        result.Freeze();
        return result;
    }

    /// <summary>Applies EXIF orientation to the bounded raster and creates a detached WPF bitmap.</summary>
    private static BitmapSource Orient(BitmapSource bitmap, int orientation)
    {
        // Normalize to packed BGRA so the same four-byte pixel can be copied without channel conversion.
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        int width = converted.PixelWidth;
        int height = converted.PixelHeight;
        var pixels = new uint[checked(width * height)];
        converted.CopyPixels(pixels, width * sizeof(uint), 0);
        var (rotated, targetWidth, targetHeight) = ThumbnailOrientation.Apply(pixels, width, height, orientation);
        return BitmapSource.Create(targetWidth, targetHeight, 96, 96, PixelFormats.Bgra32, null,
            rotated, targetWidth * sizeof(uint));
    }
}
