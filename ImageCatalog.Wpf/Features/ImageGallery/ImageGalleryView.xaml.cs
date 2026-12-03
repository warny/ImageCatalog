using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Connects viewport measurements and mouse input to the gallery model.</summary>
public partial class ImageGalleryView : UserControl
{
    private GalleryScrollAnchor? anchor;
    private DispatcherOperation? scrollRestore;

    /// <summary>Initializes the gallery viewport.</summary>
    public ImageGalleryView() => InitializeComponent();

    /// <summary>Reflows rows when the gallery is resized.</summary>
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateViewport();

    /// <summary>Initializes the viewport when the gallery model is attached.</summary>
    private void OnGalleryContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ImageGalleryViewModel oldModel) oldModel.LayoutChanging -= CaptureScroll;
        if (e.NewValue is ImageGalleryViewModel newModel) newModel.LayoutChanging += CaptureScroll;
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

    /// <summary>Applies Ctrl-wheel input to tile zoom.</summary>
    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || DataContext is not ImageGalleryViewModel model) return;
        (e.Delta > 0 ? model.Zoom.ZoomIn : model.Zoom.ZoomOut).Execute(null);
        e.Handled = true;
    }
}
