using ImageCatalog.Core;
using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Providers;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Composes the WPF thumbnail providers for the shared gallery and details views.</summary>
public sealed class ThumbnailLoader(ThumbnailProvidersConfiguration? configuration = null) : IThumbnailLoader<BitmapSource>
{
    private readonly ProgressiveThumbnailService<BitmapSource> service = new(new WindowsThumbnailProvider(), new OriginalProvider());

    /// <summary>Consults only local cache providers for unavailable photographs.</summary>
    internal Task<BitmapSource?> CachedAsync(string path, CancellationToken token) => service.CachedAsync(path, token);

    /// <inheritdoc />
    public Task<BitmapSource> LoadAsync(string path, CancellationToken token) => service.LoadAsync(path, token);

    /// <inheritdoc />
    public IAsyncEnumerable<ThumbnailResult<BitmapSource>> StreamAsync(string path, CancellationToken token) =>
        service.StreamAsync(path, token);

    /// <inheritdoc />
    public void OpenDirectory(string? directory, IReadOnlyList<string>? originals = null, bool refresh = false) =>
        _ = service.SetSubDirectoryProviders(directory is null ? [] :
            (configuration ?? ThumbnailProvidersConfiguration.Current).SubDirectories.Select(definition =>
                new SubDirectoryThumbnailProvider<BitmapSource>(directory, definition,
                    BitmapThumbnailDecoder.ReadSubDirectory, originals)).ToArray(), refresh ? directory : null);

    /// <summary>Uses the shared progressive pipeline for a catalog page spanning multiple directories.</summary>
    internal void OpenAcrossDirectories() => _ = service.SetSubDirectoryProviders(
        (configuration ?? ThumbnailProvidersConfiguration.Current).SubDirectories.Select(definition =>
            new CrossDirectoryThumbnailProvider<BitmapSource>(definition, BitmapThumbnailDecoder.ReadSubDirectory)).ToArray());

    /// <inheritdoc />
    public void InvalidateOriginals(Predicate<string> affected) => service.InvalidateOriginals(affected);

    /// <summary>Probes a source through the shared local or network metadata lane.</summary>
    internal Task<SourceStamp> ProbeAsync(string path, CancellationToken token) => service.ProbeAsync(path, token);

    /// <summary>Returns a verified progressive original already retained for this version.</summary>
    internal ThumbnailResult<BitmapSource>? FindOriginal(ThumbnailRequest request) => service.FindOriginal(request);

    /// <summary>Uses the shared original lanes for a bounded, higher resolution raster.</summary>
    internal Task<ThumbnailResult<BitmapSource>> ReadDetailAsync(ThumbnailRequest request, int longEdge, CancellationToken token) =>
        service.ReadDetailAsync(request, () => BitmapThumbnailDecoder.ReadOriginal(request, token, longEdge, boundOriginal: true), token);

    /// <summary>Closes the directory and waits for its watchers to be disposed off the dispatcher.</summary>
    public Task CloseDirectoryAsync() => service.SetSubDirectoryProviders([]);

    /// <summary>Supplies verified final rasters using the existing WPF decoding rules.</summary>
    private sealed class OriginalProvider : IThumbnailProvider<BitmapSource>
    {
        /// <inheritdoc />
        public ThumbnailResult<BitmapSource> Read(ThumbnailRequest request, CancellationToken token) =>
            BitmapThumbnailDecoder.ReadOriginal(request, token);
    }
}
