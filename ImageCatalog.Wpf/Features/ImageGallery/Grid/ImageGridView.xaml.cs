using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.ImageGallery.Grid;

/// <summary>Connects viewport measurements and mouse input to the gallery model.</summary>
public partial class ImageGridView : UserControl, IImagePresentation
{
    private GalleryScrollAnchor? anchor;
    private DispatcherOperation? scrollRestore;

    /// <summary>Initializes the gallery viewport.</summary>
    public ImageGridView() => InitializeComponent();

    /// <summary>Reflows rows when the gallery is resized.</summary>
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateViewport();

    /// <summary>Initializes the viewport when the gallery model is attached.</summary>
    private void OnGalleryContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ImageGalleryViewModel oldModel) oldModel.LayoutChanging -= CaptureScroll;
        if (IsLoaded && e.NewValue is ImageGalleryViewModel newModel) newModel.LayoutChanging += CaptureScroll;
        scrollRestore?.Abort();
        scrollRestore = null;
        anchor = null;
        UpdateViewport();
    }

    /// <summary>Captures the visible image before reflow and restores its row after the next layout pass.</summary>
    private void CaptureScroll(bool preserve)
    {
        if (Gallery.DataContext is not ImageGalleryViewModel model ||
            Gallery.Template?.FindName("GalleryScroll", Gallery) is not ScrollViewer scroll) return;
        if (!preserve) anchor = default(GalleryScrollAnchor);
        else anchor ??= GalleryScrollAnchor.Capture(scroll.VerticalOffset, scroll.ExtentHeight, model.Rows.Count, model.Columns);
        if (scrollRestore is not null) return;
        scrollRestore = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            var pending = anchor;
            scrollRestore = null;
            anchor = null;
            if (pending is { } position)
                scroll.ScrollToVerticalOffset(position.Restore(scroll.ExtentHeight, model.Rows.Count, model.Columns));
        });
    }

    /// <summary>Reserves the visible scrollbar gutter in the row layout.</summary>
    private void UpdateViewport()
    {
        if (Gallery?.DataContext is ImageGalleryViewModel model)
            model.SetViewportWidth(Gallery.ActualWidth - SystemParameters.VerticalScrollBarWidth);
    }

    /// <summary>Subscribes when the active grid template is loaded.</summary>
    private void OnGridLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is ImageGalleryViewModel model)
        {
            model.LayoutChanging -= CaptureScroll;
            model.LayoutChanging += CaptureScroll;
        }
    }

    /// <summary>Releases scroll callbacks when another presentation replaces the grid.</summary>
    private void OnGridUnloaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is ImageGalleryViewModel model) model.LayoutChanging -= CaptureScroll;
        scrollRestore?.Abort();
        scrollRestore = null;
        anchor = null;
    }

    /// <inheritdoc />
    public int FirstImageIndex => DataContext is ImageGalleryViewModel model &&
        Gallery.Template?.FindName("GalleryScroll", Gallery) is ScrollViewer scroll
        ? GalleryScrollAnchor.Capture(scroll.VerticalOffset, scroll.ExtentHeight, model.Rows.Count, model.Columns).ImageIndex : 0;

    /// <inheritdoc />
    public void ShowImage(int index)
    {
        if (DataContext is ImageGalleryViewModel model &&
            Gallery.Template?.FindName("GalleryScroll", Gallery) is ScrollViewer scroll)
            scroll.ScrollToVerticalOffset(new GalleryScrollAnchor(index, 0).Restore(scroll.ExtentHeight, model.Rows.Count, model.Columns));
    }
}
