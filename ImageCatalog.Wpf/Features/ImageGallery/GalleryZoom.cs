using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Shares the bounded gallery zoom with the gallery and status bar.</summary>
public sealed class GalleryZoom : ViewModel
{
    public const int Minimum = 50;
    public const int Maximum = 200;
    public const int Default = 100;
    private int percent = Default;

    /// <summary>Creates commands that stop at the zoom limits.</summary>
    public GalleryZoom()
    {
        ZoomIn = new(() => Percent += 10, () => Percent < Maximum);
        ZoomOut = new(() => Percent -= 10, () => Percent > Minimum);
    }

    public Command ZoomIn { get; }
    public Command ZoomOut { get; }

    public int Percent
    {
        get => percent;
        set
        {
            var next = int.Clamp(value, Minimum, Maximum);
            if (percent == next) return;
            percent = next;
            Notify();
            ZoomIn.Refresh();
            ZoomOut.Refresh();
        }
    }
}
