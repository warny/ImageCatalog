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
    private DirectorySelection? selection;
    private ImageThumbnailViewModel<BitmapSource>[] images = [];
    private int columns;
    private double viewportWidth;

    /// <summary>Observes the selection and zoom independently of the gallery view.</summary>
    public ImageGalleryViewModel(DirectorySession directory, GalleryZoom zoom, IThumbnailLoader<BitmapSource> loader,
        IErrorPresenter? errors = null, MetadataDirectory? metadata = null, ImageViewModeViewModel? viewMode = null)
    {
        this.directory = directory;
        this.loader = loader;
        this.errors = errors;
        this.metadata = metadata;
        ViewMode = viewMode ?? new(null, errors);
        Zoom = zoom;
        directory.Changed += OnDirectoryChanged;
        zoom.PropertyChanged += OnZoomChanged;
    }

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
            metadata?.Open(selection);
            images = selection?.Files.Select(path => new ImageThumbnailViewModel<BitmapSource>(path, loader, errors, metadata?.For(path))).ToArray() ?? [];
            Notify(nameof(Images));
            Reflow(force: true);
            Notify(nameof(ImageCount));
        }
        Notify(nameof(IsLoading));
        Notify(nameof(EmptyMessage));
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
