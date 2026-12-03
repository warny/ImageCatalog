using System.Diagnostics;
using ImageCatalog.Core;
using ImageMagick;

namespace ImageCatalog.Faces;

/// <summary>Prepares the first frame from a bounded read-only source.</summary>
internal static class FaceImages
{


    /// <summary>Opens the original and delegates decoding to the bounded reader.</summary>
    internal static async Task<MagickImage> OpenAsync(string path, CancellationToken token, Action<FaceImageTimings>? observe = null)
    {
        long start = Stopwatch.GetTimestamp();
        using var stream = File.OpenRead(path);
        return await DecodeAsync(stream, Path.GetExtension(path), token, Stopwatch.GetElapsedTime(start), observe);
    }

    /// <summary>Checks header and file limits before allocating native pixels, then applies orientation once.</summary>
    private static async Task<MagickImage> DecodeAsync(Stream stream, string extension, CancellationToken token,
        TimeSpan open, Action<FaceImageTimings>? observe)
    {
        long start = Stopwatch.GetTimestamp();
        if (stream.Length > 96 * 1024 * 1024) throw new InvalidDataException("Original de plus de 96 Mio.");
        var format = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => MagickFormat.Jpeg,
            ".png" => MagickFormat.Png,
            ".gif" => MagickFormat.Gif,
            ".bmp" => MagickFormat.Bmp,
            _ => throw new InvalidDataException("Extension non prise en charge pour la détection.")
        };
        var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1, Format = format };
        var image = new MagickImage();
        try
        {
            image.Ping(stream, settings);
            if (image.Format is not (MagickFormat.Jpeg or MagickFormat.Png or MagickFormat.Gif or MagickFormat.Bmp
                or MagickFormat.Bmp2 or MagickFormat.Bmp3) || image.Width == 0 || image.Height == 0 ||
                image.Width > 16000 || image.Height > 16000 || (ulong)image.Width * image.Height > 64_000_000)
                throw new InvalidDataException("Format ou dimensions hors limites pour la détection.");
            stream.Position = 0;
            await image.ReadAsync(stream, settings, token);
            long decoded = Stopwatch.GetTimestamp();
            image.AutoOrient();
            observe?.Invoke(new(open, Stopwatch.GetElapsedTime(start, decoded), Stopwatch.GetElapsedTime(decoded)));
            token.ThrowIfCancellationRequested();
            return image;
        }
        catch (MagickException ex)
        {
            image.Dispose();
            throw new InvalidDataException("Image illisible pour la détection.", ex);
        }
        catch { image.Dispose(); throw; }
    }
}

/// <summary>Measures the original read, bounded decode and EXIF normalization separately.</summary>
public sealed record FaceImageTimings(TimeSpan Open, TimeSpan Decode, TimeSpan Orientation);

/// <summary>Extracts a portrait on demand from the original in its visual orientation.</summary>
public sealed class FacePreviewExtractor : IFacePreviewExtractor
{
    /// <inheritdoc />
    public async Task<byte[]> ExtractAsync(PhotoFaceDetection photo, DetectedFace face, CancellationToken token)
    {
        if (SourceStamp.Read(photo.Path) != photo.Stamp) throw new IOException($"Image modifiée : {photo.Path}");
        using var image = await FaceImages.OpenAsync(photo.Path, token);
        var r = face.Rectangle;
        int left = (int)double.Floor(r.X * image.Width), top = (int)double.Floor(r.Y * image.Height);
        uint right = (uint)double.Ceiling((r.X + r.Width) * image.Width);
        uint bottom = (uint)double.Ceiling((r.Y + r.Height) * image.Height);
        image.Crop(new MagickGeometry(left, top, uint.Min(image.Width, right) - (uint)left,
            uint.Min(image.Height, bottom) - (uint)top));
        image.ResetPage();
        if (uint.Max(image.Width, image.Height) > 256) image.Resize(256, 256);
        image.Strip();
        var result = image.ToByteArray(MagickFormat.Png);
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(photo.Path) != photo.Stamp) throw new IOException($"Image modifiée : {photo.Path}");
        return result;
    }
}
