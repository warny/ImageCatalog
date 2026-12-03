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
        var loader = new ThumbnailLoader();
        try
        {
            var photo = Path.Combine(root.FullName, "Été 2026.JPG");
            var directory = Directory.CreateDirectory(Path.Combine(root.FullName, ".thumb"));
            var cached = Path.Combine(directory.FullName, "Été 2026.JPG.jpg");
            WriteJpeg(photo, 480, 240);
            WriteJpeg(cached, 60, 30);
            loader.OpenDirectory(root.FullName, [photo]);
            var results = new List<ThumbnailResult<BitmapSource>>();
            await foreach (var result in loader.StreamAsync(photo, default)) results.Add(result);
            if (results.Count != 2 || results[0] is not { Source: ThumbnailSource.SubDirectoryCache, Width: 60, Height: 30 } ||
                results[1] is not { Source: ThumbnailSource.Original, Width: 384, Height: 192 } ||
                results.Any(result => !result.Pixels.IsFrozen))
                throw new InvalidOperationException("The native loader must publish the NAS raster before the WIC original.");

            var miss = Path.Combine(root.FullName, $"{Guid.NewGuid():N}.jpg");
            if (await Task.Run(() => WindowsThumbnailCache.Read(miss, default)) is not null)
                throw new InvalidOperationException("A nonexistent image must miss the Windows cache.");
            Console.WriteLine("Cache Windows absent : test réussi.");

            var probe = Environment.GetEnvironmentVariable("IMAGECATALOG_TEST_THUMBNAIL");
            if (string.IsNullOrWhiteSpace(probe))
                Console.WriteLine("Cache Windows présent / handles GDI : test non exécuté (IMAGECATALOG_TEST_THUMBNAIL absent).");
            else
                await Task.Run(() => CheckWindowsHits(probe));
        }
        finally
        {
            await loader.CloseDirectoryAsync();
            root.Delete(recursive: true);
        }
    }

    /// <summary>Requires real cached pixels on each lookup before asserting native handle stability.</summary>
    private static void CheckWindowsHits(string probe)
    {
        if (WindowsThumbnailCache.Read(probe, default) is not { } warmup)
            throw new InvalidOperationException("Le chemin de test fourni ne contient aucune miniature dans le cache Windows.");
        CheckDetached(warmup.Bitmap);
        using var process = Process.GetCurrentProcess();
        var before = GetGuiResources(process.Handle, 0);
        for (int i = 0; i < 32; i++)
        {
            if (WindowsThumbnailCache.Read(probe, default) is not { } hit)
                throw new InvalidOperationException($"Consultation positive attendue à l’itération {i + 1}.");
            CheckDetached(hit.Bitmap);
        }
        if (GetGuiResources(process.Handle, 0) > before + 4)
            throw new InvalidOperationException("Repeated thumbnail queries leaked GDI handles.");
        Console.WriteLine("Cache Windows présent : 32 consultations positives, pixels détachés et handles GDI vérifiés.");
    }

    /// <summary>Reads the frozen pixels after the cache call has already released its COM objects.</summary>
    private static void CheckDetached(BitmapSource bitmap)
    {
        if (!bitmap.IsFrozen || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            throw new InvalidOperationException("Le cache Windows doit retourner un raster gelé et utilisable.");
        bitmap.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), new byte[4], 4, 0);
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
