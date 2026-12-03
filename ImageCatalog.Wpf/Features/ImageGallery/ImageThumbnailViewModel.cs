using ImageCatalog.Wpf.Features.ImageMetadata;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using System.IO;
using System.Runtime.InteropServices;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Owns the thumbnail request for one realized gallery tile.</summary>
public sealed class ImageThumbnailViewModel<TThumbnail>(string path, IThumbnailLoader<TThumbnail> loader,
    IErrorPresenter? errors = null, ImageMetadataViewModel? metadata = null) : ViewModel
    where TThumbnail : class
{
    private CancellationTokenSource? active;
    private int realizations;
    private bool retired;
    private readonly string fullPath = path;
    public ImageMetadataViewModel? Metadata { get; } = metadata;
    public string Name => Path.GetFileName(fullPath);
    public TThumbnail? Preview { get; private set; }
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
                    Preview = null;
                    Notify(nameof(Preview));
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
            Preview = result.Pixels;
            Hint = fullPath;
            Notify(nameof(Preview));
            Notify(nameof(Hint));
        }
    }

    /// <summary>Observes the decode requested by a newly realized container.</summary>
    public void Realize()
    {
        if (retired) return;
        realizations++;
        UiTasks.Start(LoadAsync, errors);
    }

    /// <summary>Releases pixels only after the last realized container detaches.</summary>
    public void Unrealize()
    {
        if (realizations > 0 && --realizations == 0) Release();
    }

    /// <summary>Discards pixels and refuses new requests from rows belonging to an obsolete directory.</summary>
    public void Retire()
    {
        retired = true;
        realizations = 0;
        Release();
    }

    /// <summary>Cancels a request and releases the tile's decoded image.</summary>
    public void Release()
    {
        active?.Cancel();
        active = null;
        Preview = null;
        Notify(nameof(Preview));
    }
}
