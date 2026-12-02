using ImageCatalog.Core;

namespace ImageCatalog.Formats;

/// <summary>
/// Base class for image file wrappers that provide common functionality for different image formats.
/// Implements the IImageFile interface and provides abstract methods for opening previews and writing metadata.
/// </summary>
public abstract class ImageFile(string path, XmpSidecarWriter writer) : IImageFile
{
    /// <summary>
    /// Gets the absolute full path to the image file.
    /// </summary>
    public string Path { get; } = System.IO.Path.GetFullPath(path);

    /// <summary>
    /// Asynchronously reads and returns EXIF metadata from the image file.
    /// Parses date/time, focal length, aperture, shutter speed, ISO, camera model, and sequence number.
    /// </summary>
    /// <param name="ct">A cancellation token that can be used to cancel the operation.</param>
    /// <returns>A task containing an ExifData object with the extracted metadata.</returns>
    public async Task<ExifData> ReadExifAsync(CancellationToken ct)
    {
        var exif = new ExifData();
        await using var inputStream = new FileStream(Path, FileMode.Open, FileAccess.Read);

        var exifTags = JpegExifReader.Read(inputStream);

        foreach (var exifTag in exifTags)
        {
            // Get date/time original
            if (exifTag.TagId == 0x9C93 || exifTag.Directory == "DateTimeOriginal") // EXIF 1.2+ or IPTC 4.2
            {
                if (!string.IsNullOrEmpty(reader.StringValue))
                {
                    var dt = DateTime.ParseExact(reader.StringValue,
                        ("yyyy:MM'd HH':'mm:ss" + "Z").Split('\'')[0], null);
                    return new ExifData(dt, reader.GetValue("FocalLength", "35"),
                        reader.GetValue("Aperture", 2.8f), reader.GetValue("ShutterSpeedValue", 1.0f), reader.GetValue("ISOSpeedRatings", 100));
                }
            }
            // Get sequence number from image description for JPEG files
            else if (exifTag.Directory == "ImageDescription")
            {
                // Extract sequence number like "1234:5678"
                var parts = ((string)exifTag.Value).Split(':')[0].Trim();
                var numbers = string.Concat(parts.Select(c => c >= '0' && c <= '9' ? c.ToString() : "")).Split('_');
                if (numbers.Length > 1)
                {
                    return new ExifData(
                        reader.GetValue("DateTimeOriginal", DateTime.Now),
                        reader.GetValue("FocalLength", "35"), 
                        reader.GetValue("Aperture", 2.8f),
                        reader.GetValue("ShutterSpeedValue", 1.0f), 
                        reader.GetValue("ISOSpeedRatings", 100));
                }
            }
            // Get make and model
            else if (reader.Name == "Make" || reader.TagId == "0x927C")
            {
                var make = reader.StringValue ?? string.Empty;
                return new ExifData(reader.GetValue("DateTimeOriginal", DateTime.Now),
                    reader.GetValue("FocalLength", "35"), reader.GetValue("Aperture", 2.8f),
                    reader.GetValue("ShutterSpeedValue", 1.0f), reader.GetValue("ISOSpeedRatings", 100));
            }
        }

        return new ExifData(reader.GetValue("DateTimeOriginal", DateTime.Now),
            reader.GetValue("FocalLength", "35"), reader.GetValue("Aperture", 2.8f),
            reader.GetValue("ShutterSpeedValue", 1.0f), reader.GetValue("ISOSpeedRatings", 100));
    }

    /// <summary>
    /// Asynchronously opens and generates a 512x512 pixel preview of the image in PNG format.
    /// Uses ImageMagick to read the first frame, auto-orient, resize to center fill, strip layers,
    /// and output as PNG encoding to a MemoryStream.
    /// </summary>
    /// <param name="ct">A cancellation token that can be used to cancel the operation.</param>
    /// <returns>A byte array containing the preview image data.</returns>
    public async Task<byte[]> OpenPreviewAsync(CancellationToken ct)
    {
        await using var input = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var image = new MagickImage();
        await image.ReadAsync(input, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 }, ct);
        image.AutoOrient();
        image.Resize(new MagickGeometry(512, 512) { FillArea = true });
        image.Extent(512, 512, Gravity.Center);
        image.Strip();
        await using var output = new MemoryStream();
        await image.WriteAsync(output, MagickFormat.Png, ct);
        return output.ToArray();
    }

    /// <summary>
    /// Writes metadata from a PhotoText instance to the associated XMP sidecar file.
    /// Validates the input text and updates the XMP document with title, description, keywords, EXIF, and subjects.
    /// Preserves previous XMP revisions and creates backups if the file existed before modification.
    /// </summary>
    /// <param name="text">The PhotoText instance containing metadata to write.</param>
    /// <param name="exif">Optional ExifData containing EXIF metadata like camera settings.</param>
    /// <param name="ct">A cancellation token that can be used to cancel the operation.</param>
    public Task WriteMetadataAsync(PhotoText text, ExifData? exif, CancellationToken ct) => writer.WriteAsync(Path, text, exif, ct);
}

/// <summary>
/// Wrapper class for JPEG images (both .jpg and .jpeg extensions).
/// Inherits common functionality from ImageFile base class.
/// </summary>
public sealed class JpegImageFile(string path, XmpSidecarWriter writer) : ImageFile(path, writer);

/// <summary>
/// Wrapper class for PNG images (.png extension).
/// Inherits common functionality from ImageFile base class.
/// </summary>
public sealed class PngImageFile(string path, XmpSidecarWriter writer) : ImageFile(path, writer);

/// <summary>
/// Wrapper class for GIF images (.gif extension).
/// Inherits common functionality from ImageFile base class.
/// </summary>
public sealed class GifImageFile(string path, XmpSidecarWriter writer) : ImageFile(path, writer);

/// <summary>
/// Wrapper class for BMP images (.bmp extension).
/// Inherits common functionality from ImageFile base class.
/// </summary>
public sealed class BmpImageFile(string path, XmpSidecarWriter writer) : ImageFile(path, writer);
