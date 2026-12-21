namespace ImageCatalog.Core;

/// <summary>A bounded, nonempty crop in the oriented raster.</summary>
public readonly record struct FaceValidationCrop(int X, int Y, int Width, int Height)
{
    public const double MinimumFactor = 1, MaximumFactor = 2.5, DefaultFactor = 1.8;

    /// <summary>Expands around the face centre and moves the crop inward before rounding its outer edges.</summary>
    public static FaceValidationCrop Create(FaceRectangle face, int width, int height, double factor)
    {
        ArgumentNullException.ThrowIfNull(face);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (!double.IsFinite(factor) || factor is < MinimumFactor or > MaximumFactor)
            throw new ArgumentOutOfRangeException(nameof(factor));
        var (left, right) = Axis(face.X, face.Width, width, factor);
        var (top, bottom) = Axis(face.Y, face.Height, height, factor);
        return new(left, top, right - left, bottom - top);
    }

    /// <summary>Accepts the proportional rounding of an oriented preview within one pixel.</summary>
    public static bool MatchesAspect(int renderedWidth, int renderedHeight, int width, int height) =>
        renderedWidth > 0 && renderedHeight > 0 && width > 0 && height > 0 &&
        double.Abs(renderedWidth * (double)height - renderedHeight * (double)width) <= int.Max(width, height);

    /// <summary>Clamps one axis without padding and preserves an enclosing integer rectangle.</summary>
    private static (int Start, int End) Axis(double origin, double extent, int dimension, double factor)
    {
        double length = double.Min(1, extent * factor);
        double start = double.Clamp(origin + (extent - length) / 2, 0, 1 - length);
        int first = int.Clamp((int)double.Floor(SnapPixelBoundary(start * dimension)), 0, dimension - 1);
        int last = int.Clamp((int)double.Ceiling(SnapPixelBoundary(double.Min(1, start + length) * dimension)), first + 1, dimension);
        return (first, last);
    }

    /// <summary>Removes arithmetic noise at exact pixel boundaries before outward rounding.</summary>
    private static double SnapPixelBoundary(double coordinate)
    {
        double nearest = double.Round(coordinate);
        double tolerance = 4 * (double.BitIncrement(coordinate) - coordinate);
        return double.Abs(coordinate - nearest) <= tolerance ? nearest : coordinate;
    }
}
