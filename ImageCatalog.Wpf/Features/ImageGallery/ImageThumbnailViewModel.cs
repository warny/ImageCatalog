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
    IErrorPresenter? errors = null, ImageMetadataViewModel? metadata = null, FaceDetectionCache? faceCache = null) : ViewModel
    where TThumbnail : class
{
    private CancellationTokenSource? active;
    private static readonly SemaphoreSlim FaceReadLane = new(2);
    private CancellationTokenSource? faceRead;
    private bool triedFaceRead;
    private long companionRevision = -1;
    private int realizations;
    private bool retired;
    private SourceStamp? originalPreviewStamp;
    private readonly string fullPath = path;
    public ImageMetadataViewModel? Metadata { get; } = metadata;
    internal string FullPath => fullPath;
    public string Name => Path.GetFileName(fullPath);
    public TThumbnail? Preview { get; private set; }
    public IReadOnlyList<DetectedFace>? FaceRegions =>
        faceCache is { IsVisible: true } && originalPreviewStamp is { } stamp ?
            faceCache.Find(fullPath, stamp)?.Faces : null;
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
        Preview = null;
        Notify(nameof(Preview));
        OnFacesChanged();
    }

    /// <summary>Updates the overlay independently of the raster.</summary>
    private void OnFacesChanged()
    {
        Notify(nameof(FaceRegions));
        if (faceCache is not { IsVisible: true })
        {
            CancelFaceRead();
            return;
        }
        if (realizations == 0 || triedFaceRead || originalPreviewStamp is not { } stamp ||
            Metadata?.FaceCompanion is not { } path || faceCache.Find(fullPath, stamp) is not null) return;
        triedFaceRead = true;
        var request = new CancellationTokenSource();
        faceRead = request;
        long version = faceCache.CompanionVersion;
        UiTasks.Start(() => RestoreFacesAsync(path, stamp, request, version), errors);
    }

    /// <summary>Reads the companion off the dispatcher and restores only the matching realization.</summary>
    private async Task RestoreFacesAsync(string path, SourceStamp stamp, CancellationTokenSource request, long version)
    {
        using (request)
        {
            try
            {
                var photo = await Task.Run(async () =>
                {
                    await FaceReadLane.WaitAsync(request.Token);
                    try { return await XmpFaceCache.ReadResolvedAsync(fullPath, path, stamp, YuNetFaceDetector.Identity(), request.Token); }
                    finally { FaceReadLane.Release(); }
                }, request.Token);
                if (ReferenceEquals(faceRead, request) && photo is not null && faceCache?.CompanionVersion == version)
                {
                    faceCache?.Restore(photo);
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

    /// <summary>Stops observing geometry and companion changes when a container detaches.</summary>
    private void DetachFaces()
    {
        if (faceCache is not null) faceCache.Changed -= OnFacesChanged;
        if (Metadata is not null) Metadata.CompanionChanged -= OnCompanionChanged;
    }

    /// <summary>Cancels a pending XMP read and allows a new attempt on the next source version.</summary>
    private void CancelFaceRead()
    {
        var request = faceRead;
        faceRead = null;
        triedFaceRead = false;
        request?.Cancel();
    }
}
