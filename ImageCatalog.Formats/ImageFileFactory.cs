using ImageCatalog.Core;

namespace ImageCatalog.Formats;

/// <summary>
/// Factory class responsible for creating and managing image file instances based on their format.
/// Provides methods to generate sidecar XMP paths and open images in the appropriate format-specific wrapper.
/// </summary>
public sealed class ImageFileFactory(XmpSidecarWriter writer) : IImageFileFactory
{
    /// <summary>
    /// Generates the path to the associated XMP sidecar file for a given image path.
    /// Uses the naming convention configured on the sidecar writer.
    /// </summary>
    /// <param name="path">Absolute or relative path to the image file.</param>
    /// <returns>The full path to the XMP sidecar file (with optional .xmp extension).</returns>
    public string SidecarPath(string path) => writer.GetPath(path);

    /// <summary>
    /// Opens an image file and returns the corresponding format-specific image wrapper instance.
    /// Automatically detects the image format from the file extension and creates appropriate wrapper.
    /// Supports JPG, PNG, GIF, and BMP formats.
    /// </summary>
    /// <param name="path">Absolute or relative path to the image file to open.</param>
    /// <returns>The corresponding IImageFile instance for the detected format.</returns>
    /// <exception cref="NotSupportedException">Thrown when the image format is not supported.</exception>
    public IImageFile Open(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => new JpegImageFile(path, writer),
        ".png" => new PngImageFile(path, writer),
        ".gif" => new GifImageFile(path, writer),
        ".bmp" => new BmpImageFile(path, writer),
        _ => throw new NotSupportedException(path)
    };
}
