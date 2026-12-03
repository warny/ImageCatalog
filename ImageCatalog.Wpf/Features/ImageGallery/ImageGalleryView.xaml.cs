using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Exposes a view-only position shared between the two image presentations.</summary>
public interface IImagePresentation
{
    int FirstImageIndex { get; }

    /// <summary>Brings the requested position into the active presentation.</summary>
    void ShowImage(int index);
}

/// <summary>Hosts one image presentation at a time and transfers its scroll position on a mode change.</summary>
public partial class ImageGalleryView : UserControl
{
    private ImageViewModeViewModel? attached;
    private IImagePresentation? presentation;
    private int? position;

    /// <summary>Initializes the gallery host.</summary>
    public ImageGalleryView() => InitializeComponent();

    /// <summary>Subscribes when the gallery host becomes available.</summary>
    private void OnLoaded(object sender, RoutedEventArgs e) => Attach();

    /// <summary>Detaches from mode changes when the host is unloaded.</summary>
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (attached is not null) attached.Changing -= CapturePosition;
        attached = null;
        presentation = null;
    }

    /// <summary>Transfers mode subscriptions to a new gallery model.</summary>
    private void OnContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded) Attach();
    }

    /// <summary>Attaches the current mode model.</summary>
    private void Attach()
    {
        if (attached is not null) attached.Changing -= CapturePosition;
        attached = (DataContext as ImageGalleryViewModel)?.ViewMode;
        if (attached is not null) attached.Changing += CapturePosition;
    }

    /// <summary>Records the currently visible image before replacing the template.</summary>
    private void CapturePosition() => position = presentation?.FirstImageIndex;

    /// <summary>Restores the image anchor once the new presentation has been laid out.</summary>
    private void OnPresentationLoaded(object sender, RoutedEventArgs e)
    {
        presentation = sender as IImagePresentation;
        if (presentation is not { } target || position is not { } index) return;
        position = null;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (ReferenceEquals(target, presentation)) target.ShowImage(index);
        });
    }

    /// <summary>Keeps thumbnail sizes synchronized even if the details template is active.</summary>
    private void OnViewportChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ImageGalleryViewModel model)
            model.SetViewportWidth(e.NewSize.Width - SystemParameters.VerticalScrollBarWidth);
    }

    /// <summary>Applies Ctrl-wheel zoom to either presentation.</summary>
    private void OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || DataContext is not ImageGalleryViewModel model) return;
        (e.Delta > 0 ? model.Zoom.ZoomIn : model.Zoom.ZoomOut).Execute(null);
        e.Handled = true;
    }
}
