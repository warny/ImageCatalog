using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails.Interop;

namespace ImageCatalog.Wpf.WindowsTests;

internal static partial class Program
{
    /// <summary>Exercises real WIC publication, cache-only COM calls and detached bitmap lifetimes.</summary>
    private static async Task CheckThumbnailProvidersAsync()
    {
        var root = Directory.CreateTempSubdirectory("imagecatalog-native-thumbs-");
        try
        {
            var photo = Path.Combine(root.FullName, "Été 2026.JPG");
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, ".thumb"));
            var cached = Path.Combine(directory.FullName, "Été 2026.JPG.jpg");
            WriteJpeg(photo, 480, 240);
            WriteJpeg(cached, 60, 30);
            var loader = new ThumbnailLoader();
            loader.OpenDirectory(root.FullName);
            var results = new List<ThumbnailResult<BitmapSource>>();
            await foreach (var result in loader.StreamAsync(photo, default)) results.Add(result);
            if (results.Count != 2 || results[0] is not { Source: ThumbnailSource.NasCache, Width: 60, Height: 30 } ||
                results[1] is not { Source: ThumbnailSource.Original, Width: 384, Height: 192 } ||
                results.Any(result => !result.Pixels.IsFrozen))
                throw new InvalidOperationException("The native loader must publish the NAS raster before the WIC original.");

            // Optional already-cached local, mapped or UNC path from the interactive Windows host.
            var probe = Environment.GetEnvironmentVariable("IMAGECATALOG_TEST_THUMBNAIL") ?? photo;
            using var process = Process.GetCurrentProcess();
            int hits = await Task.Run(() =>
            {
                _ = WindowsThumbnailCache.Read(probe, default);
                var before = GetGuiResources(process.Handle, 0);
                int hits = 0;
                for (int i = 0; i < 32; i++)
                {
                    if (WindowsThumbnailCache.Read(probe, default) is not { } entry) continue;
                    hits++;
                    var pixel = new byte[4];
                    entry.Bitmap.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), pixel, 4, 0);
                }
                if (GetGuiResources(process.Handle, 0) > before + 4)
                    throw new InvalidOperationException("Repeated thumbnail queries leaked GDI handles.");
                return hits;
            });
            Console.WriteLine($"Cache Windows : {hits}/32 consultations positives.");
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Writes a native WIC JPEG fixture with known dimensions.</summary>
    private static void WriteJpeg(string path, int width, int height)
    {
        var encoder = new JpegBitmapEncoder();
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null,
            new byte[width * height * 3], width * 3);
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    /// <summary>Reports the current process count of native GDI handles.</summary>
    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);
}
