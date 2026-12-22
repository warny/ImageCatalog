using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using System.Diagnostics;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageMetadata;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using System.IO;
using System.Runtime.InteropServices;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Owns the thumbnail request for one realized gallery tile.</summary>
public sealed class ImageThumbnailViewModel<TThumbnail>(string path, IThumbnailLoader<TThumbnail> loader,
    IErrorPresenter? errors = null, ImageMetadataViewModel? metadata = null, FaceDetectionCache? faceCache = null, FaceDetectionRestoreService? faceRestore = null, Func<bool>? preferAppend = null) : ViewModel
    where TThumbnail : class
{
    private CancellationTokenSource? active;
    private static readonly Lazy<FaceDetectionRestoreService> DefaultFaceRestore = new(() => new(YuNetFaceDetector.Identity()));
    private CancellationTokenSource? faceRead;
    private bool triedFaceRead;
    private long companionRevision = -1;
    private int realizations;
    private bool retired;
    private SourceStamp? originalPreviewStamp;
    private int previewWidth, previewHeight;
    private readonly string fullPath = path;
    public ImageMetadataViewModel? Metadata { get; } = metadata;
    internal string FullPath => fullPath;
    internal Action<string>? EditPeople { get; init; }
    internal Action<string>? EditMetadata { get; init; }
    public string Name => Path.GetFileName(fullPath);
    public TThumbnail? Preview { get; private set; }
    private ManualRegion[]? manual;
    public ManualRegion[]? ManualRegions => faceCache is { IsVisible: true } && originalPreviewStamp != null ? manual : null;
    public IReadOnlyList<DetectedFace>? FaceRegions =>
        faceCache is { IsVisible: true } && originalPreviewStamp is { } stamp ?
            faceCache.Find(fullPath, stamp) is { } detection && FitsPreview(detection) ? detection.Faces : null : null;

    internal int? VerifiedPreviewOrientation { get; private set; }

    internal SourceStamp? VerifiedPreviewStamp => originalPreviewStamp;

    internal bool MatchesOriginalPreview(PhotoFaceDetection detection) =>
        originalPreviewStamp == detection.Stamp && FitsPreview(detection);

    /// <summary>Checks oriented aspect agreement within one pixel of thumbnail rounding.</summary>
    private bool FitsPreview(PhotoFaceDetection detection) =>
        previewWidth > 0 && previewHeight > 0 &&
        double.Abs(previewWidth * (double)detection.Height - previewHeight * (double)detection.Width) <=
            double.Max(detection.Width, detection.Height);
    public string Hint { get; private set; } = path;

    /// <summary>Requests a thumbnail and takes ownership of the result if the tile is still realized.</summary>
    public async Task LoadAsync()
    {
        if (retired || active is not null || Preview is not null) return;
        using var request = new CancellationTokenSource();
        active = request;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await PublishAsync(request);
                    return;
                }
                catch (ThumbnailSourceChangedException) when (ReferenceEquals(active, request) && !request.IsCancellationRequested)
                {
                    ClearPreview();
                    if (attempt > 0) throw;
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) when (DirectorySession.IsFileError(ex) || ex is COMException or InvalidOperationException)
        {
            if (request.IsCancellationRequested || Preview is not null) return;
            ImageCatalog.Wpf.Infrastructure.FailureHistory.Shared.Report(ex, "Chargement de la miniature", fullPath);
            Hint = $"Aperçu indisponible. {ex.Message}";
            Notify(nameof(Hint));
        }
        finally
        {
            if (ReferenceEquals(active, request)) active = null;
        }
    }

    /// <summary>Publishes only updates for this realization and never downgrades a final raster.</summary>
    private async Task PublishAsync(CancellationTokenSource request)
    {
        bool final = false;
        await foreach (var result in loader.StreamAsync(fullPath, request.Token))
        {
            if (!ReferenceEquals(active, request) || request.IsCancellationRequested ||
                !string.Equals(result.Request.Path, fullPath, StringComparison.Ordinal)) return;
            if (final) continue;
            final = result.Quality == ThumbnailQuality.Final;
            originalPreviewStamp = result is { Source: ThumbnailSource.Original, Quality: ThumbnailQuality.Final }
                ? result.Request.Stamp : null;
            VerifiedPreviewOrientation = originalPreviewStamp is null ? null : result.OriginalOrientation;
            previewWidth = result.Width;
            previewHeight = result.Height;
            Preview = result.Pixels;
            Hint = fullPath;
            Notify(nameof(Preview));
            OnFacesChanged();
            Notify(nameof(Hint));
        }
    }

    /// <summary>Observes the decode requested by a newly realized container.</summary>
    public void Realize()
    {
        if (retired) return;
        if (realizations++ == 0 && faceCache is not null)
        {
            faceCache.Changed += OnFacesChanged;
            faceCache.CatalogInvalidated += OnCatalogInvalidated;
            if (Metadata is not null)
            {
                Metadata.CompanionChanged += OnCompanionChanged;
                if (companionRevision != Metadata.CompanionRevision) OnCompanionChanged();
            }
        }
        UiTasks.Start(LoadAsync, errors);
    }

    /// <summary>Releases pixels only after the last realized container detaches.</summary>
    public void Unrealize()
    {
        if (realizations > 0 && --realizations == 0)
        {
            DetachFaces();
            Release();
        }
    }

    /// <summary>Discards pixels and refuses new requests from rows belonging to an obsolete directory.</summary>
    public void Retire()
    {
        retired = true;
        if (realizations > 0) DetachFaces();
        realizations = 0;
        Release();
    }

    /// <summary>Cancels a request and releases the tile's decoded image.</summary>
    public void Release()
    {
        active?.Cancel();
        active = null;
        ClearPreview();
    }

    /// <summary>Reloads a changed original only when its tile is still realized.</summary>
    internal void RefreshOriginal()
    {
        Release();
        if (realizations > 0) UiTasks.Start(LoadAsync, errors);
    }

    /// <summary>Clears the raster and its associated geometry together.</summary>
    private void ClearPreview()
    {
        CancelFaceRead();
        originalPreviewStamp = null;
        VerifiedPreviewOrientation = null;
        Preview = null;
        Notify(nameof(Preview));
        OnFacesChanged();
    }

    /// <summary>Updates the overlay independently of the raster.</summary>
    private void OnFacesChanged()
    {
        Notify(nameof(FaceRegions));
        Notify(nameof(ManualRegions));
        if (faceCache is not { IsVisible: true })
        {
            CancelFaceRead();
            return;
        }
        if (realizations == 0 || triedFaceRead || originalPreviewStamp is not { } stamp ||
            faceCache.Find(fullPath, stamp) is not null && Metadata?.FaceCompanion == null) return;
        triedFaceRead = true;
        var request = new CancellationTokenSource();
        faceRead = request;
        long version = faceCache.CompanionVersion;
        UiTasks.Start(() => RestoreFacesAsync(stamp, request, version, faceCache.Catalog), errors);
    }

    /// <summary>Reads the companion off the dispatcher and restores only the matching realization.</summary>
    private async Task RestoreFacesAsync(SourceStamp stamp, CancellationTokenSource request, long version, FaceCatalogContext? catalog)
    {
        using (request)
        {
            try
            {
                if (Metadata?.FaceCompanion is { } file)
                {
                    var boxes = await Task.Run(async () =>
                    {
                        var bytes = await XmpFaceCache.ReadResolvedBytesAsync(fullPath, file, request.Token);
                        return XmpFaceCache.ReadManualRegions(file, stamp, bytes);
                    }, request.Token);
                    if (ReferenceEquals(faceRead, request) && faceCache?.CompanionVersion == version && originalPreviewStamp == stamp)
                    {
                        manual = boxes;
                        Notify(nameof(ManualRegions));
                    }
                }
                if (faceCache?.Find(fullPath, stamp) != null) return;
                var restored = await (faceRestore ?? DefaultFaceRestore.Value)
                    .RestoreAsync(fullPath, stamp, catalog, preferAppend?.Invoke() ?? false, request.Token);
                if (ReferenceEquals(faceRead, request) && restored is not null && faceCache?.CompanionVersion == version &&
                    faceCache.Catalog == catalog && originalPreviewStamp == stamp)
                {
                    faceCache.Restore(restored);
                    Notify(nameof(FaceRegions));
                }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("{0} : lecture des régions de visage : {1}", fullPath, ex.Message);
            }
            finally
            {
                if (ReferenceEquals(faceRead, request))
                {
                    faceRead = null;
                    if (faceCache?.CompanionVersion != version)
                    {
                        triedFaceRead = false;
                        OnFacesChanged();
                    }
                }
            }
        }
    }

    /// <summary>Invalidates a restored result when the indexed companion changes.</summary>
    private void OnCompanionChanged()
    {
        companionRevision = Metadata!.CompanionRevision;
        CancelFaceRead();
        faceCache?.InvalidateCompanion(fullPath);
        OnFacesChanged();
    }

    /// <summary>Restarts only realized overlays affected by a catalog connection or publication.</summary>
    private void OnCatalogInvalidated(string? path)
    {
        if (path is not null && !string.Equals(path, fullPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return;
        CancelFaceRead();
        OnFacesChanged();
    }

    /// <summary>Stops observing geometry and companion changes when a container detaches.</summary>
    private void DetachFaces()
    {
        if (faceCache is not null)
        {
            faceCache.Changed -= OnFacesChanged;
            faceCache.CatalogInvalidated -= OnCatalogInvalidated;
        }
        if (Metadata is not null) Metadata.CompanionChanged -= OnCompanionChanged;
    }

    /// <summary>Cancels a pending XMP read and allows a new attempt on the next source version.</summary>
    private void CancelFaceRead()
    {
        manual = null;
        var request = faceRead;
        faceRead = null;
        triedFaceRead = false;
        request?.Cancel();
    }
}
