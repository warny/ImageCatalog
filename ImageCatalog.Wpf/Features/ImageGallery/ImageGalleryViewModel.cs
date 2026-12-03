using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Projects the current image selection into rows sized to the gallery viewport.</summary>
public sealed class ImageGalleryViewModel : ViewModel, IDisposable
{
    private readonly DirectorySession directory;
    private readonly IThumbnailLoader<BitmapSource> loader;
    private DirectorySelection? selection;
    private ImageThumbnailViewModel<BitmapSource>[] images = [];
    private int columns;
    private double viewportWidth;

    /// <summary>Observes the selection and zoom independently of the gallery view.</summary>
    public ImageGalleryViewModel(DirectorySession directory, GalleryZoom zoom, IThumbnailLoader<BitmapSource> loader)
    {
        this.directory = directory;
        this.loader = loader;
        Zoom = zoom;
        directory.Changed += OnDirectoryChanged;
        zoom.PropertyChanged += OnZoomChanged;
    }

    public GalleryZoom Zoom { get; }
    public int ImageCount => images.Length;
    public double TileWidth => double.Min(184 * Zoom.Percent / 100.0, double.Max(1, viewportWidth - 8));
    public double TileHeight => TileWidth * 0.75;
    public bool IsLoading => directory.IsLoading;
    public string? EmptyMessage => ImageCount > 0 ? null : IsLoading ? "Chargement du dossier…" :
        selection is null ? "Sélectionnez un dossier pour afficher ses images." : "Aucune image compatible dans ce dossier.";

    public IReadOnlyList<ImageThumbnailViewModel<BitmapSource>[]> Rows { get; private set; } = [];

    /// <summary>Reflows rows when the viewport width changes.</summary>
    public void SetViewportWidth(double width)
    {
        if (viewportWidth == width) return;
        viewportWidth = width;
        Notify(nameof(TileWidth));
        Notify(nameof(TileHeight));
        Reflow();
    }

    /// <summary>Detaches subscriptions and releases the active directory's thumbnails.</summary>
    public void Dispose()
    {
        directory.Changed -= OnDirectoryChanged;
        Zoom.PropertyChanged -= OnZoomChanged;
        foreach (var image in images) image.Release();
    }

    /// <summary>Updates the row layout and the rendered thumbnail dimensions.</summary>
    private void OnZoomChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        Notify(nameof(TileWidth));
        Notify(nameof(TileHeight));
        Reflow();
    }

    /// <summary>Replaces all image items when a newer directory scan succeeds.</summary>
    private void OnDirectoryChanged(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(selection, directory.Current))
        {
            foreach (var image in images) image.Release();
            selection = directory.Current;
            images = selection?.Files.Select(path => new ImageThumbnailViewModel<BitmapSource>(path, loader)).ToArray() ?? [];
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
