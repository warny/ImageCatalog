using System.Globalization;
using System.Text;
using ImageCatalog.Core;
using ImageMagick;

namespace ImageCatalog.Faces;

/// <summary>Exports a reduced diagnostic copy with normalized face overlays in a non-catalogued format.</summary>
public static class FaceDiagnosticWriter
{
    /// <summary>Writes a new SVG with an embedded oriented JPEG and face rectangles.</summary>
    public static async Task WriteAsync(PhotoFaceDetection photo, string destination, CancellationToken token)
    {
        if (SourceStamp.Read(photo.Path) != photo.Stamp) throw new IOException($"Image modifiée : {photo.Path}");
        using var image = await FaceImages.OpenAsync(photo.Path, token, reducedJpeg: true);
        if (uint.Max(image.Width, image.Height) > 1024) image.Resize(1024, 1024);
        image.Strip();
        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{image.Width}\" height=\"{image.Height}\" viewBox=\"0 0 1 1\" preserveAspectRatio=\"none\">");
        svg.Append($"<image width=\"1\" height=\"1\" preserveAspectRatio=\"none\" href=\"data:image/jpeg;base64,{Convert.ToBase64String(image.ToByteArray(MagickFormat.Jpeg))}\"/>");
        foreach (var face in photo.Faces)
        {
            var box = face.Rectangle;
            svg.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{box.X:R}\" y=\"{box.Y:R}\" width=\"{box.Width:R}\" height=\"{box.Height:R}\" fill=\"none\" stroke=\"#ffbc35\" stroke-width=\"2\" vector-effect=\"non-scaling-stroke\"/>");
        }
        svg.Append("</svg>");
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(photo.Path) != photo.Stamp) throw new IOException($"Image modifiée : {photo.Path}");

        // CreateNew makes the output exclusive even if another run creates the same file concurrently.
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await target.WriteAsync(Encoding.UTF8.GetBytes(svg.ToString()), token);
    }
}
