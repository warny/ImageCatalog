using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.FaceRegions;

namespace ImageCatalog.Wpf.WindowsTests;

internal static partial class Program
{
    /// <summary>Renders a real WPF overlay before and after recycling its data.</summary>
    private static void CheckFaceOverlayRendering()
    {
        var bitmap = BitmapSource.Create(100, 50, 96, 96, PixelFormats.Bgra32, null, new byte[100 * 50 * 4], 400);
        var overlay = new FaceOverlay
        {
            Source = bitmap, Faces = [new(new(.25f, .25f, .5f, .5f), .95f)], IsHitTestVisible = false
        };
        overlay.Measure(new Size(200, 200));
        overlay.Arrange(new Rect(0, 0, 200, 200));
        overlay.UpdateLayout();
        var pixels = Rasterize(overlay);
        if (AlphaAt(pixels, 80, 75) == 0 || AlphaAt(pixels, 80, 55) != 0 || AlphaAt(pixels, 80, 100) != 0)
            throw new InvalidOperationException("The overlay should outline the face inside the letterboxed image.");
        overlay.Faces = null;
        overlay.UpdateLayout();
        if (Rasterize(overlay).Any(value => value != 0))
            throw new InvalidOperationException("A recycled overlay must clear its previous outlines.");
    }

    /// <summary>Captures transparent and outlined pixels without painting the source bitmap.</summary>
    private static byte[] Rasterize(Visual overlay)
    {
        var target = new RenderTargetBitmap(200, 200, 96, 96, PixelFormats.Pbgra32);
        target.Render(overlay);
        var pixels = new byte[200 * 200 * 4];
        target.CopyPixels(pixels, 800, 0);
        return pixels;
    }

    /// <summary>Reads opacity at an integer display coordinate.</summary>
    private static byte AlphaAt(byte[] pixels, int x, int y) => pixels[(y * 200 + x) * 4 + 3];
}
