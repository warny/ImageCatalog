using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Faces;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Ollama;

namespace ImageCatalog.Cli;

/// <summary>Indexes, detects or analyzes a selection of photographs.</summary>
internal sealed class AnalysisCommand(Options options, CancellationToken token)
{
    private readonly XmpFaceCache cache = new(options.Naming == "append");

    /// <summary>Runs a catalog operation or an analysis and maps its outcome to an exit code.</summary>
    public static async Task<int> RunAsync(Options options)
    {
        using var scope = new CommandScope();
        try
        {
            return await CatalogCommand.TryRunAsync(options, scope.Token)
                ?? await new AnalysisCommand(options, scope.Token).ExecuteAsync();
        }
        catch (OperationCanceledException) when (scope.IsCancelled)
        {
            Console.Error.WriteLine(options.FacesOnly ? "Détection annulée." : "Interrompu ; état de reprise conservé.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    /// <summary>Validates the options, prepares the shared services and selects the processing mode.</summary>
    private async Task<int> ExecuteAsync()
    {
        ValidateCatalogUse();
        var catalog = options.Catalog is null ? null : CatalogStore.Open(options.Catalog, migrate: !options.DryRun);
        var thumbnails = ThumbnailProvidersConfiguration.Current;
        if (!Directory.Exists(options.Directory)) throw new DirectoryNotFoundException(options.Directory);
        ValidateFaceUse();
        if (options.Naming is not ("stem" or "append"))
            throw new ArgumentException("--sidecar-naming doit être stem ou append.");
        AnalysisDefaults.ValidateGenerationLimit(options.GenerationLimit);
        var url = options.FacesOnly || options.IndexOnly ? null :
            AnalysisDefaults.ValidateEndpoint(options.Url, options.Naming, options.Timeout, options.ContextWindow);
        var files = ImageSelection.Enumerate(options.Directory, token, options.Recursive,
            options.IncludeExtensions, options.ExcludeExtensions, options.IncludePattern, options.ExcludePattern, thumbnails);

        using var lazyModel = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
        CatalogIndexer? indexing = null;
        if (catalog?.ResolveRoot(options.Directory, create: !options.DryRun, options.StorageRoot) is { } root)
        {
            indexing = CreateIndexer(catalog, root, lazyModel);
            if (options.IndexOnly) return await IndexAsync(indexing, files);
            if (!options.DryRun) await PrepareCatalogAsync(catalog, root, files);
        }

        using var detector = options.DetectFaces || options.FacesOnly
            ? new CachedFaceDetector<YuNetFaceDetector>(cache, YuNetFaceDetector.Identity(), () => new(),
                options.ForceFaceDetection, Console.Error.WriteLine) : null;
        if (options.FacesOnly) return await new FacesOnlyCommand(options, cache, detector!, thumbnails, token).RunAsync(files);

        Console.WriteLine($"Images retenues : {files.Length}");
        if (files.Length != 0) await AnalyzeAsync(files, url!, indexing, detector);
        return 0;
    }

    /// <summary>Rejects incompatible consolidation, indexing and catalog options.</summary>
    private void ValidateCatalogUse()
    {
        if (options.ConsolidateOnly && (options.IndexOnly || options.FacesOnly || options.DetectFaces || options.Force || options.NoConsolidation))
            throw new ArgumentException("Options incompatibles avec --consolidate-only.");
        if (options.IndexOnly && (options.Catalog is null || options.FacesOnly || options.SaveFaceCache || options.Force || options.DryRun || options.ForceFaceDetection))
            throw new ArgumentException("--index-only exige --catalog et fonctionne sans écriture XMP, sans --force ni simulation.");
        if ((options.ImportFaceCache || options.RefreshIndex) && !options.IndexOnly)
            throw new ArgumentException("--import-face-cache et --refresh-index exigent --index-only.");
        if (options.Catalog is not null && options.FacesOnly)
            throw new ArgumentException("Utiliser --index-only --detect-faces pour indexer les détections dans le catalogue.");
        if (options.StorageRoot is not null && options.Catalog is null)
            throw new ArgumentException("--storage-root exige --catalog.");
    }

    /// <summary>Rejects incompatible detection and cache options.</summary>
    private void ValidateFaceUse()
    {
        if (options.FacesOnly && (options.DetectFaces || options.DryRun || options.Force))
            throw new ArgumentException("--faces-only est incompatible avec --detect-faces, --dry-run et --force.");
        if (!options.FacesOnly && options.FaceDiagnostics is not null)
            throw new ArgumentException("--face-diagnostics exige --faces-only.");
        if ((options.SaveFaceCache || options.ForceFaceDetection) && !options.FacesOnly && !options.DetectFaces)
            throw new ArgumentException("Les options de cache exigent --faces-only ou --detect-faces.");
        if (options.SaveFaceCache && options.DryRun)
            throw new ArgumentException("--save-face-cache est incompatible avec --dry-run.");
    }

    /// <summary>Configures detection and portraits for the requested mode.</summary>
    private CatalogIndexer CreateIndexer(CatalogStore catalog, StorageRoot root, LazyCatalogDetector<YuNetFaceDetector> model) =>
        new(catalog, root, options.Naming == "append",
            options.DetectFaces || options.ImportFaceCache ? YuNetFaceDetector.Identity() : null,
            options.DetectFaces ? model : null, options.DryRun ? null : new FacePreviewExtractor());

    /// <summary>Indexes the selection without semantic analysis.</summary>
    private async Task<int> IndexAsync(CatalogIndexer indexing, string[] files)
    {
        var indexed = await indexing.RunAsync(files, token, Console.Error.WriteLine, refreshMetadata: options.RefreshIndex);
        Console.WriteLine(JsonSerializer.Serialize(indexed));
        return indexed.Errors == 0 ? 0 : 1;
    }

    /// <summary>Refreshes the catalog metadata before a real analysis.</summary>
    private async Task PrepareCatalogAsync(CatalogStore catalog, StorageRoot root, string[] files)
    {
        var prepared = await new CatalogIndexer(catalog, root, options.Naming == "append").RunAsync(files, token, Console.Error.WriteLine);
        Console.Error.WriteLine($"Catalogue : {prepared.Created} créations, {prepared.Updated} actualisations, {prepared.Errors} erreurs.");
    }

    /// <summary>Runs the shared inference campaign with the optional catalog callbacks.</summary>
    private async Task AnalyzeAsync(string[] files, Uri url, CatalogIndexer? indexing, IFaceDetector? detector)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { BaseAddress = url, Timeout = TimeSpan.FromSeconds(options.Timeout) };
        var client = options.CreateClient(http, options.Model, options.ContextWindow, options.Url, options.GenerationLimit);
        var outcome = await ReferenceRunner.RunAsync(options.Directory, files, client, options.Model, url, options.ContextWindow, options.Naming,
            options.State, new(options.Readers, options.AiWorkers, options.QueueCapacity, options.ContextBatchChars, options.Instruction),
            options.Force, options.DryRun, token, diagnostic: Console.WriteLine, enrichment: options.Policy(),
            consolidation: options.Consolidation(client),
            checkProjection: indexing is null ? null : indexing.CheckSemanticProjection,
            prepareProjection: indexing is null ? null : indexing.PrepareSemanticProjectionAsync,
            reconcile: indexing is null ? null : (path, result, ct) => ReconcileAsync(indexing, path, result, ct),
            detection: detector is null ? null : new FaceDetectionService(AnalysisDetector(indexing, detector)),
            saveDetection: options.SaveFaceCache || indexing is not null ? (photo, ct) => SaveDetectionAsync(indexing, photo, ct) : null);
        if (outcome.CleanupWarning is { } warning) Console.Error.WriteLine(warning);
        if (outcome.StateDeleted) Console.WriteLine("État de reprise supprimé.");
        Console.WriteLine("Terminé. Les fichiers images originaux sont inchangés.");
    }

    /// <summary>Lets a real analysis reuse the detections of the catalog.</summary>
    private IFaceDetector AnalysisDetector(CatalogIndexer? indexing, IFaceDetector detector) =>
        indexing is null || options.DryRun ? detector :
            indexing.ForAnalysis(Console.Error.WriteLine, options.ForceFaceDetection ? detector : null);

    /// <summary>Refreshes the catalog after a changed or unindexed companion.</summary>
    private static async Task ReconcileAsync(CatalogIndexer indexing, string path, SidecarWriteResult result, CancellationToken token)
    {
        if (result.Changed || result.ContentHash != null && indexing.RequiresSynchronization(path, result.ContentHash))
            await indexing.SynchronizeAsync(path, token);
    }

    /// <summary>Persists a detection in the catalog, then in its companion when requested.</summary>
    private async Task SaveDetectionAsync(CatalogIndexer? indexing, PhotoFaceDetection photo, CancellationToken token)
    {
        if (indexing is not null) await indexing.PersistAnalysisDetectionAsync(photo, token);
        if (options.SaveFaceCache && (await cache.SaveAsync(photo, token)).Changed && indexing is not null)
            await indexing.SynchronizeAsync(photo.Path, token);
    }
}
