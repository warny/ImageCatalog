using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Connects viewport measurements and mouse input to the gallery model.</summary>
public partial class ImageGalleryView : UserControl
{
    /// <summary>Initializes the gallery viewport.</summary>
    public ImageGalleryView() => InitializeComponent();

    /// <summary>Reflows rows when the gallery is resized.</summary>
    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateViewport();

    /// <summary>Initializes the viewport when the gallery model is attached.</summary>
    private void OnGalleryContextChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateViewport();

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
