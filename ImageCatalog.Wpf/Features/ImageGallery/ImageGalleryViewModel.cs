using System.IO;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageMetadata;
using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Projects the current image selection into rows sized to the gallery viewport.</summary>
public sealed class ImageGalleryViewModel : ViewModel, IDisposable
{
    private readonly DirectorySession directory;
    private readonly IThumbnailLoader<BitmapSource> loader;
    private readonly IErrorPresenter? errors;
    private readonly MetadataDirectory? metadata;
    private readonly FaceDetectionCache? faceCache;
    private readonly FaceDetectionRestoreService? faceRestore;
    private readonly Func<bool>? preferAppend;
    private DirectorySelection? selection;
    private ImageThumbnailViewModel<BitmapSource>[] images = [];
    private int columns;
    private double viewportWidth;

    /// <summary>Observes the selection and zoom independently of the gallery view.</summary>
    public ImageGalleryViewModel(DirectorySession directory, GalleryZoom zoom, IThumbnailLoader<BitmapSource> loader,
        IErrorPresenter? errors = null, MetadataDirectory? metadata = null, ImageViewModeViewModel? viewMode = null, FaceDetectionCache? faceCache = null,
        FaceDetectionRestoreService? faceRestore = null, Func<bool>? preferAppend = null)
    {
        this.directory = directory;
        this.loader = loader;
        this.errors = errors;
        this.metadata = metadata;
        this.faceCache = faceCache;
        this.faceRestore = faceRestore;
        this.preferAppend = preferAppend;
        if (faceCache is not null) faceCache.SourcesInvalidated += RefreshOriginals;
        ViewMode = viewMode ?? new(null, errors);
        Zoom = zoom;
        directory.Changed += OnDirectoryChanged;
        zoom.PropertyChanged += OnZoomChanged;
    }

    internal Action<string>? EditPeople { get; set; }
    internal Action<string>? EditMetadata { get; set; }
    public event Action<bool>? LayoutChanging;
    public int Columns => columns;
    public ImageViewModeViewModel ViewMode { get; }
    public IReadOnlyList<ImageThumbnailViewModel<BitmapSource>> Images => images;
    public GalleryZoom Zoom { get; }
    public int ImageCount => images.Length;
    public double TileWidth => double.Min(184 * Zoom.Percent / 100.0, double.Max(1, viewportWidth - 8));
    public double DetailTileWidth => double.Min(TileWidth, double.Max(1, viewportWidth * 0.42));
    public double DetailTileHeight => DetailTileWidth * 0.75;
    public double TileHeight => TileWidth * 0.75;
    public bool IsLoading => directory.IsLoading;
    public string? EmptyMessage => ImageCount > 0 ? null : IsLoading ? "Chargement du dossier…" :
        selection is null ? "Sélectionnez un dossier pour afficher ses images." : "Aucune image compatible dans ce dossier.";

    public IReadOnlyList<ImageThumbnailViewModel<BitmapSource>[]> Rows { get; private set; } = [];

    /// <summary>Reflows rows when the viewport width changes.</summary>
    public void SetViewportWidth(double width)
    {
        if (viewportWidth == width) return;
        LayoutChanging?.Invoke(true);
        viewportWidth = width;
        UpdateLayout();
    }

    /// <summary>Detaches subscriptions and releases the active directory's thumbnails.</summary>
    public void Dispose()
    {
        directory.Changed -= OnDirectoryChanged;
        if (faceCache is not null) faceCache.SourcesInvalidated -= RefreshOriginals;
        Zoom.PropertyChanged -= OnZoomChanged;
        foreach (var image in images) image.Retire();
        loader.OpenDirectory(null);
    }

    /// <summary>Updates the row layout and the rendered thumbnail dimensions.</summary>
    private void OnZoomChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        LayoutChanging?.Invoke(true);
        UpdateLayout();
    }

    /// <summary>Publishes the dimensions and reflows rows if the number of columns changed.</summary>
    private void UpdateLayout()
    {
        Notify(nameof(TileWidth));
        Notify(nameof(TileHeight));
        Notify(nameof(DetailTileWidth));
        Notify(nameof(DetailTileHeight));
        Reflow();
    }

    /// <summary>Replaces all image items when a newer directory scan succeeds.</summary>
    private void OnDirectoryChanged(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(selection, directory.Current))
        {
            bool sameFolder = string.Equals(selection?.Path, directory.Current?.Path, StringComparison.OrdinalIgnoreCase);
            LayoutChanging?.Invoke(sameFolder);
            foreach (var image in images) image.Retire();
            selection = directory.Current;
            loader.OpenDirectory(selection?.Path, selection?.Files, refresh: directory.IsRefresh);
            if (directory.IsRefresh && !directory.IsAnalysisRefresh && selection is not null)
                faceCache?.Invalidate(selection.Path);
            metadata?.Open(selection);
            images = selection?.Files.Select(path => new ImageThumbnailViewModel<BitmapSource>(path, loader, errors, metadata?.For(path), faceCache, faceRestore, preferAppend) { EditPeople = EditPeople, EditMetadata = EditMetadata }).ToArray() ?? [];
            Notify(nameof(Images));
            Reflow(force: true);
            Notify(nameof(ImageCount));
        }
        Notify(nameof(IsLoading));
        Notify(nameof(EmptyMessage));
    }

    /// <summary>Evicts watched rasters before requesting new pixels for affected visible tiles.</summary>
    private void RefreshOriginals(string folder, IReadOnlySet<string>? changed)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        /// <summary>Matches exact paths or all images in the watched folder after overflow.</summary>
        bool Affected(string path) => string.Equals(Path.GetDirectoryName(path), folder, comparison) &&
            (changed is null || changed.Contains(path));

        loader.InvalidateOriginals(Affected);
        foreach (var image in images)
            if (Affected(image.FullPath)) image.RefreshOriginal();
    }

    /// <summary>Groups image items into rows so the stock virtualizing panel can recycle whole rows.</summary>
    private void Reflow(bool force = false)
    {
        int next = int.Max(1, (int)(viewportWidth / (TileWidth + 8)));
        if (!force && next == columns) return;
        columns = next;
        Rows = images.Chunk(columns).ToArray();
        Notify(nameof(Rows));
    }
}
