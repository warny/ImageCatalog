using System.Diagnostics;
using ImageCatalog.Core;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.People;
using ImageCatalog.Wpf.Features.Settings;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Checks crop geometry independently of WPF and its agreement with oriented overlays.</summary>
    private static void CheckValidationCrops()
    {
        var centred = new FaceRectangle(.375f, .375f, .25f, .25f);
        Assert(FaceValidationCrop.Create(centred, 160, 80, 1) == new FaceValidationCrop(60, 30, 40, 20),
            "Factor one encloses the face without adding context.");
        Assert(FaceValidationCrop.Create(centred, 160, 80, 1.8) == new FaceValidationCrop(44, 22, 72, 36),
            "The default factor multiplies both dimensions around the centre.");
        foreach (var (w, h) in new[] { (400, 200), (200, 400), (256, 256) })
        foreach (var face in new[] { new FaceRectangle(0, 0, .125f, .125f),
            new FaceRectangle(.875f, .875f, .125f, .125f), new FaceRectangle(0, .7f, .125f, .1f),
            new FaceRectangle(.7f, 0, .1f, .125f), new FaceRectangle(.499f, .499f, .002f, .002f),
            new FaceRectangle(.025f, .025f, .95f, .95f) })
        {
            var crop = FaceValidationCrop.Create(face, w, h, 2.5);
            var extent = FaceOverlayLayout.Project(face, w, h, w, h)!.Value;
            Assert(crop.X >= 0 && crop.Y >= 0 && crop.Width > 0 && crop.Height > 0 &&
                crop.X + crop.Width <= w && crop.Y + crop.Height <= h &&
                crop.X <= extent.X && crop.Y <= extent.Y &&
                crop.X + crop.Width >= extent.X + extent.Width && crop.Y + crop.Height >= extent.Y + extent.Height,
                "The crop stays in bounds and encloses the plotted face even at an edge.");
        }

        uint[][] expected =
        [
            [1, 2, 3, 4, 5, 6], [3, 2, 1, 6, 5, 4], [6, 5, 4, 3, 2, 1], [4, 5, 6, 1, 2, 3],
            [1, 4, 2, 5, 3, 6], [4, 1, 5, 2, 6, 3], [6, 3, 5, 2, 4, 1], [3, 6, 2, 5, 1, 4]
        ];
        for (int orientation = 1; orientation <= 8; orientation++)
        {
            var (pixels, w, h) = ThumbnailOrientation.Apply([1, 2, 3, 4, 5, 6], 3, 2, orientation);
            int i = Array.IndexOf(expected[orientation - 1], 2u);
            var face = new FaceRectangle((i % w + .1f) / w, (i / w + .1f) / h, .8f / w, .8f / h);
            var crop = FaceValidationCrop.Create(face, w, h, 1);
            var projected = FaceOverlayLayout.Project(face, w, h, w, h)!.Value;
            Assert(crop is { Width: 1, Height: 1 } && pixels[crop.Y * w + crop.X] == 2 &&
                (int)projected.X == crop.X && (int)projected.Y == crop.Y,
                $"Crop and overlay use the same oriented pixel for EXIF {orientation}.");
        }
        foreach (var input in new[] { (0, 10, 1d), (10, -1, 1d), (10, 10, double.NaN), (10, 10, double.PositiveInfinity), (10, 10, 3d) })
        {
            try
            {
                _ = FaceValidationCrop.Create(centred, input.Item1, input.Item2, input.Item3);
                Assert(false, "Invalid dimensions or factor must be refused.");
            }
            catch (ArgumentOutOfRangeException) { Assert(true, "Rejected invalid crop input."); }
        }
        Assert(!FaceValidationCrop.MatchesAspect(250, 250, 400, 200) &&
            FaceValidationCrop.MatchesAspect(385, 192, 400, 200), "External crops cannot qualify by a mismatched aspect.");
    }

    /// <summary>Checks shared source versions, eviction and independent consumers.</summary>
    private static async Task CheckValidationRasterCacheAsync()
    {
        int reads = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new SharedPeopleImageCache<(Guid Photo, int Version, int Edge), string>(32, async (key, token) =>
        {
            Interlocked.Increment(ref reads);
            started.TrySetResult();
            await finish.Task.WaitAsync(token);
            return $"{key.Version}/{key.Edge}";
        }, _ => 18);
        var photo = Guid.NewGuid();
        var key = (photo, 1, 768);
        using var recycled = new CancellationTokenSource();
        var first = cache.ReadAsync(key, recycled.Token);
        var other = cache.ReadAsync(key, default);
        await started.Task;
        recycled.Cancel();
        try { await first; Assert(false, "A retired tile must not receive pixels."); }
        catch (OperationCanceledException) { }
        finish.SetResult();
        Assert(await other == "1/768" && reads == 1, "Two occurrences share a source decode; cancelling one preserves the other.");
        Assert(await cache.ReadAsync((photo, 2, 768), default) == "2/768" && cache.EstimatedBytes == 18 && reads == 2,
            "A new content version cannot reuse the previous raster and stays inside the LRU budget.");
        cache.InvalidateWhere(k => k.Photo == photo);
        Assert(cache.EstimatedBytes == 0 &&
            await cache.ReadAsync((photo, 2, 1280), default) == "2/1280" && reads == 3,
            "Technical invalidation and a different decode bucket request new pixels.");
    }

    /// <summary>Round-trips display preferences alongside the existing analysis and recognition settings.</summary>
    private static async Task CheckValidationPreferencesAsync(string folder)
    {
        var store = new PreferencesStore(Path.Combine(folder, "gallery-prefs.json"));
        var recognition = new RecognitionPreferences("local-sface.onnx");
        await store.SaveAsync(new CatalogPreferences(Model: "my-ollama") { Recognition = recognition });
        var settings = new SettingsViewModel(store, new SettingsDialogStub(_ => false));
        await settings.InitializeAsync();
        Assert(settings.Current.PeopleGallery is { Mode: FaceValidationMode.Expanded, CropFactor: 1.8 },
            "Gallery defaults are available before the first change.");
        settings.UpdatePeopleGallery(new(FaceValidationMode.Photographs, 192, 2.1, OccurrenceSort.Review));
        var toggle = settings.ToggleFaceRegionsAsync();
        await settings.SavePeopleGalleryAsync();
        await toggle;
        var saved = await store.LoadAsync();
        Assert(saved.PeopleGallery == settings.Current.PeopleGallery && saved.Recognition == recognition &&
            saved.Model == "my-ollama" && !saved.ShowFaceRegions, "Gallery and region preferences preserve model and Ollama settings.");
    }

    /// <summary>Measures a simulated viewport using the shared raster cache and real crop arithmetic.</summary>
    private static async Task RunValidationBenchmarkAsync()
    {
        foreach (int total in new[] { 20, 100, 500 })
        {
            int decodes = 0;
            using var cache = new SharedPeopleImageCache<int, byte[]>(32L << 20, (_, _) =>
            {
                Interlocked.Increment(ref decodes);
                return Task.FromResult<byte[]?>(new byte[768 * 512 * 4]);
            }, pixels => pixels.Length);
            var timer = Stopwatch.StartNew();
            int first = int.Min(24, total);
            int visits = 0;
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            for (int offset = 0; offset < total; offset += 24)
            {
                var page = Enumerable.Range(offset, int.Min(24, total - offset)).ToArray();
                await Task.WhenAll(page.Select(id => cache.ReadAsync(id / 2, default)));
                foreach (var id in page)
                    _ = FaceValidationCrop.Create(new(.25f, .25f, .125f, .125f), 768, 512, 1.8).Width;
                visits += page.Length;
                if (offset == 0)
                    Console.WriteLine($"{total} occurrences, {first} visibles en {timer.Elapsed.TotalMilliseconds:F2} ms (simulation)");
            }
            Console.WriteLine($"{visits} demandes, {decodes} rasters simulés, {cache.EstimatedBytes} octets retenus, {GC.GetTotalAllocatedBytes(true) - allocated} octets alloués");
        }
    }
}
