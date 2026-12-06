using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.PhotoCatalog;

namespace ImageCatalog.Wpf.Features.FaceRegions;

/// <summary>Describes the provenance needed to invalidate restored and live regions independently.</summary>
internal enum FaceRegionSource { Inference, CatalogIndependent, CatalogWithXmp, Xmp }

/// <summary>Identifies the particular connected store and generation used for a read.</summary>
internal sealed record FaceCatalogContext(CatalogStore Store, long Generation);

/// <summary>Restored geometry and its origin, including the catalog that participated in reconciliation.</summary>
internal sealed record RestoredFaceRegions(PhotoFaceDetection Detection, FaceRegionSource Source, FaceCatalogContext? Catalog);

/// <summary>Loads existing geometry without constructing a detector or writing to either storage system.</summary>
public sealed class FaceDetectionRestoreService
{
    private static readonly SemaphoreSlim Lane = new(2);
    private readonly string detector;
    internal int CatalogReads, XmpReads, ReplacementChecks;
    internal Func<string, Task>? BeforeRead { get; set; }

    /// <summary>Creates a reader for one detector identity, without loading its model.</summary>
    public FaceDetectionRestoreService(string detector) => this.detector = detector;

    /// <summary>Looks up the current result using at most two concurrent background readers.</summary>
    internal Task<RestoredFaceRegions?> RestoreAsync(string path, SourceStamp stamp, FaceCatalogContext? catalog,
        bool append, CancellationToken token) => Task.Run(async () =>
    {
        await Lane.WaitAsync(token);
        try
        {
            if (BeforeRead is { } before) await before(path).WaitAsync(token);
            return await ReadAsync(path, stamp, catalog, append, token);
        }
        finally { Lane.Release(); }
    }, token);

    /// <summary>Reads SQL first and resolves a companion only when needed to validate or supply a result.</summary>
    private async Task<RestoredFaceRegions?> ReadAsync(string path, SourceStamp stamp, FaceCatalogContext? catalog,
        bool append, CancellationToken token)
    {
        try
        {
            if (SourceStamp.Read(path) != stamp) return null;
            CatalogFaceSnapshot? sql = null;
            if (catalog is not null)
            {
                try
                {
                    Interlocked.Increment(ref CatalogReads);
                    sql = catalog.Store.ReadFaceSnapshot(path, stamp, detector);
                }
                catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex))
                { Trace.TraceWarning("{0} : catalogue des visages : {1}", path, ex.Message); }
            }
            RestoredFaceRegions? result;
            if (sql?.Detection is { XmpDependent: false } independent)
                result = new(independent, FaceRegionSource.CatalogIndependent, catalog);
            else
                result = await ReadCompanionAsync(path, stamp, sql, catalog, append, token);
            token.ThrowIfCancellationRequested();
            return SourceStamp.Read(path) == stamp ? result : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("{0} : lecture des régions de visage : {1}", path, ex.Message);
            return null;
        }
    }

    /// <summary>Verifies companion identity, fingerprint and bounded bytes before accepting dependent SQL or XMP.</summary>
    private async Task<RestoredFaceRegions?> ReadCompanionAsync(string path, SourceStamp stamp, CatalogFaceSnapshot? sql,
        FaceCatalogContext? catalog, bool append, CancellationToken token)
    {
        var companion = CatalogIndexer.ResolveFaceCompanion(path, append, token);
        if (companion is not { Selected: { } file, Alternative: null, Ambiguous: null }) return null;
        var observed = SourceStamp.Read(file);
        Interlocked.Increment(ref XmpReads);
        var bytes = await XmpFaceCache.ReadResolvedBytesAsync(path, file, token);
        if (SourceStamp.Read(file) != observed || CatalogIndexer.ResolveFaceCompanion(path, append, token) != companion) return null;
        if (sql is { Detection: { XmpDependent: true } dependent, CompanionHash: { } hash }
            && sql.CompanionStamp == observed && string.Equals(sql.CompanionPath, file,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            && SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))
            return new(dependent, FaceRegionSource.CatalogWithXmp, catalog);

        var fallback = XmpFaceCache.ReadSnapshot(path, file, stamp, detector, bytes);
        if (fallback is null) return null;
        if (sql is not null && catalog is not null)
        {
            Interlocked.Increment(ref ReplacementChecks);
            try
            {
                if (catalog.Store.IsReplacedFaceSnapshot(sql.PhotographId, fallback)) return null;
            }
            catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex))
            {
                Trace.TraceWarning("{0} : vérification de l’historique des visages : {1}", path, ex.Message);
            }
        }
        return new(fallback, FaceRegionSource.Xmp, catalog);
    }
}
