using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.Settings;
using ImageMagick;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Checks passive precedence, invalidation, autonomous persistence and simulation through SQLite.</summary>
    private static async Task CheckCatalogFaceRestoreAsync(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "face-sql")).FullName;
        string path = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.White, 200, 100)) picture.Write(path);
        string second = Path.Combine(folder, "other.png");
        File.Copy(path, second);
        string stampChanged = Path.Combine(folder, "stamp.png");
        File.Copy(path, stampChanged);
        var stamp = SourceStamp.Read(path);
        var detector = YuNetFaceDetector.Identity();
        var persisted = Detection(path, stamp) with { Detector = detector };
        var other = Detection(second, SourceStamp.Read(second)) with { Detector = detector };
        var store = CatalogStore.Create(Path.Combine(root, "face-sql.imc"));
        var storage = store.GetOrAddRoot(folder);
        var index = new CatalogIndexer(store, storage);
        await index.RunAsync([path, stampChanged], default);
        Guid id = store.Search(new(Text: "photo")).Single().PhotographId;
        store.ImportDetection(id, persisted);
        var restarted = CatalogStore.Open(store.Path);
        var context = new FaceCatalogContext(restarted, 1);
        var reader = new FaceDetectionRestoreService(detector);
        var initial = await reader.RestoreAsync(path, stamp, context, false, default);
        Assert(initial is { Source: FaceRegionSource.CatalogIndependent } &&
            initial.Detection.Occurrences.SequenceEqual(persisted.Occurrences) && reader.XmpReads == 0,
            "A new desktop session restores geometry from SQLite without opening a companion or portrait");
        var xmp = new XmpFaceCache();
        var empty = PhotoFaceDetection.FromInference(path, stamp, 200, 100, detector, []);
        await xmp.SaveAsync(empty, default);
        var fromBoth = await reader.RestoreAsync(path, stamp, context, false, default);
        Assert(fromBoth?.Detection.Faces.Count == 1, "SQLite precedes a simultaneously valid XMP");
        store.ImportDetection(id, empty);
        Assert((await reader.RestoreAsync(path, stamp, context, false, default))?.Detection.Faces.Count == 0,
            "A compatible empty SQLite result terminates lookup");
        await new XmpFaceCache(appendExtension: true).SaveAsync(other, default);
        Assert((await reader.RestoreAsync(second, other.Stamp, context, true, default)) is { Source: FaceRegionSource.Xmp },
            "A photo absent from SQLite restores its append XMP");
        Assert((await reader.RestoreAsync(second, other.Stamp, null, true, default))?.Detection.Faces.Count == 1,
            "An absent catalog still permits standalone XMP restoration");
        var departed = CatalogStore.Create(Path.Combine(root, "unavailable-faces.imc"));
        File.Delete(departed.Path);
        Assert((await reader.RestoreAsync(second, other.Stamp, new(departed, 2), true, default)) is { Source: FaceRegionSource.Xmp },
            "An inaccessible SQLite file still permits valid XMP restoration");

        var xmpIndexer = new CatalogIndexer(store, storage, detectorIdentity: detector);
        await xmpIndexer.RunAsync([second], default);
        var dependent = await reader.RestoreAsync(second, other.Stamp, context, true, default);
        Assert(dependent is { Source: FaceRegionSource.CatalogWithXmp }, "A matching companion hash allows dependent SQLite restoration");
        string companion = second + ".xmp";
        string text = File.ReadAllText(companion);
        File.WriteAllText(companion, text.Replace("success", "failure", StringComparison.Ordinal));
        Assert(await reader.RestoreAsync(second, other.Stamp, context, true, default) is null,
            "An edited XMP cannot validate the dependent SQLite result");
        File.WriteAllText(companion, text);
        string stem = Path.ChangeExtension(second, ".xmp");
        File.Copy(companion, stem);
        Assert(await reader.RestoreAsync(second, other.Stamp, context, true, default) is null,
            "Two companion conventions are ambiguous for automatic restoration");
        File.Delete(stem);
        File.Delete(companion);
        Assert(await reader.RestoreAsync(second, other.Stamp, context, true, default) is null,
            "Deleting the companion invalidates dependent geometry");
        File.WriteAllText(companion, text);
        var secondId = store.Search(new(Text: "other")).Single().PhotographId;
        store.ImportDetection(secondId, other with { Detector = "superseding-model" });
        Assert(await reader.RestoreAsync(second, other.Stamp, context, true, default) is null,
            "A formerly current XMP version marked replaced never reappears as fallback");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(1));
        Assert(await reader.RestoreAsync(path, stamp, context, false, default) is null,
            "A changed original cannot receive previous geometry");

        string auto = Path.Combine(folder, "autonomous.png");
        File.Copy(second, auto);
        var autoDetection = Detection(auto, SourceStamp.Read(auto)) with { Detector = detector };
        await xmp.SaveAsync(autoDetection, default);
        var runner = new AnalysisRunner(intelligenceProvider: (_, _) => throw new InvalidOperationException("Ollama invoked"));
        string state = Path.Combine(folder, "semantic-checkpoint.json");
        var prefs = new CatalogPreferences(Url: "invalid", StatePath: state, ActiveCatalogPath: store.Path) { ActiveCatalog = store };
        var request = new AnalysisRequest(folder, [auto], "", prefs, false, FacesOnly: true);
        IReadOnlyList<FaceDetectionOutcome>? results = null;
        long before = store.WriteCount;
        await runner.RunWithFacesAsync(request with { Preferences = prefs with { DryRun = true } }, new ProgressLog(),
            _ => throw new InvalidOperationException("Checkpoint created"), _ => { }, batch => results = batch, default);
        Assert(store.WriteCount == before && results?.Single().Detection is { Origin: FaceDetectionOrigin.Xmp },
            "Autonomous simulation restores compatible XMP without altering SQLite");
        await runner.RunWithFacesAsync(request, new ProgressLog(), _ => throw new InvalidOperationException("Checkpoint created"),
            _ => { }, batch => results = batch, default);
        var indexed = store.Search(new(Text: "autonomous")).Single();
        Assert(results?.Single().Detection?.Faces.Count == 1 && indexed.CurrentDetectionId is not null &&
            store.ListPortraits(indexed.PhotographId).Count == 1 && !File.Exists(state),
            "Autonomous detection persists current geometry and missing portraits without Ollama or checkpoints");
        await runner.RunWithFacesAsync(request, new ProgressLog(), _ => { }, _ => { }, batch => results = batch, default);
        Assert(results?.Single().Detection?.Origin == FaceDetectionOrigin.Catalog &&
            store.Search(new(Text: "autonomous")).Single().CurrentDetectionId == indexed.CurrentDetectionId,
            "A subsequent autonomous run reuses the same persistent version");

        Assert(restarted.WriteCount == 0, "Passive restoration uses only read operations");
        string preferencesFile = Path.Combine(root, "visible-regions.json");
        File.WriteAllText(preferencesFile, "{}");
        var settingsStore = new PreferencesStore(preferencesFile);
        var settings = new SettingsViewModel(settingsStore, new SettingsDialogStub(_ => false));
        await settings.InitializeAsync();
        Assert(settings.Current.ShowFaceRegions, "An old configuration defaults to showing regions");
        await settings.ToggleFaceRegionsAsync();
        Assert(!(await new PreferencesStore(preferencesFile).LoadAsync()).ShowFaceRegions &&
            !settings.Current.DetectFaces && !settings.Current.SaveFaceCache,
            "The explicit display choice survives restart and is independent of detection");
    }

    /// <summary>Exercises late connection, catalog switching, recycled tiles and newer inference precedence.</summary>
    private static void CheckCatalogTileTransitions(string root) => MetadataContext.Run(async _ =>
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "face-tile-sql")).FullName;
        string path = Path.Combine(folder, "photo.png");
        using (var picture = new MagickImage(MagickColors.White, 200, 100)) picture.Write(path);
        var stamp = SourceStamp.Read(path);
        var store = CatalogStore.Create(Path.Combine(root, "face-tile.imc"));
        await new CatalogIndexer(store, store.GetOrAddRoot(folder)).RunAsync([path], default);
        var first = Detection(path, stamp);
        store.ImportDetection(store.Search(new()).Single().PhotographId, first);
        var cache = new FaceDetectionCache();
        cache.SetVisible(true);
        var reader = new FaceDetectionRestoreService(first.Detector);
        var loader = new FaceTileLoader(stamp);
        var tile = new ImageThumbnailViewModel<string>(path, loader, faceCache: cache, faceRestore: reader);
        tile.Realize();
        await loader.Provisional.Task;
        loader.Final.SetResult();
        await WaitForMetadataAsync(() => tile.Preview is "final");
        Assert(tile.FaceRegions is null, "A tile realized before validation has no speculative catalog result");
        cache.SetCatalog(new(store, 1));
        await WaitForMetadataAsync(() => tile.FaceRegions?.Count == 1);
        tile.Realize();
        tile.Unrealize();
        Assert(tile.FaceRegions?.Count == 1 && loader.Loads == 1, "A shared detail realization retains the verified raster and overlay");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.BeforeRead = _ => { entered.TrySetResult(); return release.Task; };
        cache.SetCatalog(new(store, 2));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cache.SetCatalog(null);
        var fresh = first with { Occurrences = [] };
        cache.Publish(cache.Begin(folder), [new(path, fresh, null)]);
        tile.Unrealize();
        release.SetResult();
        await Task.Delay(20);
        Assert(tile.FaceRegions is null && cache.Find(path, stamp) == fresh,
            "A recycled tile and stale catalog restoration cannot overwrite newer in-memory inference");
        tile.Retire();
    });

    /// <summary>Measures a simulated 24-tile first screen with the actual bounded restore lane.</summary>
    private static void RunFaceRestoreBenchmark(string root) => MetadataContext.Run(async _ =>
    {
        foreach (int count in (int[])[100, 500])
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, $"screen-{count}")).FullName;
            string sample = Path.Combine(folder, "photo-000.png");
            using (var picture = new MagickImage(MagickColors.White, 200, 100)) picture.Write(sample);
            string[] photos = Enumerable.Range(0, count).Select(i => Path.Combine(folder, $"photo-{i:D3}.png")).ToArray();
            foreach (string photo in photos.Skip(1)) File.Copy(sample, photo);
            var store = CatalogStore.Create(Path.Combine(root, $"screen-{count}.imc"));
            await new CatalogIndexer(store, store.GetOrAddRoot(folder)).RunAsync(photos, default);
            foreach (var photo in store.Search(new(Limit: 1000)))
            {
                string path = Path.Combine(folder, photo.RelativePath);
                store.ImportDetection(photo.PhotographId, Detection(path, SourceStamp.Read(path)));
            }

            var reopened = CatalogStore.Open(store.Path);
            var reader = new FaceDetectionRestoreService("test-model");
            var cache = new FaceDetectionCache();
            cache.SetCatalog(new(reopened, 1));
            const int screen = 24;
            var tiles = photos.Take(screen).Select(path =>
            {
                var loader = new FaceTileLoader(SourceStamp.Read(path));
                loader.Final.SetResult();
                return new ImageThumbnailViewModel<string>(path, loader, faceCache: cache, faceRestore: reader);
            }).ToArray();
            var baseline = Stopwatch.StartNew();
            foreach (var tile in tiles) tile.Realize();
            await WaitForMetadataAsync(() => tiles.All(tile => tile.Preview is "final"));
            double thumbnailsOnlyMs = baseline.Elapsed.TotalMilliseconds;
            foreach (var tile in tiles) tile.Unrealize();
            var timer = Stopwatch.StartNew();
            cache.SetVisible(true);
            foreach (var tile in tiles) tile.Realize();
            double thumbnailsMs = timer.Elapsed.TotalMilliseconds;
            await WaitForMetadataAsync(() => tiles.All(tile => tile.FaceRegions?.Count == 1));
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                count, screen, thumbnailsOnlyMs, thumbnailsMs, regionsMs = timer.Elapsed.TotalMilliseconds,
                catalogLookups = reader.CatalogReads, sqliteConnections = reader.CatalogReads + reader.ReplacementChecks,
                sqliteStatements = reader.CatalogReads * 8, xmpReads = reader.XmpReads,
                cacheBytes = cache.EstimatedBytes, inference = 0, writes = reopened.WriteCount
            }));
            foreach (var tile in tiles) tile.Retire();
        }
    });
}
