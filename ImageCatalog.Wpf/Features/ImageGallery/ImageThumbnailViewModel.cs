using ImageCatalog.Core;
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
        if (realizations++ == 0 && faceCache is not null) faceCache.Changed += OnFacesChanged;
        UiTasks.Start(LoadAsync, errors);
    }

    /// <summary>Releases pixels only after the last realized container detaches.</summary>
    public void Unrealize()
    {
        if (realizations > 0 && --realizations == 0)
        {
            if (faceCache is not null) faceCache.Changed -= OnFacesChanged;
            Release();
        }
    }

    /// <summary>Discards pixels and refuses new requests from rows belonging to an obsolete directory.</summary>
    public void Retire()
    {
        retired = true;
        if (realizations > 0 && faceCache is not null) faceCache.Changed -= OnFacesChanged;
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
        originalPreviewStamp = null;
        Preview = null;
        Notify(nameof(Preview));
        OnFacesChanged();
    }

    /// <summary>Updates the overlay independently of the raster.</summary>
    private void OnFacesChanged() => Notify(nameof(FaceRegions));
}
