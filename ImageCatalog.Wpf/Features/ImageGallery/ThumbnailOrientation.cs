namespace ImageCatalog.Wpf.Features.ImageGallery;

/// <summary>Reorders bounded thumbnail pixels according to the eight EXIF orientations.</summary>
public static class ThumbnailOrientation
{
    /// <summary>Copies packed 32-bit pixels to their displayed positions without resampling or cropping.</summary>
    public static (uint[] Pixels, int Width, int Height) Apply(uint[] pixels, int width, int height, int orientation)
    {
        if (orientation is < 2 or > 8) return (pixels, width, height);
        bool transpose = orientation >= 5;
        int targetWidth = transpose ? height : width;
        int targetHeight = transpose ? width : height;
        var target = new uint[pixels.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var (column, row) = orientation switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (height - 1 - y, x),
                    7 => (height - 1 - y, width - 1 - x),
                    _ => (y, width - 1 - x)
                };
                target[row * targetWidth + column] = pixels[y * width + x];
            }
        }
        return (target, targetWidth, targetHeight);
    }
}
