using System.Text.Json;
using ImageCatalog.Faces;
using CommandLine;
using ImageCatalog.Cli;
using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Formats.Metadata;
using ImageCatalog.Ollama;
using ImageCatalog.Index;
using ImageCatalog.FaceRecognition;
using ImageCatalog.FaceRecognition.SFace;
using ImageCatalog.RecognitionPipeline;

var switches = args.Select(a => a.Split('=')[0]).ToHashSet(StringComparer.Ordinal);
if (switches.Overlaps(["--restore-xmp", "--analyze-references", "--resolve-people-references", "--check-analysis-freshness"]))
{
    if (!switches.Contains("--analyze-references") && switches.Overlaps(["--instruction", "--model", "--ollama-url",
        "--force", "--state", "--readers", "--ai-workers", "--queue-capacity", "--context-window", "--context-batch-chars", "--timeout"]) ||
        switches.Contains("--filter") && !switches.Contains("--check-analysis-freshness")) return 2;
    return await Parser.Default.ParseArguments<ReferenceOptions>(args).MapResult(References, _ => Task.FromResult(2));
}

/// <summary>Shares the campaign engine with WPF and keeps inspection and resolution offline.</summary>
static async Task<int> References(ReferenceOptions options)
{
    if (new[] { options.Analyze, options.Resolve, options.Check, options.Restore }.Count(x => x != null) != 1 ||
        options.Naming is not ("append" or "stem") || options.Check != null && options.Simulation) return 2;
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    var report = new ReferenceReport { Simulated = options.Simulation };
    try
    {
        if (options.AdoptEdits && options.Analyze == null || options.Documentary && options.Check == null || options.FolderDepth is < 0 or > 5 || options.Property != null && options.Restore == null ||
            options.RestoreMode is not ("complete" or "repair-technical" or "reconstruct" or "preserve") ||
            options.Restore != null && options.RestoreMode == "preserve" ||
            options.KeywordsMode is not ("merge" or "complete" or "replace" or "preserve") ||
            new[] { options.MetadataMode, options.TitleMode, options.DescriptionMode }.Any(v =>
                v is not (null or "preserve" or "complete" or "replace" or "enrich"))) return 2;
        var mode = Enum.Parse<RestoreMode>(options.RestoreMode.Replace("-", ""), true);
        var policy = new EnrichmentOptions(
                    Enum.Parse<EditorialMode>(options.TitleMode ?? options.MetadataMode, true),
                    Enum.Parse<EditorialMode>(options.DescriptionMode ?? options.MetadataMode, true),
                    Enum.Parse<EditorialMode>(options.KeywordsMode, true), mode, FileName: !options.NoFile,
                    FolderDepth: options.FolderDepth, Collective: !options.NoCollective, AdoptEdits: options.AdoptEdits);
        string selected = Path.GetFullPath(options.Analyze ?? options.Resolve ?? options.Restore ?? options.Check!);
        bool folder = Directory.Exists(selected);
        if (!folder && (options.Recursive || options.Include != "*" || options.Exclude != "" ||
            options.Extensions != ImageSelection.SupportedExtensions || options.ExcludeExtensions != "")) return 2;
        string directory = folder ? selected : Path.GetDirectoryName(selected)!;
        string[] files = folder ? ImageSelection.Enumerate(directory, stop.Token, options.Recursive, options.Extensions,
            options.ExcludeExtensions, options.Include, options.Exclude) : [selected];
        report.Selected = files.Length;
        if (options.Analyze != null)
        {
            if (options.SendNames && options.AliasesOnly) return 2;
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                BaseAddress = AnalysisDefaults.ValidateEndpoint(options.Url, options.Naming, options.Timeout, options.Window),
                Timeout = TimeSpan.FromSeconds(options.Timeout)
            };
            await ReferenceRunner.RunAsync(directory, files, new OllamaClient(http, options.Model, options.Window, sendNames: options.SendNames || !options.AliasesOnly && AnalysisDefaults.LocalNames(options.Url)),
                options.Model, http.BaseAddress, options.Window, options.Naming, options.State,
                new(options.Readers, options.Workers, options.Capacity, options.Batch, options.Instruction),
                options.Force, options.Simulation, stop.Token, report: report, enrichment: policy);
        }
        else
        {
            var cache = new XmpFaceCache(options.Naming == "append");
            if (options.Check != null)
            {
                if (options.Filter != null && !Enum.GetNames<ReferenceStatus>().Append("CollectiveStale")
                    .Concat(["RevisionStale", "SelectionChanged", "Incomplete", "Unknown", "DocumentaryStale", "Unchecked", "Publish", "Inference"]).Contains(options.Filter, StringComparer.OrdinalIgnoreCase)) return 2;
                foreach (var row in await cache.InspectSeriesAsync(files, stop.Token, options.Documentary, policy))
                {
                    if (options.Filter == null || row.Status.ToString().Equals(options.Filter, StringComparison.OrdinalIgnoreCase) ||
                        row.Documentary == "Stale" && options.Filter.Equals("DocumentaryStale", StringComparison.OrdinalIgnoreCase) ||
                        row.Documentary is "Unchecked" or "Publish" && options.Filter.Equals(row.Documentary, StringComparison.OrdinalIgnoreCase) ||
                        row.NeedsInference && options.Filter.Equals("Inference", StringComparison.OrdinalIgnoreCase) ||
                        row.History != "Current" && options.Filter.Equals(row.History, StringComparison.OrdinalIgnoreCase) ||
                        row.SelectionChanged && options.Filter.Equals("SelectionChanged", StringComparison.OrdinalIgnoreCase) ||
                        row.CollectiveStale && options.Filter.Equals("CollectiveStale", StringComparison.OrdinalIgnoreCase) ||
                        row.RevisionStale && options.Filter.Equals("RevisionStale", StringComparison.OrdinalIgnoreCase))
                        Console.WriteLine(JsonSerializer.Serialize(new { row.Path, row.Documentary, row.NeedsInference, status = row.Status.ToString(), row.History, row.ScopeCompatible, row.SelectionChanged, row.CollectiveStale, row.RevisionStale }));
                    else report.Excluded++;
                }
                report.Completed = true;
                return 0;
            }
            foreach (var path in files)
            {
                stop.Token.ThrowIfCancellationRequested();
                try
                {
                    if (options.Restore != null)
                    {
                        var restored = await cache.RestoreAsync(path, mode, options.Simulation, stop.Token,
                            options.Property?.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet());
                        Console.WriteLine(JsonSerializer.Serialize(restored));
                        if (!restored.Result.Changed) report.Unchanged++;
                        else if (restored.Outcome == "Créé") report.Created++;
                        else report.Modified++;
                        continue;
                    }
                    var result = await cache.ProcessReferencesAsync(path, null, "", "", stop.Token, options.Simulation);
                    if (result.Changed) report.Modified++; else report.Unchanged++;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException or ImageMagick.MagickException)
                {
                    report.Errors++;
                    Console.Error.WriteLine($"{path} — {ex.Message}");
                }
            }
        }
        report.Completed = report.Errors == 0;
        return report.Errors == 0 ? 0 : 1;
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { report.Cancelled = true; return 130; }
    catch (Exception ex) { report.Errors++; Console.Error.WriteLine(ex.Message); return 1; }
    finally
    {
        Console.CancelKeyPress -= cancel;
        Console.WriteLine(JsonSerializer.Serialize(new { options.Simulation, report }, new JsonSerializerOptions { IncludeFields = true }));
    }
}

if (args.Contains("--sync-people-xmp"))
    return await Parser.Default.ParseArguments<PeopleSyncOptions>(args).MapResult(Synchronize, ParseFailure);

/// <summary>Runs a model-free catalog export with explicit scope and optional private diagnostics.</summary>
static async Task<int> Synchronize(PeopleSyncOptions o)
{
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        if (!o.Sync || o.Naming is not ("stem" or "append") || o.All == (o.Directory != null) ||
            o.All && o.Recursive || o.Directory != null && string.IsNullOrWhiteSpace(o.Directory))
            throw new ArgumentException("Choisir --all-catalog ou --directory DOSSIER [--recursive] et stem ou append.");
        var catalog = CatalogStore.Open(o.Catalog, migrate: false);
        var scope = catalog.CaptureRecognitionScope(o.Directory, o.Recursive, token: stop.Token);
        var policy = new PeopleExport(!o.ExcludeHuman, o.Policy == null ? null : PersonGroupingPolicy.Load(o.Policy),
            o.Identifiers, o.Simulation, o.Naming == "append", PublicIds: o.PublicIds);
        var report = await catalog.SyncPeopleAsync(scope, policy, token: stop.Token);
        Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { IncludeFields = true }));
        if (o.Private) Console.Error.WriteLine(JsonSerializer.Serialize(report.Details));
        return report.ExitCode;
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
    catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    finally { Console.CancelKeyPress -= cancel; }
}

return await Parser.Default.ParseArguments<Options>(args).MapResult(
    options => options.GroupPeoplePolicy is not null
        ? Parser.Default.ParseArguments<GroupingOptions>(args).MapResult(_ => Run(options), ParseFailure)
        : options.SimilarOccurrence is not null || options.SimilarityProvider is not null ||
        args.Any(arg => arg is "--similarity-top" or "--similarity-minimum" ||
            arg.StartsWith("--similarity-top=", StringComparison.Ordinal) || arg.StartsWith("--similarity-minimum=", StringComparison.Ordinal))
        ? Parser.Default.ParseArguments<SimilarityOptions>(args).MapResult(_ => Run(options), ParseFailure)
        : options.RecognitionModel is null ? Run(options) :
        Parser.Default.ParseArguments<RecognitionOptions>(args).MapResult(_ => Run(options), ParseFailure),
    ParseFailure);

/// <summary>Returns a successful exit only for parser-generated help and version requests.</summary>
static Task<int> ParseFailure(IEnumerable<Error> errors) =>
    Task.FromResult(errors.All(error => error is HelpRequestedError or VersionRequestedError) ? 0 : 1);

/// <summary>
/// Application entry point for the Image Catalog CLI tool.
/// Orchestrates image catalog generation and state management.
/// </summary>
static async Task<int> Run(Options o)
{
    using var stop = new CancellationTokenSource();
    ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
    Console.CancelKeyPress += cancel;
    try
    {
        if (o.GroupAction != null && o.GroupPeoplePolicy == null)
            throw new ArgumentException("--group-action requires --group-people.");
        if (o.GroupPeoplePolicy is { } policyFile)
        {
            var policy = PersonGroupingPolicy.Load(policyFile);
            var store = CatalogStore.Open(o.Catalog!);
            if (o.GroupAction is not (null or "group"))
            {
                var analysis = o.GroupAction switch
                {
                    "review" => store.ReevaluatePeople(policy, token: stop.Token),
                    "consolidate" => store.FindConsolidations(policy, token: stop.Token),
                    _ => throw new ArgumentException("--group-action: group, review or consolidate.")
                };
                Console.WriteLine(JsonSerializer.Serialize(analysis));
                return analysis.Interrupted ? 1 : 0;
            }
            var result = store.GroupPeople(policy, stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(result));
            return result.Cancelled ? 130 : result.Conflicts == 0 ? 0 : 1;
        }

        if (o.SimilarOccurrence is { } occurrence)
        {
            if (!Guid.TryParse(occurrence, out Guid target))
                throw new ArgumentException("UUID d’occurrence invalide.");
            var store = CatalogStore.Open(o.Catalog!, integrityCheck: false, migrate: false);
            var snapshot = store.ReadFaceSimilaritySnapshot(o.SimilarityProvider!, stop.Token);
            var source = snapshot.FindOccurrence(target);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                snapshot.CatalogId, snapshot.ProviderId, Provider = snapshot.Provider.Identity,
                Dimensions = snapshot.Provider.RepresentationDimensions, snapshot.PurgeGeneration,
                snapshot.Count, snapshot.InvalidRepresentations, Target = source,
                Candidates = snapshot.Search(target, o.SimilarityTop, o.SimilarityMinimum, stop.Token)
            }));
            return source is null ? 2 : 0;
        }

        if (o.RecognitionModel is { } model)
        {
            var recognitionCatalog = CatalogStore.Open(o.Catalog!);
            await using var provider = new SFaceProvider(model);
            var result = await new IncrementalRecognition(recognitionCatalog, provider).RunAsync(stop.Token);
            Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions
            {
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            }));
            return result.ProviderStatus == ProviderStatus.Ready &&
                result.ReadErrors + result.DecodeErrors + result.PreparationErrors + result.InferenceErrors +
                result.IncompatibleOutputs + result.ProviderErrors + result.SourceChanged + result.Refused + result.TooManyOccurrences == 0 ? 0 : 1;
        }

        var catalogCommand = RunCatalogCommand(o);
        if (catalogCommand is not null) return catalogCommand.Value;
        if (o.IndexOnly && (o.Catalog is null || o.FacesOnly || o.SaveFaceCache || o.Force || o.DryRun || o.ForceFaceDetection))
            throw new ArgumentException("--index-only exige --catalog et fonctionne sans écriture XMP, sans --force ni simulation.");
        if ((o.ImportFaceCache || o.RefreshIndex) && !o.IndexOnly)
            throw new ArgumentException("--import-face-cache et --refresh-index exigent --index-only.");
        if (o.Catalog is not null && o.FacesOnly)
            throw new ArgumentException("Utiliser --index-only --detect-faces pour indexer les détections dans le catalogue.");
        if (o.StorageRoot is not null && o.Catalog is null)
            throw new ArgumentException("--storage-root exige --catalog.");
        CatalogStore? catalog = o.Catalog is null ? null : CatalogStore.Open(o.Catalog, migrate: !o.DryRun);

        var thumbnails = ThumbnailProvidersConfiguration.Current;

        // Ensure the source directory exists
        if (!Directory.Exists(o.Directory)) throw new DirectoryNotFoundException(o.Directory);

        if (o.FacesOnly && (o.DetectFaces || o.DryRun || o.Force))
            throw new ArgumentException("--faces-only est incompatible avec --detect-faces, --dry-run et --force.");

        if (!o.FacesOnly && o.FaceDiagnostics is not null)
            throw new ArgumentException("--face-diagnostics exige --faces-only.");

        if ((o.SaveFaceCache || o.ForceFaceDetection) && !o.FacesOnly && !o.DetectFaces)
            throw new ArgumentException("Les options de cache exigent --faces-only ou --detect-faces.");
        if (o.SaveFaceCache && o.DryRun)
            throw new ArgumentException("--save-face-cache est incompatible avec --dry-run.");
        if (o.Naming is not ("stem" or "append"))
            throw new ArgumentException("--sidecar-naming doit être stem ou append.");

        var url = o.FacesOnly || o.IndexOnly ? null : AnalysisDefaults.ValidateEndpoint(o.Url, o.Naming, o.Timeout, o.ContextWindow);
        var files = ImageSelection.Enumerate(o.Directory, stop.Token, o.Recursive,
            o.IncludeExtensions, o.ExcludeExtensions, o.IncludePattern, o.ExcludePattern, thumbnails);

        using var lazyModel = new LazyCatalogDetector<YuNetFaceDetector>(() => new());
        CatalogIndexer? indexing = null;
        if (catalog is not null)
        {
            var root = catalog.ResolveRoot(o.Directory, create: !o.DryRun, o.StorageRoot);
            if (root is not null)
            {
                indexing = new CatalogIndexer(catalog, root, o.Naming == "append",
                    o.DetectFaces || o.ImportFaceCache ? YuNetFaceDetector.Identity() : null,
                    o.DetectFaces ? lazyModel : null, o.DryRun ? null : new FacePreviewExtractor());
                if (o.IndexOnly)
                {
                    var indexed = await indexing.RunAsync(files, stop.Token, Console.Error.WriteLine, refreshMetadata: o.RefreshIndex);
                    Console.WriteLine(JsonSerializer.Serialize(indexed));
                    return indexed.Errors == 0 ? 0 : 1;
                }
                if (!o.DryRun)
                {
                    var prepared = await new CatalogIndexer(catalog, root, o.Naming == "append")
                        .RunAsync(files, stop.Token, Console.Error.WriteLine);
                    Console.Error.WriteLine($"Catalogue : {prepared.Created} créations, {prepared.Updated} actualisations, {prepared.Errors} erreurs.");
                }
            }
        }

        var cache = new XmpFaceCache(o.Naming == "append");
        using var detector = o.DetectFaces || o.FacesOnly
            ? new CachedFaceDetector<YuNetFaceDetector>(cache, YuNetFaceDetector.Identity(), () => new(),
                o.ForceFaceDetection, Console.Error.WriteLine) : null;

        if (o.FacesOnly)
        {
            var results = (await new FaceDetectionService(detector!).DetectAsync(files, stop.Token)).ToArray();
            int saved = 0, unchanged = 0, saveErrors = 0;
            if (o.SaveFaceCache)
            {
                foreach (var item in results)
                {
                    if (item.Detection is not { } photo) continue;
                    try
                    {
                        if ((await cache.SaveAsync(photo, stop.Token)).Changed) saved++;
                        else unchanged++;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException or ImageMagick.MagickException)
                    {
                        saveErrors++;
                        Console.Error.WriteLine($"{item.Path} : sauvegarde du cache XMP : {ex.Message}");
                    }
                }
            }
            var successful = results.Where(item => item.Detection is not null).ToArray();
            if (o.FaceDiagnostics is { } output)
            {
                var destination = Path.GetFullPath(output);
                if (thumbnails.ContainsDirectory(destination))
                    throw new ArgumentException("Le répertoire configuré de miniatures est en lecture seule.");
                for (var dir = new DirectoryInfo(destination); dir is not null; dir = dir.Parent)
                    if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException($"Lien interdit dans le répertoire de diagnostic : {dir.FullName}");
                Directory.CreateDirectory(destination);
                for (int i = 0; i < results.Length; i++)
                    if (results[i].Detection is { } photo)
                        await FaceDiagnosticWriter.WriteAsync(photo, Path.Combine(destination, $"face-{i + 1:D6}.svg"), stop.Token);
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Photos = results.Length, Successful = successful.Length, WithFaces = successful.Count(item => item.Detection!.Faces.Count != 0),
                WithoutFaces = successful.Count(item => item.Detection!.Faces.Count == 0),
                Failed = results.Length - successful.Length, Faces = successful.Sum(item => item.Detection!.Faces.Count), Results = results,
                Reused = detector!.Reused, Inferred = detector.Inferred, Saved = saved, Unchanged = unchanged, SaveErrors = saveErrors
            }));
            return successful.Length == results.Length && saveErrors == 0 ? 0 : 1;
        }

        // Log count of retained images
        Console.WriteLine($"Images retenues : {files.Length}");

        // Exit if no files matched the criteria
        if (files.Length == 0) return 0;

        // Create ImageFileFactory with naming strategy for sidecar management
        var factory = new ImageFileFactory(new XmpSidecarWriter(o.Naming == "append"));

        var key = RunConfigurationKey.Create(o.Directory, o.Model, url!, o.Instruction, o.ContextBatchChars,
            o.ContextWindow, o.Naming, o.IncludeExtensions, o.ExcludeExtensions, o.IncludePattern, o.ExcludePattern, o.Recursive);

        var extensions = ImageSelection.ExtensionsForStateValidation;
        var statePath = StateSession.Resolve(o.State, o.Directory, extensions);
        using var session = await StateSession.OpenActiveAsync(statePath, key, o.Force, factory, files, extensions, stop.Token);

        // Create HttpClient for Ollama API communication with configured timeout
        using var http = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(o.Timeout) };

        // Initialize CatalogPipeline with factory, Ollama client, and console logger
        var pipeline = new CatalogPipeline(factory, new OllamaClient(http, o.Model, o.ContextWindow), Console.WriteLine,
            detector is null ? null : new FaceDetectionService(indexing is null || o.DryRun ? detector : indexing.ForAnalysis(Console.Error.WriteLine, o.ForceFaceDetection ? detector : null)),
            results => Console.WriteLine($"Détection locale : {results.Count} photos, {results.Sum(item => item.Faces.Count)} visages."),
            o.SaveFaceCache || indexing is not null ? async (photo, ct) =>
            {
                if (indexing is not null) await indexing.PersistAnalysisDetectionAsync(photo, ct);
                if (o.SaveFaceCache && (await cache.SaveAsync(photo, ct)).Changed && indexing is not null)
                    await indexing.SynchronizeAsync(photo.Path, ct);
            } : null,
            indexing is null ? null : indexing.ConfirmedContext,
            indexing is null ? null : async (path, ct) => { await indexing.SynchronizeAsync(path, ct); });

        // Execute the main catalog processing pipeline
        if (session.State.Photos.Count > 0) Console.WriteLine($"Reprise du traitement précédent : {session.Path}");
        var outcome = await session.ExecuteAsync(pipeline, files,
            new(o.Readers, o.AiWorkers, o.QueueCapacity, o.ContextBatchChars, o.Instruction), o.DryRun, stop.Token);
        if (outcome.CleanupWarning is { } warning) Console.Error.WriteLine(warning);
        if (outcome.StateDeleted) Console.WriteLine("État de reprise supprimé.");

        // Log completion message (original images remain unmodified)
        Console.WriteLine("Terminé. Les fichiers images originaux sont inchangés.");
        return 0;
    }

    // Handle graceful cancellation while preserving state
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { 
        Console.Error.WriteLine(o.FacesOnly ? "Détection annulée." : "Interrompu ; état de reprise conservé.");
        return 130; 
    }

    // Handle unexpected errors and log them to stderr
    catch (Exception ex) { 
        Console.Error.WriteLine(ex.ToString()); 
        return 1; 
    }

    // Remove cancel event handler in finally block
    finally { 
        Console.CancelKeyPress -= cancel; 
    }
}


/// <summary>Executes a catalog-only command before resolving source or Ollama settings.</summary>
static int? RunCatalogCommand(Options options)
{
    bool[] commands = [options.CreateCatalog, options.Search is not null, options.BackupCatalog is not null,
        options.RestoreCatalog is not null, options.RebuildCatalogSearch, options.EstimateDetectionCleanup, options.PruneDetections];
    int count = commands.Count(enabled => enabled);
    if (count == 0) return null;
    if (count != 1 || options.Catalog is null || options.IndexOnly || options.FacesOnly || options.DetectFaces ||
        options.SaveFaceCache || options.DryRun || options.ImportFaceCache || options.RefreshIndex || options.StorageRoot is not null || !string.IsNullOrEmpty(options.Directory))
        throw new ArgumentException("Choisir une seule commande d’administration ou de recherche avec --catalog.");
    var catalog = options.CreateCatalog ? CatalogStore.Create(options.Catalog) :
        options.RestoreCatalog is { } backup ? CatalogStore.Restore(backup, options.Catalog) :
        CatalogStore.Open(options.Catalog);
    if (options.Search is { } text)
        Console.WriteLine(JsonSerializer.Serialize(catalog.Search(new(Text: text))));
    else if (options.EstimateDetectionCleanup || options.PruneDetections)
        Console.WriteLine(JsonSerializer.Serialize(options.PruneDetections ? catalog.PruneDetections() : catalog.EstimateDetectionCleanup()));
    else
    {
        if (options.BackupCatalog is { } destination) catalog.BackupTo(destination);
        if (options.RebuildCatalogSearch) catalog.RebuildSearch();
        Console.WriteLine(JsonSerializer.Serialize(new { catalog.CatalogId, catalog.Path, CatalogStore.SchemaVersion }));
    }
    return 0;
}
