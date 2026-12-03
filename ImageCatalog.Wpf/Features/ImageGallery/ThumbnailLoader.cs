using ImageCatalog.Wpf.Infrastructure;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Formats;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Uses WPF's image codecs with a two-decode limit and a 64 MiB image cache.</summary>
public sealed class ThumbnailLoader : IThumbnailLoader<BitmapSource>
{
    private const int LongEdge = 384;
    private readonly SemaphoreSlim slots = new(2);
    private readonly BoundedLruCache<(string, SourceStamp), BitmapSource> cache = new(64L * 1024 * 1024);

    /// <inheritdoc />
    public async Task<BitmapSource> LoadAsync(string path, CancellationToken token)
    {
        await slots.WaitAsync(token).ConfigureAwait(false);
        try { return await Task.Run(() => Load(path, token), token).ConfigureAwait(false); }
        finally { slots.Release(); }
    }

    /// <summary>Looks up the current file stamp and opens an uncached image read-only.</summary>
    private BitmapSource Load(string path, CancellationToken token)
    {
        var key = (path, SourceStamp.Read(path));
        if (cache.TryGet(key, out var cached)) return cached!;
        using var stream = File.OpenRead(path);
        BitmapSource bitmap;
        try { bitmap = Decode(stream, Path.GetExtension(path), token); }
        catch (FileFormatException ex) { throw new InvalidDataException(ex.Message, ex); }
        if (key.Item2 != SourceStamp.Read(path)) throw new IOException("Image modifiée pendant la lecture.");
        long stride = ((long)bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 31) / 32 * 4;
        cache.Add(key, bitmap, stride * bitmap.PixelHeight);
        return bitmap;
    }

    /// <summary>Reads frame dimensions before decoding to a bounded size and detaches the image from its stream.</summary>
    private static BitmapSource Decode(Stream stream, string extension, CancellationToken token)
    {
        int orientation = PhotoOrientation.Read(stream, extension);
        token.ThrowIfCancellationRequested();
        // Delay pixel loading while inspecting the first frame's dimensions.
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        int width = frame.PixelWidth;
        int height = frame.PixelHeight;
        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = stream;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (width >= height) bitmap.DecodePixelWidth = int.Min(width, LongEdge);
        else bitmap.DecodePixelHeight = int.Min(height, LongEdge);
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
