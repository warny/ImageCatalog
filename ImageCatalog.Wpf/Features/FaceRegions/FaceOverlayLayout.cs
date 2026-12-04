using ImageCatalog.Core;

namespace ImageCatalog.Wpf.Features.FaceRegions;

/// <summary>Describes a face box in display coordinates.</summary>
internal readonly record struct DisplayFaceBox(double X, double Y, double Width, double Height);

/// <summary>Projects an oriented normalized rectangle into a centered Uniform image slot.</summary>
internal static class FaceOverlayLayout
{
    /// <summary>Returns no drawable box for unloaded or invalid view dimensions.</summary>
    internal static DisplayFaceBox? Project(FaceRectangle face, double width, double height, double sourceWidth, double sourceHeight)
    {
        if (!Valid(width) || !Valid(height) || !Valid(sourceWidth) || !Valid(sourceHeight)) return null;
        double scale = double.Min(width / sourceWidth, height / sourceHeight);
        double drawnWidth = sourceWidth * scale, drawnHeight = sourceHeight * scale;
        return new((width - drawnWidth) / 2 + face.X * drawnWidth,
            (height - drawnHeight) / 2 + face.Y * drawnHeight, face.Width * drawnWidth, face.Height * drawnHeight);
    }

    /// <summary>Tests dimensions needed for an aspect-preserving transform.</summary>
    private static bool Valid(double value) => double.IsFinite(value) && value > 0;
}
