using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageMagick;

namespace ImageCatalog.Tests;

/// <summary>Measures the local XMP and portrait paths against a reproducible 12-megapixel JPEG.</summary>
internal static class FaceCacheBenchmark
{
    /// <summary>Runs each workload with a cold application cache in a temporary local directory.</summary>
    internal static async Task RunAsync(int count, bool reuseOnly = false)
    {
        if (count is not (100 or 500)) throw new ArgumentOutOfRangeException(nameof(count));
        var folder = Directory.CreateTempSubdirectory("imagecatalog-face-cache-measure-");
        try
        {
            string template = Path.Combine(folder.FullName, "template.dat");
            using (var original = new MagickImage(Path.Combine(AppContext.BaseDirectory, "FaceFixtures", "astronaut.jpg")))
            {
                original.Resize(2000, 2000);
                using var canvas = new MagickImage(MagickColors.Gray, 4000, 3000);
                canvas.Composite(original, 0, 500, CompositeOperator.Over);
                canvas.Composite(original, 2000, 500, CompositeOperator.Over);
                canvas.Quality = 92;
                canvas.Write(template, MagickFormat.Jpeg);
            }
            var paths = Enumerable.Range(0, count).Select(i => Path.Combine(folder.FullName, $"photo-{i:D4}.jpg")).ToArray();
            foreach (var path in paths) File.Copy(template, path);
            long sourceBytes = new FileInfo(template).Length;
            File.Delete(template);
            if (!reuseOnly) await DetectAsync("detect", paths, sourceBytes, false);
            await DetectAsync("save", paths, sourceBytes, true);
            await DetectAsync("reuse-save", paths, sourceBytes, true);
            if (reuseOnly) return;
            var results = await DetectAsync("reuse", paths, sourceBytes, false);
            foreach (var path in paths.Where((_, i) => i % 2 == 0)) File.Delete(Path.ChangeExtension(path, ".xmp"));
            await DetectAsync("partial", paths, sourceBytes, false);
            await ExtractAsync(results, sourceBytes, false);
            await ExtractAsync(results, sourceBytes, true);
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Measures detection, scan counts, cache I/O and decoded originals for a single run.</summary>
    private static async Task<PhotoFaceDetection[]> DetectAsync(string operation, string[] paths, long sourceBytes, bool save)
    {
        int decodes = 0, models = 0, writes = 0, faces = 0;
        long outputBytes = 0;
        var cache = new XmpFaceCache();
        var stopwatch = Stopwatch.StartNew();
        using var detector = new CachedFaceDetector<YuNetFaceDetector>(cache, YuNetFaceDetector.Identity(), () =>
        {
            models++;
            return new(observe: _ => Interlocked.Increment(ref decodes));
        });
        var results = await new FaceDetectionService(detector).DetectAsync(paths, default);
        var photos = results.Select(item => item.Detection ?? throw new InvalidDataException(item.Error)).ToArray();
        foreach (var photo in photos)
        {
            faces += photo.Faces.Count;
            if (save && (await cache.SaveAsync(photo, default)).Changed)
            {
                writes++;
                outputBytes += new FileInfo(Path.ChangeExtension(photo.Path, ".xmp")).Length;
            }
        }
        stopwatch.Stop();
        int backups = operation == "reuse-save" ? Directory.EnumerateFiles(Path.GetDirectoryName(paths[0])!, "*.bak").Count() : 0;
        Report(operation, paths.Length, stopwatch, cache.DirectoryScans, cache.TargetedScans, cache.Reads, writes,
            detector.Inferred, models, decodes, faces, sourceBytes, outputBytes, decodes + cache.OriginalOpensForSave, backups);
        return photos;
    }

    /// <summary>Measures individual and grouped crops for the same persisted occurrences.</summary>
    private static async Task ExtractAsync(PhotoFaceDetection[] photos, long sourceBytes, bool batch)
    {
        int decodes = 0, faces = 0;
        long bytes = 0;
        var extractor = new FacePreviewExtractor(_ => decodes++);
        var stopwatch = Stopwatch.StartNew();
        foreach (var photo in photos)
        {
            faces += photo.Occurrences.Count;
            if (batch)
            {
                var cropped = await extractor.ExtractBatchAsync(photo, photo.Occurrences, default);
                bytes += cropped.Sum(item => (long)item.Png.Length);
            }
            else
                foreach (var item in photo.Occurrences)
                    bytes += (await extractor.ExtractAsync(photo, item.Face, default)).Length;
        }
        if (faces == 0) throw new InvalidDataException("Le JPEG de mesure n’a produit aucun portrait.");
        Report(batch ? "batch" : "individual", photos.Length, stopwatch, 0, 0, 0, 0, 0, 0, decodes, faces,
            sourceBytes, bytes, decodes, 0);
    }

    /// <summary>Writes reproducible local counters and process memory in machine-readable form.</summary>
    private static void Report(string operation, int count, Stopwatch watch, int scans, int targetedScans, int reads,
        int writes, int inferences, int models, int decodes, int faces, long sourceBytes, long outputBytes, int originalOpens, int backups)
    {
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            operation, count, milliseconds = watch.ElapsedMilliseconds, scans, targetedScans, reads, writes,
            inferences, models, originalOpens, decodes, backups, faces, sourceBytes, outputBytes, workingSetBytes = process.WorkingSet64,
            peakProcessBytes = process.PeakWorkingSet64
        }));
    }
}
