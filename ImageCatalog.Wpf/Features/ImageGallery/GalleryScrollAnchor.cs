namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Remembers the first visible image and the fractional offset within its row.</summary>
public readonly record struct GalleryScrollAnchor(int ImageIndex, double RowFraction)
{
    /// <summary>Translates a uniform-row pixel offset to an image anchor.</summary>
    public static GalleryScrollAnchor Capture(double offset, double extent, int rows, int columns)
    {
        if (extent <= 0 || rows <= 0 || columns <= 0) return default;
        double position = double.Clamp(offset * rows / extent, 0, rows);
        int row = int.Min((int)position, rows - 1);
        return new(row * columns, position - row);
    }

    /// <summary>Translates the image anchor back to a pixel offset after reflow.</summary>
    public double Restore(double extent, int rows, int columns) =>
        rows <= 0 || columns <= 0 ? 0 : (int.Min(ImageIndex / columns, rows - 1) + RowFraction) * extent / rows;
}
