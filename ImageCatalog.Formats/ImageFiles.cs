using System.Globalization;
using ImageMagick;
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
    /// Reads EXIF metadata from a JPEG file.
    /// </summary>
    public virtual Task<ExifData> ReadExifAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new ExifData());
    }

    /// <summary>
    /// Maps decoded TIFF fields from their respective directories to catalog metadata.
    /// </summary>
    protected static ExifData ToExifData(IReadOnlyList<JpegExifTag> tags)
    {
        var fields = tags.ToLookup(tag => (tag.Directory, tag.TagId), tag => tag.Value);
        var date = Field("Exif", 0x9003);
        return new ExifData
        {
            DateTimeOriginal = DateTime.TryParseExact(date, "yyyy:MM:dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
                ? timestamp.ToString("o", CultureInfo.InvariantCulture)
                : string.Empty,
            SequenceNumber = new string([.. Field("IFD0", 0x010E).Split(':')[0].Where(char.IsAsciiDigit)]),
            CameraModel = (Field("IFD0", 0x010F) + " " + Field("IFD0", 0x0110)).Trim(),
            FocalLength = Field("Exif", 0x920A),
            Aperture = Field("Exif", 0x829D),
            ShutterSpeed = Field("Exif", 0x829A),
            IsoSpeed = Field("Exif", 0x8833) is { Length: > 0 } speed ? speed : Field("Exif", 0x8827),
            LensSerialNumber = Field("Exif", 0xA435),
            LensConstruction = Field("Exif", 0xA434)
        };

        /// <summary>Formats decoded EXIF values using a culture-independent representation.</summary>
        string Field(string directory, ushort id)
        {
            var value = fields[(directory, id)].FirstOrDefault();
            return value switch
            {
                object[] values => string.Join(", ", values.Select(element => Convert.ToString(element, CultureInfo.InvariantCulture))),
                ExifRational { Denominator: 0 } => string.Empty,
                _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
            };
        }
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

    /// <inheritdoc />
    public Task<SidecarWriteResult> EnsureMetadataAsync(PhotoText text, ExifData? exif, CancellationToken ct) =>
        writer.EnsureAsync(Path, text, exif, ct);
}

/// <summary>
/// Wrapper class for JPEG images (both .jpg and .jpeg extensions).
/// Inherits common functionality from ImageFile base class.
/// </summary>
public sealed class JpegImageFile(string path, XmpSidecarWriter writer) : ImageFile(path, writer)
{
    /// <summary>
    /// Opens the JPEG and delegates binary EXIF parsing to the JPEG reader.
    /// </summary>
    public override Task<ExifData> ReadExifAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tags = JpegExifReader.Read(Path);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ToExifData(tags));
    }
}

/// <summary>
/// Wrapper class for PNG images (.png extension).
/// Inherits common functionality from ImageFile base class.
/// </summary>
public sealed class PngImageFile(string path, XmpSidecarWriter writer) : ImageFile(path, writer)
{
    /// <summary>
    /// Opens the PNG and delegates EXIF profile extraction to ImageMagick.
    /// </summary>
    public override Task<ExifData> ReadExifAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(Path);
        return Task.FromResult(ReadExif(input, ct));
    }

    /// <summary>
    /// Reads the PNG profile and passes its binary TIFF payload to the shared EXIF parser.
    /// </summary>
    private static ExifData ReadExif(Stream input, CancellationToken ct)
    {
        using var image = new MagickImage();
        image.Ping(input);
        ct.ThrowIfCancellationRequested();
        var profile = image.GetExifProfile();
        if (profile is null) return new ExifData();

        ReadOnlySpan<byte> tiff = profile.ToByteArray();
        // Image profiles may prefix the TIFF header with the six-byte EXIF identifier.
        if (tiff.StartsWith("Exif\0\0"u8)) tiff = tiff[6..];
        List<JpegExifTag> tags = [];
        JpegExifReader.ParseExif(tiff, tags);
        return ToExifData(tags);
    }
}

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
