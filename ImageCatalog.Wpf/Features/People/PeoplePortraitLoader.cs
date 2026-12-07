using System.IO;
using System.Windows.Media.Imaging;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Shares a bounded frozen-pixel cache across the directory, gallery and picker of one catalog.</summary>
internal sealed class PeoplePortraitLoader : IDisposable
{
    private const long CacheBudgetBytes = 32 * 1024 * 1024;
    private readonly PortraitReadCache<BitmapSource> cache;
    private readonly CatalogStore store;

    /// <summary>Creates one shared decoded cache per active people workspace.</summary>
    internal PeoplePortraitLoader(CatalogStore store)
    {
        this.store = store;
        cache = new(CacheBudgetBytes, DecodeStoredAsync, bitmap => (long)bitmap.PixelWidth * bitmap.PixelHeight * 4);
    }

    /// <summary>Loads a stored portrait on demand without decoding the original.</summary>
    internal Task<BitmapSource?> ReadAsync(Guid id, CancellationToken token) => cache.ReadAsync(id, token);

    /// <summary>Evicts one regenerated portrait without touching unrelated imagery.</summary>
    internal void Invalidate(Guid id) => cache.Invalidate(id);

    /// <summary>Cancels pending portrait generations when the workspace closes.</summary>
    public void Dispose() => cache.Dispose();

    /// <summary>Bounds concurrent SQLite reads and PNG decodes across all realized views.</summary>
    private async Task<BitmapSource?> DecodeStoredAsync(Guid id, CancellationToken token)
    {
        try
        {
            return await Task.Run(() => store.GetPortrait(id)?.Png is { } png ? Decode(png) : null, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex)) { return null; }
    }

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
