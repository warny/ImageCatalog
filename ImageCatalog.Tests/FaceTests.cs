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

        await CheckGeometryAsync(root, detector, result, assert);
        await CheckDiagnosticAsync(root, person, assert);

        var crop = await new FacePreviewExtractor().ExtractAsync(result, new(new(0.5f, 0, 0.5f, 1), 1), default);
        using (var image = new MagickImage(crop))
            assert(image.Width == 256 && image.Height == 128, "Border crop retains its proportions and bounds");
        try { _ = new FaceRectangle(float.NaN, 0, 1, 1); assert(false, "Reject NaN"); }
        catch (ArgumentOutOfRangeException) { }
        try { _ = new FaceRectangle(0.6f, 0, 0.5f, 1); assert(false, "Reject out-of-image boxes"); }
        catch (ArgumentOutOfRangeException) { }

        var bad = Path.Combine(root, "face-bad.JPG");
        await File.WriteAllTextAsync(bad, "corrupt");
        using (var smaller = new YuNetFaceDetector(320))
            assert((await smaller.DetectAsync(path, default)).Detector != result.Detector &&
                (await detector.DetectAsync(path, default)).Detector == result.Detector,
                "Detector identity is stable and changes with the useful resolution");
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
        events.Clear();
        bool published = false;
        var stale = new CatalogPipeline(new FakeFactory(events), new FakeAi(events),
            faceDetection: new FaceDetectionService(new Stub(events, before: file =>
            {
                if (file == paths[1]) File.AppendAllText(paths[0], "changed after detection");
            }), workers: 1), facesDetected: _ => published = true);
        try
        {
            await stale.RunAsync(paths, new RunSettings(), store, new RunState { ConfigurationKey = "faces" }, false, default);
            assert(false, "The changed original invalidates the completed face phase");
        }
        catch (IOException)
        {
            assert(!published && events.SequenceEqual(["detect", "detect"]),
                "A stale source prevents publication, semantic calls and XMP writes");
        }
    }

    /// <summary>Checks asymmetric regions through all EXIF transforms and portrait extraction.</summary>
    private static async Task CheckGeometryAsync(string root, IFaceDetector detector, PhotoFaceDetection panorama,
        Action<bool, string> assert)
    {
        int[][] expected = [[4, 2, 1, 6], [2, 4, 6, 1], [6, 1, 2, 4], [1, 6, 4, 2],
            [4, 1, 2, 6], [1, 4, 6, 2], [6, 2, 1, 4], [2, 6, 4, 1]];
        var extractor = new FacePreviewExtractor();
        foreach (var extension in (string[])["jpg", "png"])
        for (ushort orientation = 1; orientation <= 8; orientation++)
        {
            var path = Path.Combine(root, $"geometry-{orientation}.{extension}");
            using (var original = new MagickImage(MagickColors.Red, 96, 48))
            using (var green = new MagickImage(MagickColors.Lime, 48, 24))
            using (var blue = new MagickImage(MagickColors.Blue, 48, 24))
            using (var yellow = new MagickImage(MagickColors.Yellow, 48, 24))
            {
                original.Composite(green, 48, 0, CompositeOperator.Over);
                original.Composite(blue, 0, 24, CompositeOperator.Over);
                original.Composite(yellow, 48, 24, CompositeOperator.Over);
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.Orientation, orientation);
                original.SetProfile(exif);
                original.Orientation = (Orientation)orientation;
                await original.WriteAsync(path);
            }
            var detection = await detector.DetectAsync(path, default);
            assert(detection.Width == (orientation < 5 ? 96 : 48) &&
                detection.Height == (orientation < 5 ? 48 : 96), $"Reference dimensions for {extension} EXIF {orientation}");
            for (int quadrant = 0; quadrant < 4; quadrant++)
            {
                var face = new DetectedFace(new(quadrant % 2 * .5f, quadrant / 2 * .5f, .5f, .5f), 1);
                using var crop = new MagickImage(await extractor.ExtractAsync(detection, face, default));
                assert(CenterColor(crop) == expected[orientation - 1][quadrant],
                    $"Portrait follows physical quadrant {quadrant} for {extension} EXIF {orientation}: color {CenterColor(crop)}, expected {expected[orientation - 1][quadrant]}");
            }
        }

        var gif = Path.Combine(root, "first-frame.gif");
        using (var frames = new MagickImageCollection())
        {
            frames.Add(new MagickImage(MagickColors.Red, 32, 16));
            frames.Add(new MagickImage(MagickColors.Blue, 32, 16));
            await frames.WriteAsync(gif);
        }
        var bmp = Path.Combine(root, "geometry.bmp");
        using (var source = new MagickImage(MagickColors.Red, 32, 16)) await source.WriteAsync(bmp);
        foreach (var path in (string[])[gif, bmp])
        {
            var detection = await detector.DetectAsync(path, default);
            var tiny = new DetectedFace(new(.5f, .5f, float.Epsilon, float.Epsilon), 1);
            using var crop = new MagickImage(await extractor.ExtractAsync(detection, tiny, default));
            assert(crop.Width == 1 && crop.Height == 1 && CenterColor(crop) == 4,
                "A tiny crop uses the first GIF frame or the original BMP");
        }
        try
        {
            await extractor.ExtractAsync(panorama with { Width = 1 }, new(new(0, 0, 1, 1), 1), default);
            assert(false, "Reject an incompatible reference size");
        }
        catch (InvalidDataException) { }

        var large = Path.Combine(root, "geometry-reduced.jpg");
        using (var photo = new MagickImage(MagickColors.Gray, 1920, 960))
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            photo.SetProfile(exif);
            photo.Orientation = Orientation.RightTop;
            await photo.WriteAsync(large);
        }
        FaceImageTimings? timings = null;
        using (var reduced = new YuNetFaceDetector(observe: sample => timings = sample.Image))
        {
            var reference = await reduced.DetectAsync(large, default);
            assert(reference.Width == 960 && reference.Height == 1920 &&
                timings is { DecodedWidth: < 960, DecodedHeight: < 1920 },
                "Reduced JPEG decoding preserves the complete oriented reference dimensions");
        }

        var huge = Path.Combine(root, "outside-dimensions.png");
        using (var image = new MagickImage(MagickColors.Gray, 16001, 2)) await image.WriteAsync(huge);
        try { await detector.DetectAsync(huge, default); assert(false, "Reject an out-of-bounds header"); }
        catch (InvalidDataException) { }

        /// <summary>Matches the high bits of the RGB channels away from compression boundaries.</summary>
        static int CenterColor(MagickImage image)
        {
            using var pixels = image.GetPixels();
            var rgb = pixels.ToByteArray(PixelMapping.RGB)!;
            int center = (int)((image.Height / 2 * image.Width + image.Width / 2) * 3);
            return (rgb[center] >= 128 ? 4 : 0) | (rgb[center + 1] >= 128 ? 2 : 0) | (rgb[center + 2] >= 128 ? 1 : 0);
        }
    }

    /// <summary>Checks that the SVG diagnostic preserves its source and refuses to replace an existing diagnostic.</summary>
    private static async Task CheckDiagnosticAsync(string root, PhotoFaceDetection photo, Action<bool, string> assert)
    {
        var path = Path.Combine(root, "face-diagnostic.svg");
        await FaceDiagnosticWriter.WriteAsync(photo, path, default);
        var svg = await File.ReadAllTextAsync(path);
        assert(svg.Contains("<rect ") && svg.Contains("data:image/jpeg;base64,") && SourceStamp.Read(photo.Path) == photo.Stamp,
            "The SVG includes geometry on a reduced copy without changing the source");
        try { await FaceDiagnosticWriter.WriteAsync(photo, path, default); assert(false, "Do not replace an existing diagnostic"); }
        catch (IOException) { }
        assert(await File.ReadAllTextAsync(path) == svg, "A subsequent export leaves the existing SVG intact");
    }

    /// <summary>Builds a high-resolution composition to compare detection across fixed-tensor content sizes.</summary>
    internal static async Task StudyResolutionAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "resolution-composition.jpg");
        var small = Path.Combine(directory, "resolution-small-only.jpg");
        using (var canvas = new MagickImage(MagickColors.Gray, 6000, 4000))
        using (var sample = new MagickImage(Path.Combine(AppContext.BaseDirectory, "FaceFixtures", "astronaut.jpg")))
        {
            sample.Crop(new MagickGeometry(78, 22, 126, 116));
            sample.ResetPage();
            Compose([(225, 900, 3200), (112, 3250, 2000), (56, 4400, 3550)]);
            await canvas.WriteAsync(small);
            Compose([(900, 0, 30), (450, 4800, 900)]);
            await canvas.WriteAsync(path);

            /// <summary>Places scaled copies of the reference patch on the high-resolution composition.</summary>
            void Compose(IEnumerable<(uint Size, int X, int Y)> patches)
            {
                foreach (var (size, x, y) in patches)
                {
                    using var patch = (MagickImage)sample.Clone();
                    patch.Resize(size, size);
                    canvas.Composite(patch, x, y, CompositeOperator.Over);
                }
            }
        }
        foreach (int edge in (int[])[128, 320, 480, 640])
        {
            using var detector = new YuNetFaceDetector(edge);
            var photo = await detector.DetectAsync(path, default);
            Console.WriteLine(JsonSerializer.Serialize(new { edge, photo.Width, photo.Height, photo.Faces }));
        }
        await StudyTilesAsync(small);
    }

    /// <summary>Measures an experimental six-tile fallback without enabling it in the production detector.</summary>
    private static async Task StudyTilesAsync(string source)
    {
        using var detector = new YuNetFaceDetector();
        var watch = Stopwatch.StartNew();
        var full = await detector.DetectAsync(source, default);
        double globalMs = watch.Elapsed.TotalMilliseconds;
        if (full.Faces.Count != 0)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { GlobalMs = globalMs, GlobalFaces = full.Faces.Count }));
            return;
        }

        watch.Restart();
        var tiles = Directory.CreateTempSubdirectory("imagecatalog-face-tiles-");
        var centers = new List<(float X, float Y)>();
        try
        {
            using var image = new MagickImage(source);
            foreach (int top in (int[])[0, 1600])
            foreach (int left in (int[])[0, 1800, 3600])
            {
                using var tile = (MagickImage)image.Clone();
                tile.Crop(new MagickGeometry(left, top, 2400, 2400));
                tile.ResetPage();
                var path = Path.Combine(tiles.FullName, $"{left}-{top}.jpg");
                await tile.WriteAsync(path);
                var detection = await detector.DetectAsync(path, default);
                centers.AddRange(detection.Faces.Select(face =>
                    ((left + (face.Rectangle.X + face.Rectangle.Width / 2) * 2400) / 6000,
                     (top + (face.Rectangle.Y + face.Rectangle.Height / 2) * 2400) / 4000)));
            }
        }
        finally { tiles.Delete(recursive: true); }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            GlobalMs = globalMs, GlobalFaces = full.Faces.Count, Tiles = 6, AdditionalMs = watch.Elapsed.TotalMilliseconds,
            TileCenters = centers.Select(item => new { item.X, item.Y })
        }));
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
        heads["kps_8"][0, 0, 0] = 0.5f;
        heads["kps_8"][0, 0, 1] = 0.5f;
        heads["kps_8"][0, 6, 0] = float.PositiveInfinity;
        var faces = YuNetFaceDetector.Decode(heads, 80, 40);
        assert(faces.Count == 2 && faces[0].Rectangle.X == 0 && faces[1].Rectangle.X > 0.5f &&
            faces.All(face => face.Confidence == 0.9f), "Synthetic heads preserve ties, clip edges and reject duplicates, padding and non-finite values");
        assert(faces[0].Landmarks is { RightEye: { X: 0.05f, Y: 0.1f }, LeftEye.X: 0 } &&
            faces[1].Landmarks is null, "Landmarks remain associated with the surviving prediction and invalid points are omitted");
        heads["kps_8"][0, 0, 0] = -1;
        assert(YuNetFaceDetector.Decode(heads, 80, 40)[0].Landmarks is null, "Out-of-image landmarks are omitted without clipping");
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
            edge, workers, Files = files.Length,
            DecodedDimensions = samples.Select(item => $"{item.Image.DecodedWidth}x{item.Image.DecodedHeight}").Distinct().ToArray(),
            ReferenceDimensions = samples.Select(item => $"{item.Image.ReferenceWidth}x{item.Image.ReferenceHeight}").Distinct().ToArray(), ModelMs = startup.Elapsed.TotalMilliseconds,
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
    private sealed class Stub(List<string> events, bool fail = false, Action<string>? before = null) : IFaceDetector
    {
        /// <inheritdoc />
        public Task<PhotoFaceDetection> DetectAsync(string path, CancellationToken token)
        {
            before?.Invoke(path);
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
