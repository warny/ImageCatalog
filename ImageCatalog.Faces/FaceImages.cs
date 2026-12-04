using System.Diagnostics;
using ImageCatalog.Core;
using ImageMagick;

namespace ImageCatalog.Faces;

/// <summary>Prepares the first frame from a bounded read-only source.</summary>
internal static class FaceImages
{
    /// <summary>Opens the original and delegates decoding to the bounded reader.</summary>
    internal static async Task<MagickImage> OpenAsync(string path, CancellationToken token,
        Action<FaceImageTimings>? observe = null, bool reducedJpeg = false)
    {
        long start = Stopwatch.GetTimestamp();
        using var stream = File.OpenRead(path);
        return await DecodeAsync(stream, Path.GetExtension(path), token, Stopwatch.GetElapsedTime(start), observe, reducedJpeg);
    }

    /// <summary>Checks header and file limits before allocating native pixels, then applies orientation once.</summary>
    private static async Task<MagickImage> DecodeAsync(Stream stream, string extension, CancellationToken token,
        TimeSpan open, Action<FaceImageTimings>? observe, bool reducedJpeg)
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
            Validate(image, format);
            var (width, height) = (image.Width, image.Height);
            bool reduce = reducedJpeg && format == MagickFormat.Jpeg && uint.Max(width, height) > 1280;
            if (reduce)
            {
                // The JPEG coder fits the minimum of the two scale ratios. A square hint can enlarge a panorama.
                ulong longest = uint.Max(width, height);
                ulong hintWidth = ulong.Max(1, width * 1280UL / longest);
                ulong hintHeight = ulong.Max(1, height * 1280UL / longest);
                settings.SetDefine(MagickFormat.Jpeg, "size", FormattableString.Invariant($"{hintWidth}x{hintHeight}"));
            }
            stream.Position = 0;
            await image.ReadAsync(stream, settings, token);
            Validate(image, format);
            if ((!reduce && (image.Width != width || image.Height != height)) || (reduce &&
                (image.Width > width || image.Height > height ||
                 long.Abs((long)image.Width * height - (long)image.Height * width) > (long)width + height)))
                throw new InvalidDataException($"Dimensions décodées incohérentes avec l’en-tête ({width}×{height} → {image.Width}×{image.Height}, {image.Orientation}).");
            bool transpose = (int)image.Orientation is >= 5 and <= 8;
            long decoded = Stopwatch.GetTimestamp();
            image.AutoOrient();
            image.ResetPage();
            observe?.Invoke(new(open, Stopwatch.GetElapsedTime(start, decoded), Stopwatch.GetElapsedTime(decoded),
                transpose ? height : width, transpose ? width : height, image.Width, image.Height));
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

    /// <summary>Checks the effective codec and the bounded raster before and after decoding.</summary>
    private static void Validate(MagickImage image, MagickFormat expected)
    {
        bool matches = image.Format == expected ||
            (expected == MagickFormat.Bmp && image.Format is MagickFormat.Bmp2 or MagickFormat.Bmp3);
        if (!matches || image.Width is 0 or > 16000 || image.Height is 0 or > 16000 ||
            (ulong)image.Width * image.Height > 64_000_000)
            throw new InvalidDataException("Format ou dimensions hors limites pour la détection.");
    }

}

/// <summary>Measures the original read, bounded decode and EXIF normalization separately.</summary>
public sealed record FaceImageTimings(TimeSpan Open, TimeSpan Decode, TimeSpan Orientation,
    uint ReferenceWidth, uint ReferenceHeight, uint DecodedWidth, uint DecodedHeight);

/// <summary>Extracts a portrait on demand from the original in its visual orientation.</summary>
public sealed class FacePreviewExtractor(Action<FaceImageTimings>? observe = null)
    : IFacePreviewExtractor, IFacePortraitBatchExtractor
{
    public const int MaximumBatchPortraits = 64;

    /// <inheritdoc />
    public async Task<byte[]> ExtractAsync(PhotoFaceDetection photo, DetectedFace face, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Verify(photo);
        using var image = await FaceImages.OpenAsync(photo.Path, token, observe);
        CheckDimensions(photo, image);
        var png = Encode(image, face, token);
        Verify(photo);
        return png;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FacePortrait>> ExtractBatchAsync(PhotoFaceDetection photo,
        IReadOnlyList<FaceOccurrence> occurrences, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var requested = occurrences.Take(MaximumBatchPortraits + 1).ToArray();
        if (requested.Length > MaximumBatchPortraits) throw new ArgumentOutOfRangeException(nameof(occurrences));
        if (requested.Length == 0) return [];
        var known = photo.Occurrences.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in requested)
            if (item is null || !seen.Add(item.Id) || !known.TryGetValue(item.Id, out var occurrence) || occurrence != item)
                throw new ArgumentException("Occurrences dupliquées ou incompatibles avec la détection.", nameof(occurrences));
        Verify(photo);
        using var image = await FaceImages.OpenAsync(photo.Path, token, observe);
        CheckDimensions(photo, image);
        var portraits = new FacePortrait[requested.Length];
        for (int i = 0; i < requested.Length; i++)
        {
            var occurrence = requested[i];
            portraits[i] = new(occurrence.Id, Encode(image, occurrence.Face, token));
        }
        Verify(photo);
        return Array.AsReadOnly(portraits);
    }

    /// <summary>Copies only the selected rectangle and encodes a bounded PNG without mutating the source.</summary>
    private static byte[] Encode(MagickImage image, DetectedFace face, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var r = face.Rectangle;
        int left = (int)double.Floor((double)r.X * image.Width);
        int top = (int)double.Floor((double)r.Y * image.Height);
        uint right = uint.Max((uint)left + 1, (uint)double.Ceiling(((double)r.X + r.Width) * image.Width));
        uint bottom = uint.Max((uint)top + 1, (uint)double.Ceiling(((double)r.Y + r.Height) * image.Height));
        using var crop = image.CloneArea(left, top, uint.Min(image.Width, right) - (uint)left,
            uint.Min(image.Height, bottom) - (uint)top);
        crop.ResetPage();
        if (uint.Max(crop.Width, crop.Height) > 256) crop.Resize(256, 256);
        crop.Strip();
        var result = crop.ToByteArray(MagickFormat.Png);
        token.ThrowIfCancellationRequested();
        return result;
    }

    /// <summary>Rejects geometry referring to a different decoded image size.</summary>
    private static void CheckDimensions(PhotoFaceDetection photo, MagickImage image)
    {
        if (image.Width != photo.Width || image.Height != photo.Height)
            throw new InvalidDataException("Dimensions de référence incompatibles avec l’original orienté.");
    }

    /// <summary>Rejects an original whose source stamp has changed.</summary>
    private static void Verify(PhotoFaceDetection photo)
    {
        if (SourceStamp.Read(photo.Path) != photo.Stamp) throw new IOException($"Image modifiée : {photo.Path}");
    }
}
