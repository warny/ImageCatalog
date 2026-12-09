using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Index;
using ImageMagick;

namespace ImageCatalog.RecognitionPipeline;

/// <summary>Holds the bounded oriented RGB raster for one photograph.</summary>
internal sealed class AlignedFaceImage(byte[] pixels, int width, int height)
{
    internal const int Edge = 112;
    private static readonly (double X, double Y)[] Template =
        [(38.2946, 51.6963), (73.5318, 51.5014), (56.0252, 71.7366), (41.5493, 92.3655), (70.7299, 92.2041)];

    /// <summary>Decodes once with the same orientation and resource bounds as the detector.</summary>
    internal static async Task<AlignedFaceImage> OpenAsync(RecognitionPhoto photo, CancellationToken token)
    {
        using var image = await FaceImages.OpenAsync(photo.Path!, token).ConfigureAwait(false);
        if (image.Width != photo.Width || image.Height != photo.Height)
            throw new InvalidDataException("Dimensions différentes de la détection applicable.");
        using var collection = image.GetPixels();
        return new(collection.ToByteArray(PixelMapping.RGB) ?? throw new InvalidDataException("Raster RGB indisponible."),
            (int)image.Width, (int)image.Height);
    }

    /// <summary>Fits a similarity transform from the five landmarks and samples a fixed RGB tensor.</summary>
    internal float[] Prepare(FaceLandmarks landmarks)
    {
        FacePoint[] points = [landmarks.RightEye, landmarks.LeftEye, landmarks.Nose, landmarks.RightMouthCorner, landmarks.LeftMouthCorner];
        double meanX = points.Average(p => (double)p.X) * width, meanY = points.Average(p => (double)p.Y) * height;
        double targetX = Template.Average(p => p.X), targetY = Template.Average(p => p.Y);
        double dot = 0, cross = 0, norm = 0;
        for (int i = 0; i < points.Length; i++)
        {
            double x = points[i].X * width - meanX, y = points[i].Y * height - meanY;
            double u = Template[i].X - targetX, v = Template[i].Y - targetY;
            dot += x * u + y * v;
            cross += x * v - y * u;
            norm += x * x + y * y;
        }
        if (norm < 1e-6) throw new InvalidDataException("Points caractéristiques confondus.");
        double a = dot / norm, b = cross / norm, scale = a * a + b * b;
        if (scale < 1e-12) throw new InvalidDataException("Alignement dégénéré.");

        // Invert the transform and write planar R, G and B values in the model's original 0–255 range.
        var tensor = new float[3 * Edge * Edge];
        for (int y = 0; y < Edge; y++)
        for (int x = 0; x < Edge; x++)
        {
            double u = x - targetX, v = y - targetY;
            double sourceX = (a * u + b * v) / scale + meanX, sourceY = (a * v - b * u) / scale + meanY;
            if (sourceX <= -1 || sourceY <= -1 || sourceX >= width || sourceY >= height) continue;
            int left = (int)double.Floor(sourceX), top = (int)double.Floor(sourceY);
            double dx = sourceX - left, dy = sourceY - top;
            for (int channel = 0; channel < 3; channel++)
                tensor[channel * Edge * Edge + y * Edge + x] = (float)double.Round(
                    (1 - dy) * ((1 - dx) * Pixel(left, top, channel) + dx * Pixel(left + 1, top, channel)) +
                    dy * ((1 - dx) * Pixel(left, top + 1, channel) + dx * Pixel(left + 1, top + 1, channel)));
        }
        return tensor;
    }

    /// <summary>Samples one channel with a constant black border.</summary>
    private byte Pixel(int x, int y, int channel) =>
        (uint)x < width && (uint)y < height ? pixels[3 * (y * width + x) + channel] : (byte)0;
}
