using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>One realized view's pixels and the only region that may be overlaid on them.</summary>
internal sealed record ValidationImage(BitmapSource? Bitmap, string Status, FaceRectangle? Overlay = null, bool DownOnly = false);

/// <summary>Reuses progressive photos and coalesces detailed, verified sources within one catalog workspace.</summary>
internal sealed class PeopleValidationImages : IDisposable
{
    private readonly CatalogStore store;
    private readonly ThumbnailLoader thumbnails;
    private readonly PeoplePortraitLoader portraits;
    private readonly SharedPeopleImageCache<RasterKey, ThumbnailResult<BitmapSource>> rasters;

    /// <summary>A raster can serve several occurrences and crops on the same oriented source version.</summary>
    private sealed record RasterKey(Guid Photograph, long Version, string Path, SourceStamp Stamp, int Orientation, int Edge);

    /// <summary>Retains at most 32 MiB of detailed rasters without retaining the detached visible crops.</summary>
    internal PeopleValidationImages(CatalogStore store, ThumbnailLoader thumbnails, PeoplePortraitLoader portraits)
    {
        (this.store, this.thumbnails, this.portraits) = (store, thumbnails, portraits);
        // The thumbnail loader already separates local and remote original work.
        rasters = new(32L << 20, DecodeAsync, bitmap => bitmap.Bytes, concurrency: null);
    }

    /// <summary>Retires both generations, including all paths after a root relocation.</summary>
    internal void InvalidateSource(string? path)
    {
        rasters.InvalidateWhere(key => ValidationPresentation.Affects(path, key.Path));
        thumbnails.InvalidateOriginals(candidate => ValidationPresentation.Affects(path, candidate));
    }

    /// <inheritdoc />
    public void Dispose() => rasters.Dispose();

    /// <summary>Publishes the quickest valid representation first and keeps its provenance visible.</summary>
    internal async Task LoadAsync(FaceRow face, FaceValidationMode mode, double factor, int size,
        Action<ValidationImage> publish, CancellationToken token)
    {
        var summary = face.Summary;
        var source = summary.ValidationSource;
        if (mode == FaceValidationMode.Photographs)
        {
            if (source is null || !await PublishPhotographAsync(summary, source, publish, token).ConfigureAwait(false))
                await PortraitAsync(summary.FaceOccurrenceId, Unavailable(source), publish, token).ConfigureAwait(false);
            return;
        }
        bool expanded = mode == FaceValidationMode.Expanded;
        bool verified = source?.VerifiedGeometry == true;
        string diagnostic = !expanded ? "" : verified ? "Portrait SQLite · cadrage en cours" : Unavailable(source);
        var portrait = await PortraitAsync(summary.FaceOccurrenceId, diagnostic, publish, token).ConfigureAwait(false);
        if (mode == FaceValidationMode.Faces || !verified) return;
        try
        {
            var cropped = await ExpandAsync(summary, source!, factor, size, portrait, token).ConfigureAwait(false);
            if (cropped is not null) publish(cropped);
            else await PortraitAsync(summary.FaceOccurrenceId, "Géométrie non vérifiée", publish, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsReadError(ex))
        {
            await PortraitAsync(summary.FaceOccurrenceId, ex is ThumbnailSourceChangedException ?
                "Source modifiée · géométrie non vérifiée" : "Cadrage indisponible", publish, token).ConfigureAwait(false);
        }
    }

    /// <summary>Crops the original around a face and verifies that its source did not change meanwhile.</summary>
    /// <returns>Null when the decoded original does not match the catalog geometry.</returns>
    private async Task<ValidationImage?> ExpandAsync(CatalogOccurrenceSummary summary, FaceValidationSource source, double factor, int size,
        BitmapSource? portrait, CancellationToken token)
    {
        if (await thumbnails.ProbeAsync(source.Path, token).ConfigureAwait(false) != source.Stamp)
            throw new ThumbnailSourceChangedException(source.Path);
        var raster = await ReadRasterAsync(summary, source, factor, size, token).ConfigureAwait(false);
        if (raster is null || !Matches(raster, source)) return null;
        var cropped = await Task.Run(() => Crop(raster.Pixels, summary.Rectangle, factor, size, portrait), token).ConfigureAwait(false);
        if (await thumbnails.ProbeAsync(source.Path, token).ConfigureAwait(false) != source.Stamp ||
            await ReadSourceAsync(summary.FaceOccurrenceId, token).ConfigureAwait(false) != source)
            throw new ThumbnailSourceChangedException(source.Path);
        token.ThrowIfCancellationRequested();
        return cropped;
    }

    /// <summary>Reuses a sufficiently detailed thumbnail or decodes the original at the bounded size required.</summary>
    private async Task<ThumbnailResult<BitmapSource>?> ReadRasterAsync(CatalogOccurrenceSummary summary, FaceValidationSource source,
        double factor, int size, CancellationToken token)
    {
        int longest = int.Max(source.Width, source.Height);
        var wanted = FaceValidationCrop.Create(summary.Rectangle, source.Width, source.Height, factor);
        double portion = (double)int.Max(wanted.Width, wanted.Height) / longest;
        int edge = DecodeEdge(size / portion);
        var raster = thumbnails.FindOriginal(new ThumbnailRequest(source.Path, source.Stamp));
        if (raster is not null && int.Max(raster.Width, raster.Height) >= int.Min(edge, longest)) return raster;
        return await rasters.ReadAsync(new(source.PhotographId, source.ContentVersion, source.Path, source.Stamp, source.Orientation, edge), token).ConfigureAwait(false);
    }

    /// <summary>Publishes the progressive previews of a photograph and overlays only verified regions.</summary>
    /// <returns>False when no preview was available.</returns>
    private async Task<bool> PublishPhotographAsync(CatalogOccurrenceSummary summary, FaceValidationSource source,
        Action<ValidationImage> publish, CancellationToken token)
    {
        ValidationImage? last = null;
        try
        {
            await foreach (var preview in thumbnails.StreamAsync(source.Path, token).ConfigureAwait(false))
            {
                // A preview of the current original may still be useful for a historical occurrence.
                bool verified = Matches(preview, source) &&
                    await ReadSourceAsync(summary.FaceOccurrenceId, token).ConfigureAwait(false) == source;
                token.ThrowIfCancellationRequested();
                last = new(preview.Pixels, verified ? "" : "Aperçu photo · géométrie non vérifiée",
                    verified ? summary.Rectangle : null);
                publish(last);
            }
        }
        catch (Exception ex) when (ex is ThumbnailSourceChangedException || IsReadError(ex))
        {
            if (last is not null)
                publish(last with { Overlay = null, Status = ex is ThumbnailSourceChangedException
                    ? "Aperçu photo · source modifiée" : "Aperçu photo · original inaccessible" });
        }
        return last is not null;
    }

    /// <summary>Distinguishes source failures from cancellation and programming errors.</summary>
    private static bool IsReadError(Exception error) => DirectorySession.IsFileError(error) ||
        error is COMException or InvalidOperationException or System.IO.FileFormatException or Microsoft.Data.Sqlite.SqliteException;

    /// <summary>Returns a diagnostic even if the portrait itself cannot be loaded.</summary>
    private async Task<BitmapSource?> PortraitAsync(Guid face, string diagnostic, Action<ValidationImage> publish, CancellationToken token)
    {
        BitmapSource? bitmap;
        try { bitmap = await portraits.ReadAsync(face, token).ConfigureAwait(false); }
        catch (Exception error) when (IsReadError(error)) { bitmap = null; }
        token.ThrowIfCancellationRequested();
        string status = bitmap is null ? "Portrait absent" : diagnostic.Length == 0 ? "" : "Repli SQLite";
        string text = diagnostic.Length == 0 ? status : $"{diagnostic} · {status}";
        publish(new(bitmap, text));
        return bitmap;
    }

    /// <summary>Reads the authoritative catalog source off the dispatcher.</summary>
    private Task<FaceValidationSource?> ReadSourceAsync(Guid face, CancellationToken token) =>
        Task.Run(() => store.ReadFaceValidationSource(face), token);

    /// <summary>Schedules real decoding through the same bounded network and local lanes as photo thumbnails.</summary>
    private async Task<ThumbnailResult<BitmapSource>?> DecodeAsync(RasterKey key, CancellationToken token)
    {
        var bitmap = await thumbnails.ReadDetailAsync(new(key.Path, key.Stamp), key.Edge, token).ConfigureAwait(false);
        return bitmap.OriginalOrientation == key.Orientation ? bitmap : null;
    }

    /// <summary>Tests provenance, identity and oriented aspect before using a region.</summary>
    private static bool Matches(ThumbnailResult<BitmapSource> result, FaceValidationSource source) =>
        source.VerifiedGeometry && result.Source == ThumbnailSource.Original && result.Quality == ThumbnailQuality.Final &&
        result.Request.Stamp == source.Stamp && result.OriginalOrientation == source.Orientation &&
        FaceValidationCrop.MatchesAspect(result.Width, result.Height, source.Width, source.Height);

    /// <summary>Limits detailed decodes and buckets requests so nearby face sizes reuse the same pixels.</summary>
    private static int DecodeEdge(double required) => required <= 384 ? 384 : required <= 768 ? 768 : required <= 1280 ? 1280 : 1920;

    /// <summary>Copies only the bounded tile, so a displayed crop cannot retain a large decoded source.</summary>
    private static ValidationImage Crop(BitmapSource bitmap, FaceRectangle face, double factor, int size, BitmapSource? portrait)
    {
        var crop = FaceValidationCrop.Create(face, bitmap.PixelWidth, bitmap.PixelHeight, factor);
        int edge = int.Max(crop.Width, crop.Height);
        if (portrait is not null && ValidationPresentation.PreferPortrait(face, bitmap.PixelWidth, bitmap.PixelHeight,
            edge, size, int.Min(portrait.PixelWidth, portrait.PixelHeight)))
            return new(portrait, "Portrait SQLite · visage plus détaillé", DownOnly: true);
        bool limited = edge < size || double.Min(face.Width * bitmap.PixelWidth, face.Height * bitmap.PixelHeight) < 16;
        BitmapSource pixels = new CroppedBitmap(bitmap, new Int32Rect(crop.X, crop.Y, crop.Width, crop.Height));
        if (edge > size)
            pixels = new TransformedBitmap(pixels, new ScaleTransform((double)size / edge, (double)size / edge));
        pixels = new FormatConvertedBitmap(pixels, PixelFormats.Bgra32, null, 0);
        int stride = checked(pixels.PixelWidth * 4);
        byte[] buffer = new byte[checked(stride * pixels.PixelHeight)];
        pixels.CopyPixels(buffer, stride, 0);
        var detached = BitmapSource.Create(pixels.PixelWidth, pixels.PixelHeight, 96, 96, PixelFormats.Bgra32, null, buffer, stride);
        detached.Freeze();
        return new(detached, limited ? "Portrait élargi · résolution limitée" : "Portrait élargi", DownOnly: limited);
    }

    /// <summary>Provides a distinct fallback label for unavailable or historical geometry.</summary>
    private static string Unavailable(FaceValidationSource? source) =>
        source is null || source.Availability != PhotographAvailability.Available ? "Original indisponible" :
        !source.VerifiedGeometry ? "Ancienne version ou géométrie non vérifiée" : "Photo indisponible";
}
