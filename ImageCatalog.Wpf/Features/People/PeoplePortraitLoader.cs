using System.IO;
using System.Windows.Media.Imaging;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shares a bounded frozen-pixel cache across the directory, gallery and picker of one catalog.</summary>
internal sealed class PeoplePortraitLoader(CatalogStore store)
{
    private readonly BoundedLruCache<Guid, BitmapSource> cache = new(16 * 1024 * 1024);
    private readonly SemaphoreSlim lane = new(2);

    /// <summary>Loads a stored portrait on demand without decoding the original.</summary>
    internal async Task<BitmapSource?> ReadAsync(Guid id, CancellationToken token)
    {
        if (cache.TryGet(id, out var cached)) return cached;
        await lane.WaitAsync(token);
        try
        {
            if (cache.TryGet(id, out cached)) return cached;
            return await Task.Run(() =>
            {
                if (store.GetPortrait(id)?.Png is not { } png) return null;
                token.ThrowIfCancellationRequested();
                var bitmap = Decode(png);
                cache.Add(id, bitmap, (long)bitmap.PixelWidth * bitmap.PixelHeight * 4);
                return bitmap;
            }, token);
        }
        catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex)) { return null; }
        finally { lane.Release(); }
    }

    /// <summary>Evicts one regenerated portrait without touching unrelated imagery.</summary>
    internal void Invalidate(Guid id) => cache.RemoveWhere(candidate => candidate == id);

    /// <summary>Decodes the PNG before releasing its binary stream and freezes the result.</summary>
    private static BitmapImage Decode(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
