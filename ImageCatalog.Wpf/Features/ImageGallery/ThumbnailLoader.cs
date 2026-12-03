using System.IO;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Loads a thumbnail sized for the gallery.</summary>
public interface IThumbnailLoader
{
    /// <summary>Returns a frozen thumbnail or propagates a file or decode error.</summary>
    Task<BitmapSource> LoadAsync(string path, CancellationToken token);
}

/// <summary>Uses WPF's image codecs with a two-decode limit and a 64 MiB image cache.</summary>
public sealed class ThumbnailLoader : IThumbnailLoader
{
    private const int LongEdge = 384;
    private readonly SemaphoreSlim slots = new(2);
    private readonly ThumbnailCache<(string, SourceStamp), BitmapSource> cache = new(64L * 1024 * 1024);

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
        var bitmap = Decode(stream, token);
        if (key.Item2 != SourceStamp.Read(path)) throw new IOException("Image modifiée pendant la lecture.");
        long stride = ((long)bitmap.PixelWidth * bitmap.Format.BitsPerPixel + 31) / 32 * 4;
        cache.Add(key, bitmap, stride * bitmap.PixelHeight);
        return bitmap;
    }

    /// <summary>Reads frame dimensions before decoding to a bounded size and detaches the image from its stream.</summary>
    private static BitmapImage Decode(Stream stream, CancellationToken token)
    {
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
        bitmap.Freeze();
        token.ThrowIfCancellationRequested();
        return bitmap;
    }
}
