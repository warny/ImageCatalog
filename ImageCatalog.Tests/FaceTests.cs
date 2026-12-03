using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageMagick;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ImageCatalog.Tests;

/// <summary>Exercises the local detector, portrait extraction and semantic barrier.</summary>
internal static class FaceTests
{
    /// <summary>Checks real inference on generated images and the barrier with a deterministic detector.</summary>
    internal static async Task RunAsync(string root, Action<bool, string> assert)
    {
        CheckHeads(assert);
        var path = Path.Combine(root, "face-blank.png");
        using (var blank = new MagickImage(MagickColors.Gray, 800, 200))
            await blank.WriteAsync(path);
        using var detector = new YuNetFaceDetector();
        var result = await detector.DetectAsync(path, default);
        assert(result.Width == 800 && result.Height == 200 && result.Faces.Count == 0,
            "Real YuNet reports success and no faces for a flat panorama");
        var portrait = Path.Combine(AppContext.BaseDirectory, "FaceFixtures", "astronaut.jpg");
        var person = await detector.DetectAsync(portrait, default);
        assert(person.Faces.Count == 1 && person.Faces[0].Rectangle.X is > 0.25f and < 0.55f,
            "The public-domain NASA portrait yields one face within a broad region");
        using (var source = new MagickImage(portrait))
        using (var group = new MagickImage(MagickColors.Gray, 480, 320))
        {
            group.Composite(source, -90, 0, CompositeOperator.Over);
            source.Resize(220, 220);
            group.Composite(source, 250, 40, CompositeOperator.Over);
            var groupPath = Path.Combine(root, "face-composition.jpg");
            await group.WriteAsync(groupPath);
            var groupResult = await detector.DetectAsync(groupPath, default);
            assert(groupResult.Faces.Count == 2 && groupResult.Faces.Any(face => face.Rectangle.X < 0.15f) &&
                groupResult.Faces.Any(face => face.Rectangle.X > 0.6f),
                "A composition detects different face sizes, including one near the edge");
        }

        for (ushort orientation = 1; orientation <= 8; orientation++)
        {
            var orientedPath = Path.Combine(root, $"face-orientation-{orientation}.jpg");
            using (var oriented = new MagickImage(MagickColors.Gray, 96, 48))
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, orientation);
                oriented.SetProfile(exif);
                oriented.Orientation = (Orientation)orientation;
                await oriented.WriteAsync(orientedPath);
            }
            var orientedResult = await detector.DetectAsync(orientedPath, default);
            assert(orientedResult.Width == (orientation < 5 ? 96 : 48) &&
                orientedResult.Height == (orientation < 5 ? 48 : 96), $"The full-reference dimensions honor EXIF orientation {orientation} ({orientedResult.Width}x{orientedResult.Height})");
        }

        var crop = await new FacePreviewExtractor().ExtractAsync(result, new(new(0.5f, 0, 0.5f, 1), 1), default);
        using (var image = new MagickImage(crop))
            assert(image.Width == 256 && image.Height == 128, "Border crop retains its proportions and bounds");
        try { _ = new FaceRectangle(float.NaN, 0, 1, 1); assert(false, "Reject NaN"); }
        catch (ArgumentOutOfRangeException) { }
        try { _ = new FaceRectangle(0.6f, 0, 0.5f, 1); assert(false, "Reject out-of-image boxes"); }
        catch (ArgumentOutOfRangeException) { }

        var bad = Path.Combine(root, "face-bad.JPG");
        await File.WriteAllTextAsync(bad, "corrupt");
        var batch = await new FaceDetectionService(detector).DetectAsync([bad, path], default);
        assert(batch[0].Error is not null && batch[1].Detection?.Faces.Count == 0,
            "A corrupt source is reported distinctly and the remaining image is processed");
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try { await detector.DetectAsync(path, cancel.Token); assert(false, "Canceled detection must not publish"); }
            catch (OperationCanceledException) { }
        }

        await File.AppendAllTextAsync(path, "changed");
        try { await new FacePreviewExtractor().ExtractAsync(result, new(new(0, 0, 1, 1), 1), default);
            assert(false, "Reject an obsolete crop"); }
        catch (IOException) { }

        var events = new List<string>();
        string[] paths = [ Path.Combine(root, "a-face.jpg"), Path.Combine(root, "b-face.jpg")];
        foreach (var file in paths) await File.WriteAllTextAsync(file, "source");
        var progress = new Collector();
        using var store = new StateStore(Path.Combine(root, "faces-pipeline.json"));
        var pipeline = new CatalogPipeline(new FakeFactory(events), new FakeAi(events),
            faceDetection: new FaceDetectionService(new Stub(events)));
        await pipeline.RunAsync(paths, new RunSettings(), store, new RunState { ConfigurationKey = "faces" },
            true, default, progress);
        assert(events.Take(2).SequenceEqual(["detect", "detect"]) && events.Contains("analyze") && !events.Contains("write"),
            "The integrated phase completes before semantic analysis and simulation writes no XMP");
        assert(progress.Items[0].Phase == AnalysisPhase.DetectFaces && progress.Items[^1].Percent == 100 &&
            progress.Items.Select(item => item.Percent).SequenceEqual(progress.Items.Select(item => item.Percent).Order()),
            "Integrated progress advances monotonically through the face barrier");
        events.Clear();
        var failure = new CatalogPipeline(new FakeFactory(events), new FakeAi(events),
            faceDetection: new FaceDetectionService(new Stub(events, fail: true)));
        try
        {
            await failure.RunAsync(paths, new RunSettings(), store, new RunState { ConfigurationKey = "faces" }, false, default);
            assert(false, "Failed detection must stop the integrated pipeline");
        }
        catch (InvalidDataException ex)
        {
            assert(ex.Message.Contains(paths[0]) && events.All(item => item == "detect"), "No Ollama calls or XMP writes after detection failure");
        }
    }

    /// <summary>Decodes synthetic stride heads to check padding, confidence, clipping and deterministic suppression.</summary>
    private static void CheckHeads(Action<bool, string> assert)
    {
        var heads = new Dictionary<string, Tensor<float>>();
        foreach (int stride in (int[])[8, 16, 32])
        {
            int side = 640 / stride, cells = side * side;
            heads[$"cls_{stride}"] = new DenseTensor<float>([1, cells, 1]);
            heads[$"obj_{stride}"] = new DenseTensor<float>([1, cells, 1]);
            heads[$"bbox_{stride}"] = new DenseTensor<float>([1, cells, 4]);
            heads[$"kps_{stride}"] = new DenseTensor<float>([1, cells, 10]);
        }

        Set(0, 0.9f, 0.25f, 0.5f);
        Set(1, 0.8f, -0.75f, 0.5f); // Same rectangle with a lower score.
        Set(6, 0.9f, 0, 0.5f);
        Set(30, 1, 0, 0.5f); // Center falls inside padding.
        Set(7, float.PositiveInfinity, 0, 0.5f);
        Set(8, 1, float.NaN, 0.5f);
        var faces = YuNetFaceDetector.Decode(heads, 80, 40);
        assert(faces.Count == 2 && faces[0].Rectangle.X == 0 && faces[1].Rectangle.X > 0.5f &&
            faces.All(face => face.Confidence == 0.9f), "Synthetic heads preserve ties, clip edges and reject duplicates, padding and non-finite values");
        heads["obj_16"] = new DenseTensor<float>([1, 2, 1]);
        try { _ = YuNetFaceDetector.Decode(heads, 80, 40); assert(false, "Reject malformed model output"); }
        catch (InvalidDataException) { }

        /// <summary>Sets one synthetic prediction at stride eight.</summary>
        void Set(int cell, float score, float x, float y)
        {
            heads["cls_8"][0, cell, 0] = score;
            heads["obj_8"][0, cell, 0] = score;
            heads["bbox_8"][0, cell, 0] = x;
            heads["bbox_8"][0, cell, 1] = y;
        }
    }

    /// <summary>Measures real CPU inference over a folder, with sample settings reported in JSON.</summary>
    internal static async Task BenchmarkAsync(string directory, int edge, int workers)
    {
        var files = ImageSelection.Enumerate(directory, default).Take(500).ToArray();
        if (files.Length == 0) throw new ArgumentException("Aucune photo pour le benchmark.");
        var samples = new ConcurrentQueue<FaceDetectionTimings>();
        var startup = Stopwatch.StartNew();
        long peakManaged = GC.GetTotalMemory(false);
        var memoryLock = new object();
        using var detector = new YuNetFaceDetector(edge, sample =>
        {
            samples.Enqueue(sample);
            lock (memoryLock) peakManaged = long.Max(peakManaged, GC.GetTotalMemory(false));
        });
        startup.Stop();
        var run = Stopwatch.StartNew();
        var results = await new FaceDetectionService(detector, workers).DetectAsync(files, default);
        run.Stop();
        double? portraitMs = null;
        if (results.Select(item => item.Detection).FirstOrDefault(photo => photo is { Faces.Count: > 0 }) is { } detected)
        {
            var portraitClock = Stopwatch.StartNew();
            _ = await new FacePreviewExtractor().ExtractAsync(detected, detected.Faces[0], default);
            portraitMs = portraitClock.Elapsed.TotalMilliseconds;
        }
        var work = samples.Select(item => (item.Image.Open + item.Image.Decode + item.Image.Orientation + item.Prepare + item.Inference + item.Postprocess).TotalMilliseconds)
            .Order().ToArray();
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            edge, workers, Files = files.Length, ModelMs = startup.Elapsed.TotalMilliseconds,
            TotalMs = run.Elapsed.TotalMilliseconds, PerSecond = files.Length / run.Elapsed.TotalSeconds,
            MedianMs = work.Length == 0 ? 0 : work[work.Length / 2],
            P95Ms = work.Length == 0 ? 0 : work[(int)Math.Ceiling(work.Length * .95) - 1],
            OpenMs = samples.Sum(item => item.Image.Open.TotalMilliseconds),
            DecodeMs = samples.Sum(item => item.Image.Decode.TotalMilliseconds),
            OrientationMs = samples.Sum(item => item.Image.Orientation.TotalMilliseconds),
            PrepareMs = samples.Sum(item => item.Prepare.TotalMilliseconds), InferenceMs = samples.Sum(item => item.Inference.TotalMilliseconds),
            PortraitMs = portraitMs, PostprocessMs = samples.Sum(item => item.Postprocess.TotalMilliseconds),
            ManagedPeakSampled = peakManaged, PeakWorkingSet = process.PeakWorkingSet64,
            Errors = results.Where(item => item.Error is not null).ToArray(),
            Faces = results.Sum(item => item.Detection?.Faces.Count ?? 0)
        }));
    }

    /// <summary>Models a deterministic detection phase without loading a neural network.</summary>
    private sealed class Stub(List<string> events, bool fail = false) : IFaceDetector
    {
        /// <inheritdoc />
        public Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            lock (events) events.Add("detect");
            if (fail) throw new InvalidDataException("Simulated detector failure.");
            return Task.FromResult(new PhotoFaceDetection(path, SourceStamp.Read(path), 1, 1, "fake", []));
        }
    }

    /// <summary>Captures progress in publication order.</summary>
    private sealed class Collector : IProgress<AnalysisProgress>
    {
        public List<AnalysisProgress> Items { get; } = [];

        /// <inheritdoc />
        public void Report(AnalysisProgress value) => Items.Add(value);
    }
}
