using System.Runtime.CompilerServices;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Wpf.Features.ImageMetadata;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.DirectoryNavigation;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.ImageGallery.Thumbnails;
using ImageCatalog.Wpf.Features.Settings;
using ImageMagick;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Exercises the structured face batches, transient storage and overlay projection.</summary>
    private static async Task CheckFaceRegionsAsync(string root)
    {
        await CheckFaceBatchesAsync(root);
        await CheckReferenceResolutionAsync(root);
        await CheckFacePersistenceProgressAsync(root);
        await CheckFaceNavigationAsync(root);
        await CheckFaceTileAsync(root);
        await CheckWatchedRasterInvalidationAsync(root);
        CheckFaceCompanionWithoutWatcher(root);
        CheckDeferredCompanionPublication(root);
        CheckWatchedFaceSources(root);
        CheckPersistedFaceTile(root);
        await CheckCatalogFaceRestoreAsync(root);
        CheckCatalogTileTransitions(root);
        var face = new FaceRectangle(.25f, .25f, .5f, .5f);
        Assert(FaceOverlayLayout.Project(face, 200, 200, 100, 50) == new DisplayFaceBox(50, 75, 100, 50),
            "Landscape face coordinates include vertical letterboxing");
        Assert(FaceOverlayLayout.Project(face, 200, 200, 50, 100) == new DisplayFaceBox(75, 50, 50, 100),
            "Portrait face coordinates include horizontal letterboxing");
        Assert(FaceOverlayLayout.Project(face, 300, 150, 100, 50) == new DisplayFaceBox(75, 37.5, 150, 75) &&
            FaceOverlayLayout.Project(face, 0, 100, 50, 100) is null,
            "The same normalized box tracks zoom and the previous slot is cleared when unloaded");
    }

    /// <summary>Exercises both real runner paths without an Ollama endpoint or semantic filesystem writes.</summary>
    private static async Task CheckFaceBatchesAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-batches")).FullName;
        var valid = Path.Combine(folder, "empty.png");
        using (var picture = new MagickImage(MagickColors.Gray, 128, 128)) await picture.WriteAsync(valid);
        var invalid = Path.Combine(folder, "broken.jpg");
        await File.WriteAllTextAsync(invalid, "invalid");
        var runner = new AnalysisRunner(() => new SemanticTransport());
        var progress = new ProgressLog();
        IReadOnlyList<FaceDetectionOutcome>? results = null;
        var preferences = new CatalogPreferences(Url: "invalid", StatePath: Path.Combine(folder, "analysis.json"));
        await runner.RunWithFacesAsync(new(folder, [valid, invalid], "", preferences, false, FacesOnly: true), progress,
            _ => throw new InvalidOperationException("Unexpected checkpoint"), _ => { }, batch => results = batch, default);
        Assert(results is { Count: 2 } && results[0].Detection is { Faces.Count: 0 } && results[1].Error is not null,
            "Standalone batches distinguish an empty detection from a failed source");
        await runner.RunWithFacesAsync(new(folder, [valid], "",
                preferences with { Url = "http://localhost:11434/", DetectFaces = true, DryRun = true }, false),
            progress, _ => { }, _ => { }, batch => results = batch, default);
        Assert(results is { Count: 1 } && results[0].Detection?.Stamp == SourceStamp.Read(valid),
            "Integrated analysis forwards the verified pipeline batch");
    }

    /// <summary>Checks saved, unchanged and failed XMP writes independently of successful local detection.</summary>
    private static async Task CheckFacePersistenceProgressAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-progress")).FullName;
        var path = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.White, 128, 128)) picture.Write(path);
        string sidecar = Path.ChangeExtension(path, ".xmp");
        var runner = new AnalysisRunner();
        var preferences = new CatalogPreferences(SaveFaceCache: true);
        var request = new AnalysisRequest(folder, [path], "", preferences, false, FacesOnly: true);
        IReadOnlyList<FaceDetectionOutcome>? published = null;
        var progress = new ProgressLog();
        await runner.RunWithFacesAsync(request, progress, _ => { }, _ => { }, batch => published = batch, default);
        Assert(File.Exists(sidecar) && published?.Single().Detection is { Origin: FaceDetectionOrigin.Inference } &&
            progress.Updates.Count(update => update.Phase == AnalysisPhase.WriteFaceCache && update.FileChanged) == 1,
            "A new companion is reported independently of the watcher");
        progress = new ProgressLog();
        await runner.RunWithFacesAsync(request, progress, _ => { }, _ => { }, batch => published = batch, default);
        Assert(published?.Single().Detection is { Origin: FaceDetectionOrigin.Xmp } &&
            !progress.Updates.Any(update => update.Phase == AnalysisPhase.WriteFaceCache),
            "An unchanged companion emits no change event and retains XMP provenance");
        using (File.Open(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            progress = new ProgressLog();
            await runner.RunWithFacesAsync(request, progress, _ => { }, _ => { }, batch => published = batch, default);
            Assert(published?.Single().Detection is { Origin: FaceDetectionOrigin.Inference } &&
                progress.Updates.Last() is { FaceErrors: 0, FaceSaveErrors: 1, FirstFaceSaveError: not null } &&
                !progress.Updates.Any(update => update.Phase == AnalysisPhase.WriteFaceCache),
                "A locked companion retains the successful detection and a separate persistence failure");
        }

        File.Delete(sidecar);
        var integrated = request with { FacesOnly = false, Preferences = preferences with
        {
            DetectFaces = true, StatePath = Path.Combine(folder, "state.json")
        } };
        progress = new ProgressLog();
        var failing = new AnalysisRunner(() => new SemanticTransport(true));
        published = null;
        try
        {
            await failing.RunWithFacesAsync(integrated, progress, _ => { }, _ => { }, batch => published = batch, default);
            Assert(false, "Integrated test must reach the simulated Ollama error");
        }
        catch (IOException ex) when (ex.Message == "Ollama indisponible")
        {
            Assert(File.Exists(sidecar) && published?.Single().Detection is not null &&
                progress.Updates.Count(update => update.Phase == AnalysisPhase.WriteFaceCache) == 1,
                "Validated faces and the companion notification survive failure after the cache write");
        }

        File.Delete(sidecar);
        progress = new ProgressLog();
        var simulation = new AnalysisRunner(() => new SemanticTransport());
        await simulation.RunWithFacesAsync(integrated with
            { Preferences = integrated.Preferences with { DryRun = true } },
            progress, _ => { }, _ => { }, _ => { }, default);
        Assert(!File.Exists(sidecar) && !progress.Updates.Any(update => update.Phase == AnalysisPhase.WriteFaceCache),
            "Simulation neither persists the detection nor announces a companion change");
    }

    /// <summary>Checks the actual R6b HTTP contract after the face detection stage.</summary>
    private sealed class SemanticTransport(bool fail = false, Action<string>? inspect = null) : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var body = doc.RootElement;
            string prompt = body.GetProperty("messages")[0].GetProperty("content").GetString()!;
            if (!body.GetProperty("stream").GetBoolean() || body.GetProperty("think").GetBoolean() || !prompt.Contains("crochets"))
                throw new InvalidOperationException("Unexpected Ollama protocol");
            inspect?.Invoke(prompt);
            if (fail) throw new IOException("Ollama indisponible");
            var content = prompt.Contains("OBSERVATIONS JSON") ? """{"context":"Montagne"}""" :
                """{"title":"Vue","description":"Une randonnée","keywords":["sentier"]}""";
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(new { done = true, message = new { content } })) };
        }
    }

    /// <summary>Checks that navigation and cancellation fence terminal result publication.</summary>
    private static async Task CheckFaceNavigationAsync(string root)
    {
        var folder = Path.Combine(root, "faces-A");
        var other = Path.Combine(root, "faces-B");
        var path = Path.Combine(folder, "photo.jpg");
        var stamp = new SourceStamp(10, 10);
        var cache = new FaceDetectionCache();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new DirectorySession(new BrowserStub((name, _) => Task.FromResult(
            new DirectorySelection(name, [Path.Combine(name, "photo.jpg")]))));
        await session.SelectAsync(folder);
        using var model = new AnalysisViewModel(session, () => new CatalogPreferences(DetectFaces: true), () => "",
            new DeferredFaceRunner(completion.Task, stamp), faceCache: cache);
        var running = model.Analyze.ExecuteAsync();
        await session.SelectAsync(other);
        completion.SetResult();
        await running;
        Assert(session.Current?.Path == other && cache.Find(path, stamp) is not null &&
            cache.Find(Path.Combine(other, "photo.jpg"), stamp) is null,
            "Navigation retains completed results under the captured original and cannot overlay the other folder");
        await session.SelectAsync(folder);
        await model.Analyze.ExecuteAsync();
        Assert(session.IsAnalysisRefresh && cache.Find(path, stamp) is not null,
            "Analysis-driven refresh keeps the data produced by that run");

        var delayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledCache = new FaceDetectionCache();
        using var canceled = new AnalysisViewModel(session, () => new CatalogPreferences(), () => "",
            new DeferredFaceRunner(delayed.Task, stamp), faceCache: canceledCache);
        var canceledRun = canceled.DetectFaces.ExecuteAsync();
        var stopped = canceled.StopAsync();
        delayed.SetResult();
        await Task.WhenAll(canceledRun, stopped);
        Assert(canceledCache.Find(path, stamp) is null, "A late batch cannot populate the cache after cancellation");
    }

    /// <summary>Holds a restored result while metadata reports a companion edit before dispatcher publication.</summary>
    private static void CheckDeferredCompanionPublication(string root) => MetadataContext.Run(async ui =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-publication")).FullName;
        var path = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.White, 200, 100)) picture.Write(path);
        var stamp = SourceStamp.Read(path);
        var sidecar = Path.ChangeExtension(path, ".xmp");
        var store = new XmpFaceCache();
        var inference = Detection(path, stamp);
        await store.SaveAsync(inference, default);
        var restored = (await store.ReadAsync(path, inference.Detector, default))!;
        var cache = new FaceDetectionCache();
        cache.Publish(cache.Begin(folder), [new(path, inference, null)]);
        using var session = new DirectorySession(new BrowserStub((name, _) => Task.FromResult(
            new DirectorySelection(name, [path]))));
        await session.SelectAsync(folder);
        using var metadata = new MetadataDirectory(new ImageMetadataService(), () => false, ui,
            watchChanges: false, companionChanges: cache.CompanionsChanged);
        metadata.Open(new(folder, [path]));
        await metadata.Indexing!;

        foreach (var result in (PhotoFaceDetection[])[restored, inference])
        {
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var model = new AnalysisViewModel(session, () => new CatalogPreferences(), () => "",
                new DeferredFaceRunner(barrier.Task, stamp, result), faceCache: cache);
            var active = model.DetectFaces.ExecuteAsync();
            if (File.Exists(sidecar)) File.Delete(sidecar);
            metadata.CompanionWritten(path);
            barrier.SetResult();
            await active;
            Assert(ReferenceEquals(cache.Find(path, stamp), inference),
                "A companion notification fences a delayed XMP result and preserves the independent inference");
        }

        cache.Invalidate(folder);
        var ticket = cache.Begin(folder);
        metadata.CompanionWritten(path);
        cache.Publish(ticket, [new(path, restored, null)]);
        Assert(cache.Find(path, stamp) is null, "A removed companion cannot repopulate an empty overlay cache");
    });

    /// <summary>Checks progressive raster matching, toggle isolation, cache invalidation and eviction.</summary>
    private static async Task CheckFaceTileAsync(string root)
    {
        var path = Path.Combine(root, "visible.jpg");
        var stamp = new SourceStamp(10, 10);
        var other = Path.Combine(root, "different.jpg");
        var cache = new FaceDetectionCache(capacity: 1000);
        var photo = Detection(path, stamp);
        var ticket = cache.Begin(root);
        cache.Publish(ticket, [new(path, photo, null)]);
        var loader = new FaceTileLoader(stamp);
        var tile = new ImageThumbnailViewModel<string>(path, loader, faceCache: cache);
        var load = tile.LoadAsync();
        await loader.Provisional.Task;
        cache.Toggle();
        Assert(tile.Preview == "preview" && tile.FaceRegions is null, "An external thumbnail never carries face regions");
        loader.Final.SetResult();
        await load;
        Assert(tile.FaceRegions?.Count == 1, "The same-stamp original supports the overlay");
        cache.Toggle();
        Assert(tile.FaceRegions is null && cache.Find(path, stamp) == photo && loader.Loads == 1,
            "Hiding the overlay retains the result and leaves the imagery untouched");
        cache.Toggle();
        Assert(tile.FaceRegions?.Count == 1 && loader.Loads == 1, "Showing cached geometry performs no load");
        tile.Release();
        Assert(tile.FaceRegions is null, "A recycled tile releases its overlay");
        var differentStamp = new FaceTileLoader(new(10, 11));
        differentStamp.Final.SetResult();
        var altered = new ImageThumbnailViewModel<string>(path, differentStamp, faceCache: cache);
        await altered.LoadAsync();
        Assert(altered.FaceRegions is null, "A different stamp never attaches earlier regions");

        ticket = cache.Begin(root);
        cache.Invalidate(root, new HashSet<string>(StringComparer.Ordinal) { path });
        cache.Publish(ticket, [new(path, photo, null), new(other, Detection(other, stamp), null)]);
        Assert(cache.Find(path, stamp) is null && cache.Find(other, stamp) is not null,
            "A same-stamp invalidation rejects the changed source while preserving the other result");
        var newTicket = cache.Begin(root);
        cache.Publish(newTicket, [new(path, photo, null), new(other, Detection(other, stamp), null)]);
        Assert(cache.Find(path, stamp) is null && cache.Find(other, stamp) is not null &&
            cache.Find(other, stamp, "different model") is null,
            "The cache evicts by its byte budget and preserves detector identity");
        cache.Publish(ticket, [new(other, null, "failed")]);
        Assert(cache.Find(other, stamp) is not null, "A superseded generation cannot remove newer results");
    }

    /// <summary>Expels only the notified raster after an edit that preserves its stamp.</summary>
    private static async Task CheckWatchedRasterInvalidationAsync(string root)
    {
        var changed = Path.Combine(root, "watched-original.jpg");
        var other = Path.Combine(root, "other-original.jpg");
        int reads = 0;
        var service = new ProgressiveThumbnailService<string>(new FaceRasterProvider(_ => null), new FaceRasterProvider(request =>
            new(request, $"raster-{Interlocked.Increment(ref reads)}", 32, 16, 1, ThumbnailSource.Original, ThumbnailQuality.Final)),
            readStamp: _ => new(10, 10));
        var previous = await service.LoadAsync(changed, default);
        var unaffected = await service.LoadAsync(other, default);
        service.InvalidateOriginals(path => path == changed);
        Assert(await service.LoadAsync(changed, default) != previous && await service.LoadAsync(other, default) == unaffected &&
            reads == 3, "A watched source change replaces the cached raster despite identical file attributes");
    }

    /// <summary>Checks that watcher invalidation distinguishes companion writes from physical source changes.</summary>
    private static void CheckWatchedFaceSources(string root) => MetadataContext.Run(async ui =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-watcher")).FullName;
        var path = Path.Combine(folder, "photo.jpg");
        File.WriteAllText(path, "old");
        var stamp = SourceStamp.Read(path);
        var cache = new FaceDetectionCache();
        cache.Publish(cache.Begin(folder), [new(path, Detection(path, stamp), null)]);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var metadata = new MetadataDirectory(new ImageMetadataService(), () => true, ui,
            originalChanges: (directory, changes) =>
            {
                cache.InvalidateSources(directory, changes);
                if (changes is null || changes.Contains(path)) notified.TrySetResult();
            });
        metadata.Open(new(folder, [path]));
        await metadata.Indexing!;
        File.WriteAllText(Path.ChangeExtension(path, ".xmp"), "<xmp/>");
        await WaitForMetadataAsync(() => metadata.For(path).HasXmp);
        Assert(!notified.Task.IsCompleted && cache.Find(path, stamp) is not null,
            "An XMP notification does not evict detection data");
        RewriteWithSameStamp(path, "new");
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(SourceStamp.Read(path) == stamp && cache.Find(path, stamp) is null,
            "The filesystem watcher evicts face geometry even when the source stamp is unchanged");
    });

    /// <summary>Routes autonomous companion writes to metadata with the filesystem watcher disabled.</summary>
    private static void CheckFaceCompanionWithoutWatcher(string root) => MetadataContext.Run(async ui =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-unwatched")).FullName;
        var path = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.White, 128, 128)) picture.Write(path);
        using var session = new DirectorySession(new BrowserStub((name, _) => Task.FromResult(
            new DirectorySelection(name, [path]))));
        await session.SelectAsync(folder);
        using var metadata = new MetadataDirectory(new ImageMetadataService(), () => false, ui, watchChanges: false);
        metadata.Open(new(folder, [path]));
        await metadata.Indexing!;
        using var model = new AnalysisViewModel(session, () => new CatalogPreferences(SaveFaceCache: true),
            () => "", new AnalysisRunner(), faceCache: new FaceDetectionCache());
        int events = 0;
        model.CompanionWritten += changed =>
        {
            events++;
            metadata.CompanionWritten(changed);
        };
        await model.DetectFaces.ExecuteAsync();
        await WaitForMetadataAsync(() => metadata.For(path).HasXmp);
        Assert(events == 1, "Autonomous cache creation refreshes metadata even without a watcher");
        await model.DetectFaces.ExecuteAsync();
        Assert(events == 1, "Reusing the same companion does not notify metadata");
    });

    /// <summary>Restores a saved overlay into a fresh session without loading new image pixels.</summary>
    private static void CheckPersistedFaceTile(string root) => MetadataContext.Run(async ui =>
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "face-restart")).FullName;
        var path = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.White, 200, 100)) picture.Write(path);
        var stamp = SourceStamp.Read(path);
        var writer = new XmpFaceCache();
        var photo = Detection(path, stamp) with { Detector = YuNetFaceDetector.Identity() };
        await writer.SaveAsync(photo, default);
        using var metadata = new MetadataDirectory(new ImageMetadataService(), () => false, ui);
        metadata.Open(new(folder, [path]));
        await metadata.Indexing!;
        var cache = new FaceDetectionCache();
        var loader = new FaceTileLoader(stamp);
        var tile = new ImageThumbnailViewModel<string>(path, loader, metadata: metadata.For(path), faceCache: cache);
        tile.Realize();
        await loader.Provisional.Task;
        loader.Final.SetResult();
        await WaitForMetadataAsync(() => tile.Preview == "final");
        Assert(cache.Find(path, stamp) is null && tile.FaceRegions is null,
            "The persisted result is not loaded while overlays are hidden");
        cache.Toggle();
        await WaitForMetadataAsync(() => tile.FaceRegions?.Count == 1);
        Assert(loader.Loads == 1, "The overlay reuses XMP after restart without reloading the thumbnail");
        await writer.SaveAsync(photo with { Occurrences = [] }, default);
        await WaitForMetadataAsync(() => tile.FaceRegions?.Count == 0);
        Assert(loader.Loads == 1, "A watched XMP change replaces restored regions without decoding the image");
        var restored = await new XmpFaceCache().ReadAsync(path, YuNetFaceDetector.Identity(), default);
        cache.Publish(cache.Begin(folder), [new(path, restored, null)]);
        var sidecar = Path.ChangeExtension(path, ".xmp");
        var previousTicks = File.GetLastWriteTimeUtc(sidecar);
        var previousSize = new FileInfo(sidecar).Length;
        var before = File.ReadAllText(sidecar);
        File.WriteAllText(sidecar, before.Replace("success", "failure", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(sidecar, previousTicks);
        await WaitForMetadataAsync(() => tile.FaceRegions is null);
        Assert(new FileInfo(sidecar).Length == previousSize && File.GetLastWriteTimeUtc(sidecar) == previousTicks,
            "A published XMP result is invalidated even if the changed companion's length and timestamp match");
        var inference = photo with { Origin = FaceDetectionOrigin.Inference };
        cache.Publish(cache.Begin(folder), [new(path, inference, null)]);
        cache.InvalidateCompanion(path);
        Assert(tile.FaceRegions?.Count == 1, "A fresh inference does not depend on the companion");
        tile.Unrealize();
    });

    /// <summary>Provides labelled pixels for the source eviction test.</summary>
    private sealed class FaceRasterProvider(Func<ThumbnailRequest, ThumbnailResult<string>?> read) : IThumbnailProvider<string>
    {
        /// <inheritdoc />
        public ThumbnailResult<string>? Read(ThumbnailRequest request, CancellationToken token) => read(request);
    }

    /// <summary>Builds a light result with one known normalized region.</summary>
    private static PhotoFaceDetection Detection(string path, SourceStamp stamp) =>
        PhotoFaceDetection.FromInference(path, stamp, 200, 100, "test-model", [new(new(.25f, .25f, .5f, .5f), .9f)]);

    /// <summary>Publishes only after a test-controlled treatment boundary.</summary>
    private sealed class DeferredFaceRunner(Task completion, SourceStamp stamp, PhotoFaceDetection? fixedResult = null) : IAnalysisRunner
    {
        /// <inheritdoc />
        public Task RunAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress, Action<string> stateOpened,
            Action<string> diagnostic, CancellationToken token) => completion;

        /// <inheritdoc />
        public async Task RunWithFacesAsync(AnalysisRequest request, IProgress<AnalysisProgress> progress,
            Action<string> stateOpened, Action<string> diagnostic, Action<IReadOnlyList<FaceDetectionOutcome>> publishFaces,
            CancellationToken token)
        {
            await completion;
            publishFaces(request.Files.Select(path => new FaceDetectionOutcome(path, fixedResult ?? Detection(path, stamp), null)).ToArray());
        }
    }

    /// <summary>Controls the moment a provider swaps incompatible pixels for a verified original.</summary>
    private sealed class FaceTileLoader(SourceStamp stamp) : IThumbnailLoader<string>
    {
        public TaskCompletionSource Provisional { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Loads { get; private set; }

        /// <inheritdoc />
        public Task<string> LoadAsync(string path, CancellationToken token) => throw new NotSupportedException();

        /// <inheritdoc />
        public async IAsyncEnumerable<ThumbnailResult<string>> StreamAsync(string path, [EnumeratorCancellation] CancellationToken token)
        {
            Loads++;
            yield return new(new(path, stamp), "preview", 200, 100, 1, ThumbnailSource.WindowsCache, ThumbnailQuality.Preview);
            Provisional.TrySetResult();
            await Final.Task.WaitAsync(token);
            yield return new(new(path, stamp), "final", 200, 100, 1, ThumbnailSource.Original, ThumbnailQuality.Final);
        }
    }
}
