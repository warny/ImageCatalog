using System.Windows;
using System.Windows.Media;
using ImageCatalog.Core;
using ImageCatalog.Formats;

namespace ImageCatalog.Wpf.Features.FaceRegions;

/// <summary>Draws a hit-test-transparent overlay over the shared gallery thumbnail slot.</summary>
public sealed class FaceOverlay : FrameworkElement
{
    private static readonly Pen Outline = CreateOutline();

    public static readonly DependencyProperty ManualProperty = DependencyProperty.Register(nameof(Manual),
        typeof(ManualRegion[]), typeof(FaceOverlay), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public ManualRegion[]? Manual { get => (ManualRegion[]?)GetValue(ManualProperty); set => SetValue(ManualProperty, value); }

    public static readonly DependencyProperty FacesProperty = DependencyProperty.Register(nameof(Faces),
        typeof(IReadOnlyList<DetectedFace>), typeof(FaceOverlay), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source),
        typeof(ImageSource), typeof(FaceOverlay), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<DetectedFace>? Faces { get => (IReadOnlyList<DetectedFace>?)GetValue(FacesProperty); set => SetValue(FacesProperty, value); }
    public ImageSource? Source { get => (ImageSource?)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Draws only the outlines; geometry is recalculated at every layout size.</summary>
    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        if (Source is not { } source) return;
        foreach (var region in Manual ?? [])
            if (FaceOverlayLayout.Project(region.Bounds, ActualWidth, ActualHeight, source.Width, source.Height) is { } area)
                context.DrawRectangle(null, new Pen(region.Person == null ? Brushes.Gold : Brushes.SpringGreen, 2),
                    new Rect(area.X, area.Y, area.Width, area.Height));
        if (Faces is not { Count: > 0 } faces) return;
        foreach (var face in faces)
            if (FaceOverlayLayout.Project(face.Rectangle, ActualWidth, ActualHeight, source.Width, source.Height) is { } box)
                context.DrawRectangle(null, Outline, new Rect(box.X, box.Y, box.Width, box.Height));
    }

    /// <summary>Creates a reusable constant-width outline in WPF display units.</summary>
    private static Pen CreateOutline()
    {
        var pen = new Pen(Brushes.Orange, 2);
        pen.Freeze();
        return pen;
    }
}
