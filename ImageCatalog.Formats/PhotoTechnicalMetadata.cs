using ImageMagick;

namespace ImageCatalog.Formats;

/// <summary>Returns dimensions after EXIF orientation, plus optional source EXIF fields.</summary>
public sealed record PhotoTechnicalMetadata(uint Width, uint Height, int? Orientation, string? CaptureDate)
{
    /// <summary>Reads the first image header and EXIF without decoding a full raster.</summary>
    public static PhotoTechnicalMetadata Read(string path)
    {
        using var stream = File.OpenRead(path);
        return ReadHeader(stream, Path.GetExtension(path));
    }

    /// <summary>Pings one frame, then extracts header orientation and EXIF DateTimeOriginal.</summary>
    private static PhotoTechnicalMetadata ReadHeader(Stream stream, string extension)
    {
        var format = extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => MagickFormat.Jpeg, ".png" => MagickFormat.Png,
            ".gif" => MagickFormat.Gif, ".bmp" => MagickFormat.Bmp,
            _ => throw new InvalidDataException("Format d’image non pris en charge.")
        };
        using var image = new MagickImage();
        image.Ping(stream, new MagickReadSettings { Format = format, FrameIndex = 0, FrameCount = 1 });
        stream.Position = 0;
        var tags = format switch
        {
            MagickFormat.Jpeg => JpegExifReader.Read(stream),
            MagickFormat.Png => PhotoOrientation.ReadPng(stream),
            _ => []
        };
        int? orientation = tags.FirstOrDefault(tag => tag.Directory == "IFD0" && tag.TagId == 0x0112)?.Value is ushort value and >= 1 and <= 8
            ? value : null;
        string? raw = tags.FirstOrDefault(tag => tag.TagId == 0x9003)?.Value as string;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        string? captureDate = DateTime.TryParseExact(raw, "yyyy:MM:dd HH:mm:ss", culture,
            System.Globalization.DateTimeStyles.None, out var capture) ? capture.ToString("yyyy-MM-dd'T'HH:mm:ss", culture) : null;
        return orientation >= 5 ? new(image.Height, image.Width, orientation, captureDate) :
            new(image.Width, image.Height, orientation, captureDate);
    }
}
